using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Bedrock;
using AutoOrg.Runtime.Maf;
using AutoOrg.Server;
using AutoOrg.Verify;
using AutoOrg.Verify.Induction;
using Microsoft.Agents.AI;
using Microsoft.Extensions.AI;
using Xunit;

namespace AutoOrg.Tests;

public sealed class FileAttachmentTests
{
    private const string DocWorkflowSpec = """
        org DocDesk version "1.0.0"
          msg SubmitClaim(claim_id: Id, invoice: File, attachments: List<File>, note: Option<File>)
          msg ClaimReviewed(claim_id: Id, invoice_sha: Hash, report: File, forwarded: List<File>)

          role ComplianceLead sla 2h timeout expire

          readonly tool StampTool {
            stamp(doc: File) -> File
          }

          actor IntakeActor[claim_id: Id] {
            state {
              last_sha: Hash = ""
              attachment_count: Int = 0
              processed: Bool = false
            }

            on req: SubmitClaim from External {
              require req.invoice.size_bytes > 0
              require req.invoice.media_type != ""
              last_sha = req.invoice.sha256
              attachment_count = size(req.attachments)
              processed = true
              emit SubmitClaim(req.claim_id, req.invoice, req.attachments, req.note) -> ReviewerAgent
            }
          }

          agent ReviewerAgent {
            model "fast" turns 5
            tools StampTool
            receives SubmitClaim
            emits ClaimReviewed -> External
            escalates ComplianceLead
            "Review attached invoice and emit ClaimReviewed with a report file."
          }

          verify BasicSafety {
            bounds {
              Id: { "c1" }
              max_mailboxes: 4
              max_agent_steps: 1
            }
            input External: SubmitClaim -> IntakeActor
            invariant ValidCount: forall a in IntakeActor: a.attachment_count >= 0
          }
        """;

    private static int GetFreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    [Fact]
    public void Parse_StaticAnalysis_Contracts_And_Verifier_Support_File_Types()
    {
        var spec = AorgParser.Parse(DocWorkflowSpec);
        var diags = StaticAnalyzer.Analyze(spec);
        Assert.DoesNotContain(diags, d => d.Severity == "ERROR");

        // Unknown File member access must trigger AORG034
        var badSpec = AorgParser.Parse("""
            org BadFileMember version "1.0.0"
              msg Upload(id: Id, doc: File)
              actor A[id: Id] {
                state { x: Str = "" }
                on req: Upload from External {
                  x = req.doc.nonexistent_prop
                }
              }
            """);
        var badDiags = StaticAnalyzer.Analyze(badSpec);
        Assert.Contains(badDiags, d => d.Code == "AORG034" && d.Severity == "ERROR");

        // Plane 2 contract codegen maps File / List<File> / Option<File>
        var cs = ContractCodeEmitter.EmitCSharpContracts(spec);
        Assert.Contains("OrgFile Invoice", cs);
        Assert.Contains("IReadOnlyList<OrgFile> Attachments", cs);
        Assert.Contains("OrgFile? Note", cs);
        Assert.Contains("Task<OrgFile> StampAsync(OrgCallContext ctx, OrgFile doc", cs);

        var py = ContractCodeEmitter.EmitPythonContracts(spec);
        Assert.Contains("class OrgFile(TypedDict):", py);
        Assert.Contains("invoice: OrgFile", py);
        Assert.Contains("attachments: list[OrgFile]", py);
        Assert.Contains("note: OrgFile | None", py);

        // BFS model checker handles File / List<File> and metadata expressions
        var verifyReport = OrgModelChecker.Verify(spec, spec.Verifications[0]);
        Assert.True(verifyReport.Passed, verifyReport.ViolatedProperty ?? verifyReport.FailureKind);

        // Inductive prover cleanly reports File as unsupported rather than collapsing to Str
        var ind = InductiveInvariantProver.Prove(spec);
        Assert.False(ind.Passed);

        // TLA+ emitter handles File / List<File> record domains cleanly, uses Len() on List<File>, and emits Snowcat Seq(...) annotations
        var tla = TlaEmitter.EmitTlaModule(spec, spec.Verifications[0]);
        Assert.Contains("sha256 |->", tla);
        Assert.Contains("media_type |->", tla);
        Assert.Contains("Len(", tla);
        Assert.DoesNotContain("Cardinality(m.attachments)", tla);
        // A Snowcat-typed module can't hold an absent File, so it refuses the optional `note` rather than drop null.
        var refusal = Assert.Throws<TlaEmitException>(() => TlaEmitter.EmitTlaModule(spec, spec.Verifications[0], snowcatTyped: true));
        Assert.Contains("SubmitClaim.note includes null", refusal.Message);
        var required = AorgParser.Parse(DocWorkflowSpec.Replace("note: Option<File>", "note: File"));
        var snowcat = TlaEmitter.EmitTlaModule(required, required.Verifications[0], snowcatTyped: true);
        Assert.Contains("Seq([id: Str, sha256: Str, media_type: Str, filename: Str, size_bytes: Int])", snowcat);

        // ExprEvaluator.size(File) returns 0 (matching Python kernel.py and TLA+ VKind.Record)
        var docVal = OrgFile.Synthetic(1);
        var env = new Dictionary<string, object?> { ["doc"] = docVal, ["docs"] = new List<object?> { docVal } };
        Assert.Equal(0, ExprEvaluator.Evaluate(AorgParser.ParseExpression("size(doc)"), env));
        Assert.Equal(false, ExprEvaluator.Evaluate(AorgParser.ParseExpression("is_empty(doc)"), env));
        Assert.Equal(1, ExprEvaluator.Evaluate(AorgParser.ParseExpression("size(docs)"), env));
    }

    [OrgToolContract("TypedFileTool")]
    private interface ITypedFileTool
    {
        [OrgToolOp("inspect")]
        Task<OrgFile> InspectAsync(OrgCallContext ctx, OrgFile doc, IReadOnlyList<OrgFile> extras, CancellationToken ct = default);
    }

    private sealed class TypedFileToolImpl : ITypedFileTool
    {
        public OrgFile? SeenDoc { get; private set; }
        public IReadOnlyList<OrgFile>? SeenExtras { get; private set; }
        public Task<OrgFile> InspectAsync(OrgCallContext ctx, OrgFile doc, IReadOnlyList<OrgFile> extras, CancellationToken ct = default)
        {
            SeenDoc = doc;
            SeenExtras = extras;
            return Task.FromResult(doc);
        }
    }

    [Fact]
    public async Task TypedContractBridge_Coerces_OrgFile_And_FileList_And_MultipartSigningBindsAttachments()
    {
        var impl = new TypedFileToolImpl();
        var adapter = TypedContractBridge.AdaptTool<ITypedFileTool>(impl);
        var f = new OrgFile("file_bridge", "c".PadRight(64, '2'), "application/pdf", 512, "bridge.pdf");
        var res = await adapter.InvokeAsync("inspect", new OrgCallContext("corr-1", "ActorA"), new Dictionary<string, object?>
        {
            ["doc"] = f.ToDictionary(),
            ["extras"] = new List<object?> { f.ToDictionary() }
        });
        Assert.Equal(f, res);
        Assert.Equal(f, impl.SeenDoc);
        Assert.Single(impl.SeenExtras!);

        // Multipart signing body must change if attachment bytes, filename, media type, or field name changes
        var envJson = "{\"payload\":{\"id\":\"1\"}}";
        var b1 = SignedRoleTaskVerifier.ComputeMultipartSigningBody(envJson, [("document", "a.pdf", "application/pdf", 10, "aa")]);
        var b2 = SignedRoleTaskVerifier.ComputeMultipartSigningBody(envJson, [("document", "a.pdf", "application/pdf", 10, "bb")]);
        var b3 = SignedRoleTaskVerifier.ComputeMultipartSigningBody(envJson, [("document", "b.pdf", "application/pdf", 10, "aa")]);
        var b4 = SignedRoleTaskVerifier.ComputeMultipartSigningBody(envJson, [("other", "a.pdf", "application/pdf", 10, "aa")]);
        Assert.NotEqual(b1, b2);
        Assert.NotEqual(b1, b3);
        Assert.NotEqual(b1, b4);
    }

    [Fact]
    public void RoleTaskCodec_Validates_And_Hashes_File_ResponseFields_And_Sanitizes_Filenames()
    {
        var spec = AorgParser.Parse("""
            org RoleFileOrg version "1.0.0"
              role Legal sla 1h timeout expire
              task SignContract(doc_id: Id) {
                prompt "Upload signed PDF"
                response {
                  approved: Bool
                  signed_pdf: File
                  exhibits: List<File>
                }
                authorizes when approved
              }
            """);
        var task = Assert.Single(spec.RoleTaskDecls);
        Assert.True(RoleTaskCodec.IsSupportedResponseType(spec, "File"));
        Assert.True(RoleTaskCodec.IsSupportedResponseType(spec, "List<File>"));

        var f = new OrgFile("file_sig", "b".PadRight(64, '1'), "application/pdf", 2048, "bad\";name.pdf");
        Assert.Equal("badname.pdf", OrgFile.SanitizeFilename("bad\";name.pdf"));

        var ok = RoleTaskCodec.TryValidateResponse(spec, task, new Dictionary<string, object?>
        {
            ["approved"] = true,
            ["signed_pdf"] = f.ToDictionary(),
            ["exhibits"] = new List<object?> { f.ToDictionary() }
        }, out var coerced, out var err);
        Assert.True(ok, err);
        var sha = RoleTaskCodec.ComputeResponseSha256(task, coerced);
        Assert.Equal(64, sha.Length);

        // Changing filename or shifting ':' between id/sha256 must change the canonical digest
        var fRenamed = f with { Filename = "other.pdf" };
        RoleTaskCodec.TryValidateResponse(spec, task, new Dictionary<string, object?>
        {
            ["approved"] = true,
            ["signed_pdf"] = fRenamed.ToDictionary(),
            ["exhibits"] = new List<object?> { fRenamed.ToDictionary() }
        }, out var coercedRenamed, out _);
        Assert.NotEqual(sha, RoleTaskCodec.ComputeResponseSha256(task, coercedRenamed));

        var fShifted = new OrgFile("file_sig:b", "1".PadRight(63, '1'), "application/pdf", 2048, "badname.pdf");
        RoleTaskCodec.TryValidateResponse(spec, task, new Dictionary<string, object?>
        {
            ["approved"] = true,
            ["signed_pdf"] = fShifted.ToDictionary(),
            ["exhibits"] = new List<object?> { fShifted.ToDictionary() }
        }, out var coercedShifted, out _);
        Assert.NotEqual(sha, RoleTaskCodec.ComputeResponseSha256(task, coercedShifted));

        var bad = RoleTaskCodec.TryValidateResponse(spec, task, new Dictionary<string, object?>
        {
            ["approved"] = true,
            ["signed_pdf"] = "not-a-file",
            ["exhibits"] = new List<object?>()
        }, out _, out _);
        Assert.False(bad);
    }

    [Fact]
    public void OrgValueTypes_Coerces_And_Validates_File_And_ListOfFile()
    {
        var spec = AorgParser.Parse(DocWorkflowSpec);
        var msg = spec.Messages.First(m => m.Name == "SubmitClaim");

        var validFile = new OrgFile("file_abc", "a".PadRight(64, '0'), "application/pdf", 128, "inv.pdf");
        var coerced = OrgValueTypes.CoercePayload(new Dictionary<string, object?>
        {
            ["claim_id"] = "c1",
            ["invoice"] = validFile,
            ["attachments"] = new object?[] { validFile.ToDictionary() },
            ["note"] = null
        }, msg);

        var invDict = Assert.IsType<Dictionary<string, object?>>(coerced["invoice"]);
        Assert.Equal("file_abc", invDict["id"]);
        Assert.Equal(128, invDict["size_bytes"]);

        // Malformed File descriptor is rejected at boundary
        Assert.Throws<OrgValueTypeException>(() => OrgValueTypes.CoercePayload(new Dictionary<string, object?>
        {
            ["claim_id"] = "c1",
            ["invoice"] = new Dictionary<string, object?> { ["id"] = "file_1", ["sha256"] = "abc", ["media_type"] = "not-a-mime", ["size_bytes"] = 10 },
            ["attachments"] = new List<object?>(),
            ["note"] = null
        }, msg));

        // Non-list for List<File> is rejected
        Assert.Throws<OrgValueTypeException>(() => OrgValueTypes.CoercePayload(new Dictionary<string, object?>
        {
            ["claim_id"] = "c1",
            ["invoice"] = validFile.ToDictionary(),
            ["attachments"] = "not-a-list",
            ["note"] = null
        }, msg));
    }

    [Fact]
    public void BindingsConfig_Parses_FilesSection_Without_Treating_It_As_Provider()
    {
        var toml = """
            [files]
            backend = "local"
            path = ".tmp-files"
            max_bytes = 5242880
            max_model_bytes = 1048576
            ttl_hours = 12
            allowed_media_types = ["application/pdf", "image/*", "text/plain"]
            """;
        var parsed = OrgBindingsLoader.Parse(toml);
        Assert.False(parsed.Providers.ContainsKey("files"));
        Assert.NotNull(parsed.Files);
        Assert.Equal("local", parsed.Files!.Backend);
        Assert.Equal(".tmp-files", parsed.Files.Path);
        Assert.Equal(5242880, parsed.Files.MaxBytes);
        Assert.Equal(1048576, parsed.Files.MaxModelBytes);
        Assert.Equal(12.0, parsed.Files.TtlHours);
        Assert.Equal(["application/pdf", "image/*", "text/plain"], parsed.Files.AllowedMediaTypes);
    }

    [Fact]
    public async Task FileStores_InMemory_And_Local_Enforce_Hash_Limits_MediaTypes_And_Delete()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-files-test-{Guid.NewGuid():N}");
        try
        {
            IFileStore[] stores =
            [
                new InMemoryFileStore(maxBytes: 64, maxModelBytes: 32, allowedMediaTypes: ["application/pdf", "text/*"]),
                new LocalFileStore(tmpDir, maxBytes: 64, maxModelBytes: 32, allowedMediaTypes: ["application/pdf", "text/*"])
            ];

            foreach (var store in stores)
            {
                var payload = Encoding.UTF8.GetBytes("hello,attachment\n1,2");
                var stored = await store.PutBytesAsync("OrgA", payload, "text/csv", "../evil/report.csv");
                Assert.Equal("report.csv", stored.Filename);
                Assert.Equal(OrgFile.ComputeSha256Hex(payload), stored.Sha256);
                Assert.Equal(payload.Length, stored.SizeBytes);

                var stat = await store.StatAsync("OrgA", stored.Id);
                Assert.Equal(stored, stat);
                // Scoped per org
                Assert.Null(await store.StatAsync("OrgB", stored.Id));

                var read = await store.ReadBytesAsync("OrgA", stored.Id);
                Assert.NotNull(read);
                Assert.Equal(payload, read!.Value.Bytes);

                // Size cap -> TooLarge
                var exSize = await Assert.ThrowsAsync<FileStoreException>(() =>
                    store.PutBytesAsync("OrgA", new byte[65], "application/pdf", "big.pdf"));
                Assert.Equal(FileStoreErrorKind.TooLarge, exSize.Kind);

                // Media type filter -> UnsupportedMediaType
                var exType = await Assert.ThrowsAsync<FileStoreException>(() =>
                    store.PutBytesAsync("OrgA", new byte[] { 1, 2, 3 }, "application/x-msdownload", "bad.exe"));
                Assert.Equal(FileStoreErrorKind.UnsupportedMediaType, exType.Kind);

                // Traversal rejection
                await Assert.ThrowsAsync<FileStoreException>(() => store.StatAsync("OrgA", "../etc/passwd"));

                Assert.True(await store.DeleteAsync("OrgA", stored.Id));
                Assert.Null(await store.StatAsync("OrgA", stored.Id));
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public void BedrockConverseChatClient_Maps_DataContent_To_Image_And_Document_Blocks()
    {
        var client = new BedrockConverseChatClient("anthropic.claude-3-5-sonnet", new NoopBedrockClient());
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47 };
        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4 sample");

        var msg = new ChatMessage(ChatRole.User, [
            new TextContent("Inspect these files"),
            new DataContent(pngBytes, "image/png") { Name = "receipt.png" },
            new DataContent(pdfBytes, "application/pdf") { Name = "my_invoice_2026.pdf" }
        ]);

        var call = client.BuildCall([msg], options: null);
        Assert.Single(call.Messages);
        var blocks = call.Messages[0].Blocks;
        Assert.Equal(3, blocks.Count);
        Assert.IsType<BedrockTextBlock>(blocks[0]);
        var img = Assert.IsType<BedrockImageBlock>(blocks[1]);
        Assert.Equal("png", img.Format);
        Assert.Equal(pngBytes, img.Bytes);
        var doc = Assert.IsType<BedrockDocumentBlock>(blocks[2]);
        Assert.Equal("pdf", doc.Format);
        Assert.Equal("my-invoice-2026", doc.Name);
        Assert.Equal(pdfBytes, doc.Bytes);
    }

    [Fact]
    public async Task MafEngine_Multimodal_Grounding_HandlePinning_ToolFile_And_CreateFile_EndToEnd()
    {
        var spec = AorgParser.Parse(DocWorkflowSpec);
        var bundle = OrgBundle.Build(spec, DocWorkflowSpec);
        var fileStore = new InMemoryFileStore();

        var pdfBytes = Encoding.ASCII.GetBytes("%PDF-1.4 Invoice #42 Total=$120");
        var pngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A };
        var csvBytes = Encoding.UTF8.GetBytes("item,price\nwidget,120\n");

        var invoiceFile = await fileStore.PutBytesAsync(spec.Name, pdfBytes, "application/pdf", "invoice.pdf");
        var imageFile = await fileStore.PutBytesAsync(spec.Name, pngBytes, "image/png", "receipt.png");
        var csvFile = await fileStore.PutBytesAsync(spec.Name, csvBytes, "text/csv", "lines.csv");
        // Unrelated file belonging to a different correlation — agent must NOT be able to emit it!
        var foreignFile = await fileStore.PutBytesAsync(spec.Name, Encoding.UTF8.GetBytes("secret"), "text/plain", "secret.txt");

        var capturedMessages = new List<ChatMessage>();
        var toolResults = new List<string>();
        var fakeDriver = new ScriptedMultimodalDriver(capturedMessages, toolResults, invoiceFile.Id, imageFile.Id, foreignFile.Id);
        var stampTool = new StampToolAdapter(fileStore, spec.Name);

        var config = new OrgRuntimeConfig(
            ModelTiers: new Dictionary<string, ModelTierBinding> { ["fast"] = new("fake-model", Provider: "fake") },
            DecisionTiers: new Dictionary<string, DecisionTierBinding>());

        await using var engine = new OrgFabricEngine(
            bundle,
            ProofPolicy.UnsafeUnverified,
            config,
            toolAdapters: [stampTool],
            roleTaskHandler: new AutoRespondRoleTaskHandler(spec),
            modelDrivers: [fakeDriver],
            fileStore: fileStore);

        await engine.SubmitExternalAsync(
            correlationId: "corr-42",
            externalSender: "External",
            target: "IntakeActor",
            msgType: "SubmitClaim",
            payload: new Dictionary<string, object?>
            {
                ["claim_id"] = "c42",
                ["invoice"] = invoiceFile.ToDictionary(),
                ["attachments"] = new List<object?> { imageFile.ToDictionary(), csvFile.ToDictionary() },
                ["note"] = null
            });

        // 1. Actor metadata expressions worked
        var state = engine.GetActorState("IntakeActor", "c42");
        Assert.NotNull(state);
        Assert.Equal(invoiceFile.Sha256, state!["last_sha"]);
        Assert.Equal(2, state["attachment_count"]);

        // 2. Agent received native DataContent for binary PDF & PNG + inline text for CSV
        var firstUserMsg = capturedMessages.First(m => m.Role == ChatRole.User);
        var dataBlocks = firstUserMsg.Contents.OfType<DataContent>().ToList();
        Assert.Equal(2, dataBlocks.Count);
        Assert.Contains(dataBlocks, d => d.MediaType == "application/pdf" && d.Data.ToArray().SequenceEqual(pdfBytes));
        Assert.Contains(dataBlocks, d => d.MediaType == "image/png" && d.Data.ToArray().SequenceEqual(pngBytes));
        var textBlocks = string.Join("\n", firstUserMsg.Contents.OfType<TextContent>().Select(t => t.Text));
        Assert.Contains("widget,120", textBlocks);

        // 3. Cross-correlation file handle was rejected by pinning
        Assert.Contains(toolResults, r => r.Contains(foreignFile.Id) && r.Contains("not available in correlation"));

        // 4. External output carried both the create_file report and the stamped tool output file
        var outputs = engine.GetExternalOutputs("corr-42");
        var outEv = Assert.Single(outputs);
        Assert.Equal("ClaimReviewed", outEv.MsgType);
        Assert.Equal(invoiceFile.Sha256, outEv.Payload["invoice_sha"]);
        Assert.True(OrgFile.TryFromObject(outEv.Payload["report"], out var reportFile, out _));
        Assert.NotNull(reportFile);
        Assert.Equal("review.md", reportFile!.Filename);
        var storedReport = await fileStore.ReadBytesAsync(spec.Name, reportFile.Id);
        Assert.NotNull(storedReport);
        Assert.Equal("# Review\nApproved invoice.", Encoding.UTF8.GetString(storedReport!.Value.Bytes));

        var forwarded = Assert.IsType<List<object?>>(outEv.Payload["forwarded"]);
        Assert.Equal(2, forwarded.Count);
        Assert.True(OrgFile.TryFromObject(forwarded[1], out var stampedOut, out _));
        Assert.Equal("stamped-invoice.pdf", stampedOut!.Filename);
    }

    [Fact]
    public async Task ApplianceServer_FilesEndpoints_And_MultipartIngress_EndToEnd()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"aorg-srv-files-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        try
        {
            var specPath = Path.Combine(tmpDir, "docdesk.aorg");
            var bindingsPath = Path.Combine(tmpDir, "bindings.toml");
            var filesDir = Path.Combine(tmpDir, "stored-files");

            var serverSpec = """
                org FileServerOrg version "1.0.0"
                  msg UploadDocs(req_id: Id, primary: File, extras: List<File>)
                  msg DocsAck(req_id: Id, primary_sha: Hash, primary_copy: File, extra_count: Int)

                  actor EchoActor[req_id: Id] {
                    state {
                      seen_sha: Hash = ""
                      extras_seen: Int = 0
                    }

                    on req: UploadDocs from External {
                      require req.primary.size_bytes > 0
                      seen_sha = req.primary.sha256
                      extras_seen = size(req.extras)
                      emit DocsAck(req.req_id, req.primary.sha256, req.primary, size(req.extras)) -> External
                    }
                  }
                """;
            await File.WriteAllTextAsync(specPath, serverSpec);
            await File.WriteAllTextAsync(bindingsPath, $"""
                [ingress]
                inbox = "off"

                [files]
                backend = "local"
                path = "{filesDir.Replace("\\", "\\\\")}"
                max_bytes = 4096
                allowed_media_types = ["application/pdf", "text/*"]
                """);

            int port = GetFreePort();
            var options = new AutoOrgServerOptions
            {
                Mode = "appliance",
                SpecPath = specPath,
                BindingsPath = bindingsPath,
                BindHost = "127.0.0.1",
                Port = port,
                ProofPolicyOverride = ProofPolicy.UnsafeUnverified,
                MockTools = true
            };

            await using var server = await ApplianceHostBuilder.BuildAsync(options);
            await server.App.StartAsync();
            try
            {
                using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}") };

                // 1. Out-of-band upload via POST /v1/files (raw binary stream)
                var pdf1 = Encoding.ASCII.GetBytes("%PDF-1.7 out-of-band invoice");
                using (var uploadReq = new HttpRequestMessage(HttpMethod.Post, "/v1/files"))
                {
                    uploadReq.Content = new ByteArrayContent(pdf1);
                    uploadReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                    uploadReq.Headers.Add("X-Filename", "oob-invoice.pdf");
                    var uploadResp = await http.SendAsync(uploadReq);
                    Assert.Equal(HttpStatusCode.Created, uploadResp.StatusCode);
                    Assert.NotNull(uploadResp.Headers.Location);
                    var desc = JsonSerializer.Deserialize<OrgFile>(await uploadResp.Content.ReadAsStringAsync())!;
                    Assert.Equal("oob-invoice.pdf", desc.Filename);
                    Assert.Equal(OrgFile.ComputeSha256Hex(pdf1), desc.Sha256);

                    // Submit JSON ingress referencing the uploaded File descriptor
                    var ingressJson = JsonSerializer.Serialize(new
                    {
                        correlationId = "corr-oob",
                        sender = "External",
                        payload = new
                        {
                            req_id = "r1",
                            primary = desc,
                            extras = Array.Empty<object>()
                        }
                    });
                    var ingResp = await http.PostAsync("/v1/ingress/EchoActor/UploadDocs",
                        new StringContent(ingressJson, Encoding.UTF8, "application/json"));
                    Assert.Equal(HttpStatusCode.OK, ingResp.StatusCode);
                    using var ingDoc = JsonDocument.Parse(await ingResp.Content.ReadAsStringAsync());
                    var ack = ingDoc.RootElement.GetProperty("externalOutputs")[0].GetProperty("payload");
                    Assert.Equal(desc.Sha256, ack.GetProperty("primary_sha").GetString());
                    var returnedFileId = ack.GetProperty("primary_copy").GetProperty("id").GetString()!;

                    // Download the file back via GET /v1/files/{id}
                    var dlResp = await http.GetAsync($"/v1/files/{returnedFileId}");
                    Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
                    Assert.Equal("application/pdf", dlResp.Content.Headers.ContentType?.MediaType);
                    Assert.Equal($"\"{desc.Sha256}\"", dlResp.Headers.ETag?.Tag);
                    Assert.Equal(pdf1, await dlResp.Content.ReadAsByteArrayAsync());
                }

                // 2. Single-request convenience multipart/form-data ingress with File + List<File>
                var pdf2 = Encoding.ASCII.GetBytes("%PDF-1.7 multipart invoice");
                var extra1 = Encoding.UTF8.GetBytes("note one");
                var extra2 = Encoding.UTF8.GetBytes("note two");
                using (var form = new MultipartFormDataContent())
                {
                    form.Add(new StringContent(JsonSerializer.Serialize(new
                    {
                        correlationId = "corr-mp",
                        sender = "External",
                        payload = new { req_id = "r2" }
                    }), Encoding.UTF8, "application/json"), "envelope");

                    var pContent = new ByteArrayContent(pdf2);
                    pContent.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                    form.Add(pContent, "primary", "mp-invoice.pdf");

                    var e1 = new ByteArrayContent(extra1);
                    e1.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                    form.Add(e1, "extras", "a.txt");

                    var e2 = new ByteArrayContent(extra2);
                    e2.Headers.ContentType = new MediaTypeHeaderValue("text/plain");
                    form.Add(e2, "extras", "b.txt");

                    var mpResp = await http.PostAsync("/v1/ingress/EchoActor/UploadDocs", form);
                    Assert.Equal(HttpStatusCode.OK, mpResp.StatusCode);
                    using var mpDoc = JsonDocument.Parse(await mpResp.Content.ReadAsStringAsync());
                    var ack = mpDoc.RootElement.GetProperty("externalOutputs")[0].GetProperty("payload");
                    Assert.Equal(OrgFile.ComputeSha256Hex(pdf2), ack.GetProperty("primary_sha").GetString());
                    Assert.Equal(2, ack.GetProperty("extra_count").GetInt32());
                    var mpFileId = ack.GetProperty("primary_copy").GetProperty("id").GetString()!;

                    var dlResp = await http.GetAsync($"/v1/files/{mpFileId}");
                    Assert.Equal(HttpStatusCode.OK, dlResp.StatusCode);
                    Assert.Equal(pdf2, await dlResp.Content.ReadAsByteArrayAsync());
                }

                // 3. Guardrails: 413 on oversized file, 415 on disallowed MIME type, 404 on unknown file
                using (var bigReq = new HttpRequestMessage(HttpMethod.Post, "/v1/files"))
                {
                    bigReq.Content = new ByteArrayContent(new byte[5000]);
                    bigReq.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
                    var bigResp = await http.SendAsync(bigReq);
                    Assert.Equal(HttpStatusCode.RequestEntityTooLarge, bigResp.StatusCode);
                }
                using (var badMime = new HttpRequestMessage(HttpMethod.Post, "/v1/files"))
                {
                    badMime.Content = new ByteArrayContent([1, 2, 3]);
                    badMime.Content.Headers.ContentType = new MediaTypeHeaderValue("image/png");
                    var mimeResp = await http.SendAsync(badMime);
                    Assert.Equal(HttpStatusCode.UnsupportedMediaType, mimeResp.StatusCode);
                }
                var missingResp = await http.GetAsync("/v1/files/file_does_not_exist");
                Assert.Equal(HttpStatusCode.NotFound, missingResp.StatusCode);

                // 3b. Nameless HTML upload must still download with Content-Disposition: attachment (prevents Stored XSS on /ui origin)
                using (var htmlReq = new HttpRequestMessage(HttpMethod.Post, "/v1/files"))
                {
                    htmlReq.Content = new StringContent("<script>alert(1)</script>", Encoding.UTF8, "text/html");
                    var htmlResp = await http.SendAsync(htmlReq);
                    Assert.Equal(HttpStatusCode.Created, htmlResp.StatusCode);
                    var htmlFile = JsonSerializer.Deserialize<OrgFile>(await htmlResp.Content.ReadAsStringAsync())!;
                    var htmlDl = await http.GetAsync($"/v1/files/{htmlFile.Id}");
                    Assert.Equal(HttpStatusCode.OK, htmlDl.StatusCode);
                    Assert.Equal("attachment", htmlDl.Content.Headers.ContentDisposition?.DispositionType);
                    Assert.Equal("nosniff", htmlDl.Headers.GetValues("X-Content-Type-Options").Single());
                }

                // 4. OpenAPI advertises /v1/files, OrgFile, and multipart/form-data on File ingress routes
                var openApiText = await http.GetStringAsync("/openapi.json");
                using var openApi = JsonDocument.Parse(openApiText);
                var paths = openApi.RootElement.GetProperty("paths");
                Assert.True(paths.TryGetProperty("/v1/files", out _));
                Assert.True(paths.TryGetProperty("/v1/files/{fileId}", out _));
                var typedContent = paths.GetProperty("/v1/ingress/EchoActor/UploadDocs")
                    .GetProperty("post").GetProperty("requestBody").GetProperty("content");
                Assert.True(typedContent.TryGetProperty("application/json", out _));
                Assert.True(typedContent.TryGetProperty("multipart/form-data", out _));
                Assert.True(openApi.RootElement.GetProperty("components").GetProperty("schemas").TryGetProperty("OrgFile", out _));
            }
            finally
            {
                await server.App.StopAsync();
            }
        }
        finally
        {
            if (Directory.Exists(tmpDir)) Directory.Delete(tmpDir, recursive: true);
        }
    }

    [Fact]
    public async Task CreateFile_EscalatesAtOnce_WhenItReachesTheBudget()
    {
        const string src = """
            org BudgetedWriter version "1.0.0"
              msg Ask(id: Id)
              msg Report(id: Id, report: File)
              role Ops sla 1h timeout expire
              budget Cap {
                max_usd_per_correlation: 1.00
                on_exceeded: escalate Ops
              }
              agent Writer {
                model "fake" turns 2
                receives Ask
                emits Report -> External
                escalates Ops
                "write"
              }
            """;
        var config = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding> { ["fake"] = new("fake-model", "chat", "fake") },
            new Dictionary<string, DecisionTierBinding>());
        await using var engine = new OrgFabricEngine(
            OrgBundle.Build(AorgParser.Parse(src), src), ProofPolicy.UnsafeUnverified, config, [], new AutoRespondRoleTaskHandler(),
            modelDrivers: [new ScriptedMultimodalDriver([], [], "", "", "")]);
        string? reply = null;
        IReadOnlyCollection<string> escalatedDuringTurn = [];
        engine.RegisterExternalAgent("Writer", shell =>
        {
            engine.Budgets.RecordUsage("C-1", tokens: 0, usd: 2.0);
            var createFile = (AIFunction)shell.BoundTools.Single(t => t.Name == "create_file");
            reply = createFile.InvokeAsync(new AIFunctionArguments { ["content"] = "x" }).AsTask().GetAwaiter().GetResult()?.ToString();
            escalatedDuringTurn = engine.Escalations;
            throw new InvalidOperationException("stop before the end-of-turn budget check");
        });

        await engine.SubmitExternalAsync("C-1", "Client", "Writer", "Ask", new() { ["id"] = "A" });

        Assert.StartsWith("BUDGET_EXCEEDED:", reply, StringComparison.Ordinal);
        Assert.Contains("Ops:C-1:BudgetExceeded", escalatedDuringTurn);
    }

    private sealed class StampToolAdapter(IFileStore store, string scope) : IOrgToolAdapter
    {
        public string ToolName => "StampTool";
        public async Task<object?> InvokeAsync(string opName, OrgCallContext ctx, IReadOnlyDictionary<string, object?> args, CancellationToken ct = default)
        {
            Assert.Equal("stamp", opName);
            Assert.True(OrgFile.TryFromObject(args["doc"], out var doc, out _));
            var orig = await store.ReadBytesAsync(scope, doc!.Id, ct: ct);
            var stampedBytes = Encoding.ASCII.GetBytes("[STAMPED] ").Concat(orig!.Value.Bytes).ToArray();
            return await store.PutBytesAsync(scope, stampedBytes, "application/pdf", $"stamped-{doc.Filename}", ct);
        }
    }

    private sealed class ScriptedMultimodalDriver(
        List<ChatMessage> capturedMessages,
        List<string> observedToolResults,
        string invoiceFileId,
        string imageFileId,
        string foreignFileId) : IOrgModelDriver
    {
        public string Name => "fake";
        public void Validate(OrgRuntimeConfig config) { }
        public IChatClient? TryCreateChatClient(ModelTierBinding tier) => null;
        public bool HandlesJudge(DecisionTierBinding tier) => false;
        public Task<JudgeExecutionResult> EvaluateJudgeAsync(JudgeDecl judge, IReadOnlyList<object?> evidence, CancellationToken ct)
            => throw new NotSupportedException();
        public Func<string, string, float[]?>? TryCreateEmbedder() => null;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;

        public Task<PreparedModelAgent> PrepareAgentAsync(ModelAgentRequest req)
        {
            var inner = new ScriptedChatClient(capturedMessages, observedToolResults, invoiceFileId, imageFileId, foreignFileId);
            var wrapped = new ChatClientBuilder(req.Wrap(inner)).UseFunctionInvocation().Build();
            var agent = new ChatClientAgent(wrapped, name: req.Agent.Name, instructions: req.Instructions, tools: req.Tools);
            return Task.FromResult(new PreparedModelAgent { Agent = agent, RunToken = req.CancellationToken });
        }
    }

    private sealed class ScriptedChatClient(
        List<ChatMessage> capturedMessages,
        List<string> observedToolResults,
        string invoiceFileId,
        string imageFileId,
        string foreignFileId) : IChatClient
    {
        private int _turn;
        private string? _createdReportId;
        private string? _stampedFileId;
        private string? _invoiceSha;

        public ChatClientMetadata Metadata => new("scripted");

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken ct = default)
        {
            var list = messages.ToList();
            if (_turn == 0)
            {
                capturedMessages.AddRange(list);
                // Extract invoice sha256 from prompt text
                var txt = string.Join("\n", list.SelectMany(m => m.Contents.OfType<TextContent>()).Select(t => t.Text));
                var marker = "\"sha256\": \"";
                var idx = txt.IndexOf(marker, StringComparison.Ordinal);
                if (idx >= 0) _invoiceSha = txt[(idx + marker.Length)..txt.IndexOf('"', idx + marker.Length)];

                _turn++;
                // Turn 1: call create_file, call StampTool.stamp, AND attempt to emit foreignFileId (which pinning must reject!)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c1", "create_file", new Dictionary<string, object?>
                    {
                        ["filename"] = "review.md",
                        ["media_type"] = "text/markdown",
                        ["content"] = "# Review\nApproved invoice."
                    }),
                    new FunctionCallContent("c2", "StampTool_stamp", new Dictionary<string, object?>
                    {
                        ["doc"] = invoiceFileId
                    }),
                    new FunctionCallContent("c3", "emit_ClaimReviewed_to_External", new Dictionary<string, object?>
                    {
                        ["claim_id"] = "c42",
                        ["invoice_sha"] = _invoiceSha ?? "sha",
                        ["report"] = foreignFileId,
                        ["forwarded"] = new[] { imageFileId }
                    })
                ])));
            }

            foreach (var res in list.SelectMany(m => m.Contents.OfType<FunctionResultContent>()))
            {
                var str = res.Result?.ToString() ?? "";
                observedToolResults.Add(str);
                if (res.CallId == "c1" && str.StartsWith('{'))
                    _createdReportId = JsonDocument.Parse(str).RootElement.GetProperty("id").GetString();
                if (res.CallId == "c2" && str.StartsWith('{'))
                    _stampedFileId = JsonDocument.Parse(str).RootElement.GetProperty("id").GetString();
            }

            if (_turn == 1)
            {
                _turn++;
                // Turn 2: emit with valid correlation files (report from create_file + image from inbound + stamped from tool)
                return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, [
                    new FunctionCallContent("c4", "emit_ClaimReviewed_to_External", new Dictionary<string, object?>
                    {
                        ["claim_id"] = "c42",
                        ["invoice_sha"] = _invoiceSha ?? "sha",
                        ["report"] = _createdReportId!,
                        ["forwarded"] = new[] { imageFileId, _stampedFileId! }
                    })
                ])));
            }

            return Task.FromResult(new ChatResponse(new ChatMessage(ChatRole.Assistant, "All done.")));
        }

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages, ChatOptions? options = null, [EnumeratorCancellation] CancellationToken ct = default)
        {
            var resp = await GetResponseAsync(messages, options, ct);
            foreach (var c in resp.Messages.SelectMany(m => m.Contents))
                yield return new ChatResponseUpdate(ChatRole.Assistant, [c]);
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class NoopBedrockClient : IBedrockConverseClient
    {
        public Task<BedrockConverseResult> ConverseAsync(BedrockConverseCall call, CancellationToken ct = default)
            => throw new NotImplementedException();
        public IAsyncEnumerable<BedrockStreamEvent> ConverseStreamAsync(BedrockConverseCall call, CancellationToken ct = default)
            => throw new NotImplementedException();
    }
}
