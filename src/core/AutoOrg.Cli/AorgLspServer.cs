using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Verify;
using AutoOrg.Visualizer;

namespace AutoOrg.Cli;

/// <summary>
/// Zero-dependency LSP 3.17 stdio Language Server for `.aorg` specifications (`aorg lsp`).
/// Provides live diagnostics (`AorgParser` + `StaticAnalyzer` + `DecisionIntervalProver`, plus `OrgModelChecker`
/// counterexamples on open/save), go-to-definition, hover type/capability cards, document outline symbols, and completions.
/// </summary>
public sealed class AorgLspServer(Stream input, Stream output)
{
    private readonly Dictionary<string, DocumentState> _docs = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private bool _shutdownRequested;
    private bool _verifyOnSave = true;
    private bool _documentStateNotifications;

    /// <summary>State budget for on-open/on-save model checking so the editor stays responsive.</summary>
    internal const int EditorMaxStates = 20_000;

    private static readonly string[] Keywords =
    [
        "org", "lib", "import", "as", "version", "enum", "msg", "tool", "pure", "readonly", "sandboxed", "irreversible", "cost_usd",
        "memory", "group", "read", "write", "propose", "classification", "judge", "noul", "choice", "score",
        "decision", "first", "unique", "collect", "utility", "protocol", "when", "tunable",
        "role", "task", "approval", "prompt", "response", "optional", "authorizes", "sla", "timeout", "expire", "escalate",
        "agent", "model", "turns", "tokens", "private_memory", "tools", "decisions",
        "receives", "emits", "escalates", "skills", "skill",
        "actor", "state", "action", "do", "on", "from", "require", "stash_until", "stateless", "reentrant",
        "if", "else", "match", "let", "call", "emit", "append", "curate", "assign", "on_hash",
        "timer", "reminder", "cancel", "after", "every",
        "policy", "deny", "extern", "ensures", "verify", "bounds", "input", "fair", "invariant", "temporal", "forall", "implies",
        "for", "effect", "by", "conservation", "same", "key", "in", "subset_of",
        "max_mailboxes", "max_agent_steps", "max_repeat_ticks", "max_suspended_turns", "max_states", "max_world_inputs_per_key",
        "max_agent_emits_per_activation", "agent_step_cost_usd", "agent_step_tokens", "agent_key_pinning", "auto_domains",
        "fail_on_vacuity", "fair_delivery_per_key", "symmetry_reduction", "partial_order_reduction",
        "at_most_once", "approved_by", "effect_hash",
        "whenever", "eventually", "within", "steps", "decreases", "under", "fair_delivery", "must_be_preceded_by", "matching",
        "learn", "targets", "evaluator", "frozen", "metric", "step_size", "require_approval"
    ];

    private sealed record SymbolLocation(string Name, string Kind, int Line, int Col, int EndCol, string HoverMarkdown);
    private sealed record DocumentState(string Uri, string Text, OrgSpec? Spec, List<SymbolLocation> Symbols, object? Inspection = null);

    public async Task RunAsync(CancellationToken ct = default)
    {
        while (!ct.IsCancellationRequested)
        {
            string? msg;
            try
            {
                msg = await ReadMessageAsync(ct).ConfigureAwait(false);
            }
            catch (InvalidDataException ex)
            {
                await SendErrorAsync(default, -32700, ex.Message, ct).ConfigureAwait(false);
                break;
            }
            if (msg is null) break;

            JsonDocument doc;
            try
            {
                doc = JsonDocument.Parse(msg);
            }
            catch (JsonException ex)
            {
                await SendErrorAsync(default, -32700, $"Malformed JSON-RPC frame: {ex.Message}", ct).ConfigureAwait(false);
                continue;
            }

            using (doc)
            {
                var root = doc.RootElement;
                var method = root.TryGetProperty("method", out var mEl) ? mEl.GetString() : null;
                var hasId = root.TryGetProperty("id", out var idEl);
                JsonElement? idCopy = hasId ? idEl.Clone() : null;
                var hasParams = root.TryGetProperty("params", out var pEl);

                if (method == "exit") break;

                try
                {
                    if (method == "initialize" && idCopy is not null)
                    {
                        if (hasParams && pEl.ValueKind == JsonValueKind.Object
                            && pEl.TryGetProperty("initializationOptions", out var initOpts) && initOpts.ValueKind == JsonValueKind.Object)
                        {
                            if (initOpts.TryGetProperty("verifyOnSave", out var vos) && vos.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                _verifyOnSave = vos.GetBoolean();
                            if (initOpts.TryGetProperty("documentStateNotifications", out var dsn) && dsn.ValueKind is JsonValueKind.True or JsonValueKind.False)
                                _documentStateNotifications = dsn.GetBoolean();
                        }
                        await SendResponseAsync(idCopy.Value, new
                        {
                            capabilities = new
                            {
                                textDocumentSync = 1,
                                definitionProvider = true,
                                hoverProvider = true,
                                documentSymbolProvider = true,
                                documentFormattingProvider = true,
                                completionProvider = new { triggerCharacters = new[] { ".", ":" } }
                            },
                            serverInfo = new { name = "aorg-lsp", version = CliTheme.Version }
                        }, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (method == "shutdown" && idCopy is not null)
                    {
                        _shutdownRequested = true;
                        await SendResponseAsync(idCopy.Value, null, ct).ConfigureAwait(false);
                        continue;
                    }

                    if (_shutdownRequested)
                    {
                        if (idCopy is not null)
                            await SendErrorAsync(idCopy.Value, -32600, "Server is shutting down", ct).ConfigureAwait(false);
                        continue;
                    }

                    switch (method)
                    {
                        case "textDocument/didOpen" when hasParams:
                        {
                            var td = pEl.GetProperty("textDocument");
                            var uri = td.GetProperty("uri").GetString() ?? "";
                            var text = td.GetProperty("text").GetString() ?? "";
                            await AnalyzeAndPublishAsync(uri, text, ct, runModelCheck: _verifyOnSave).ConfigureAwait(false);
                            break;
                        }
                        case "textDocument/didChange" when hasParams:
                        {
                            var uri = pEl.GetProperty("textDocument").GetProperty("uri").GetString() ?? "";
                            var changes = pEl.GetProperty("contentChanges");
                            if (changes.GetArrayLength() > 0)
                            {
                                var text = changes[changes.GetArrayLength() - 1].GetProperty("text").GetString() ?? "";
                                await AnalyzeAndPublishAsync(uri, text, ct).ConfigureAwait(false);
                            }
                            break;
                        }
                        case "textDocument/didSave" when hasParams:
                        {
                            var uri = pEl.GetProperty("textDocument").GetProperty("uri").GetString() ?? "";
                            if (pEl.TryGetProperty("text", out var tEl) && tEl.ValueKind == JsonValueKind.String)
                                await AnalyzeAndPublishAsync(uri, tEl.GetString() ?? "", ct, runModelCheck: _verifyOnSave).ConfigureAwait(false);
                            else if (_docs.TryGetValue(uri, out var existing))
                                await AnalyzeAndPublishAsync(uri, existing.Text, ct, runModelCheck: _verifyOnSave).ConfigureAwait(false);
                            break;
                        }
                        case "textDocument/didClose" when hasParams:
                        {
                            var uri = pEl.GetProperty("textDocument").GetProperty("uri").GetString() ?? "";
                            _docs.Remove(uri);
                            await SendNotificationAsync("textDocument/publishDiagnostics", new { uri, diagnostics = Array.Empty<object>() }, ct).ConfigureAwait(false);
                            break;
                        }
                        case "textDocument/definition" when hasParams && idCopy is not null:
                        {
                            var uri = pEl.GetProperty("textDocument").GetProperty("uri").GetString() ?? "";
                            var pos = pEl.GetProperty("position");
                            var result = HandleDefinition(uri, pos.GetProperty("line").GetInt32(), pos.GetProperty("character").GetInt32());
                            await SendResponseAsync(idCopy.Value, result, ct).ConfigureAwait(false);
                            break;
                        }
                        case "textDocument/hover" when hasParams && idCopy is not null:
                        {
                            var uri = pEl.GetProperty("textDocument").GetProperty("uri").GetString() ?? "";
                            var pos = pEl.GetProperty("position");
                            var result = HandleHover(uri, pos.GetProperty("line").GetInt32(), pos.GetProperty("character").GetInt32());
                            await SendResponseAsync(idCopy.Value, result, ct).ConfigureAwait(false);
                            break;
                        }
                        case "textDocument/documentSymbol" when hasParams && idCopy is not null:
                        {
                            var uri = pEl.GetProperty("textDocument").GetProperty("uri").GetString() ?? "";
                            var result = HandleDocumentSymbols(uri);
                            await SendResponseAsync(idCopy.Value, result, ct).ConfigureAwait(false);
                            break;
                        }
                        case "textDocument/formatting" when hasParams && idCopy is not null:
                        {
                            var uri = pEl.GetProperty("textDocument").GetProperty("uri").GetString() ?? "";
                            await SendResponseAsync(idCopy.Value, HandleFormatting(uri), ct).ConfigureAwait(false);
                            break;
                        }
                        case "textDocument/completion" when hasParams && idCopy is not null:
                        {
                            var uri = pEl.GetProperty("textDocument").GetProperty("uri").GetString() ?? "";
                            var result = HandleCompletion(uri);
                            await SendResponseAsync(idCopy.Value, result, ct).ConfigureAwait(false);
                            break;
                        }
                        case "aorg/inspectDocument" when hasParams && idCopy is not null:
                        {
                            var uri = pEl.GetProperty("textDocument").GetProperty("uri").GetString() ?? "";
                            var runMc = pEl.TryGetProperty("runModelCheck", out var mcEl) && mcEl.ValueKind == JsonValueKind.True;
                            var result = await HandleInspectDocumentAsync(uri, runMc, ct).ConfigureAwait(false);
                            await SendResponseAsync(idCopy.Value, result, ct).ConfigureAwait(false);
                            break;
                        }
                        default:
                            if (idCopy is not null)
                                await SendResponseAsync(idCopy.Value, null, ct).ConfigureAwait(false);
                            break;
                    }
                }
                catch (Exception ex) when (ex is KeyNotFoundException or InvalidOperationException or FormatException)
                {
                    if (idCopy is not null)
                        await SendErrorAsync(idCopy.Value, -32602, $"Invalid params: {ex.Message}", ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<object?> HandleInspectDocumentAsync(string uri, bool runModelCheck, CancellationToken ct)
    {
        if (!_docs.TryGetValue(uri, out var doc)) return null;
        if (runModelCheck || doc.Inspection is null)
        {
            await AnalyzeAndPublishAsync(uri, doc.Text, ct, runModelCheck: runModelCheck || _verifyOnSave).ConfigureAwait(false);
            _docs.TryGetValue(uri, out doc);
        }
        return doc?.Inspection;
    }

    private async Task AnalyzeAndPublishAsync(string uri, string text, CancellationToken ct, bool runModelCheck = false)
    {
        var diagnostics = new List<object>();
        var staticItems = new List<object>();
        var decisionItems = new List<object>();
        var verifyItems = new List<object>();
        var inlayItems = new List<object>();
        string? parseError = null;
        int? parseErrorLine = null;
        OrgSpec? spec = null;
        var symbols = new List<SymbolLocation>();
        var lines = text.Split('\n');
        VerificationReport? firstReport = null;

        try
        {
            var localPath = UriToPath(uri);
            var baseDir = localPath is not null ? Path.GetDirectoryName(localPath) : null;
            spec = AorgParser.Parse(text, baseDir);

            symbols = IndexSymbols(spec, lines);
            var nodeNames = new HashSet<string>(
                spec.Actors.Select(a => a.Name)
                    .Concat(spec.Agents.Select(a => a.Name))
                    .Concat(spec.Tools.Select(t => t.Name))
                    .Concat(spec.Roles.Select(r => r.Name))
                    .Concat(spec.Judges.Select(j => j.Name))
                    .Concat(spec.Decisions.Select(d => d.Name))
                    .Concat(spec.Memories.Select(m => m.Name)),
                StringComparer.Ordinal);

            var staticDiags = StaticAnalyzer.Analyze(spec);
            foreach (var d in staticDiags)
            {
                string? matchedNode = null;
                foreach (Match m in Regex.Matches(d.Message, @"'([A-Za-z_][A-Za-z0-9_]*)'"))
                {
                    if (nodeNames.Contains(m.Groups[1].Value)) { matchedNode = m.Groups[1].Value; break; }
                }
                if (SpanRange(d.Location, lines) is { } range)
                {
                    diagnostics.Add(Diag(range, d.Severity == "ERROR" ? 1 : 2, d.Code, d.Message, null));
                    staticItems.Add(new
                    {
                        code = d.Code,
                        severity = d.Severity,
                        message = d.Message,
                        line = Math.Max(0, (d.Location?.Line ?? 1) - 1),
                        col = Math.Max(0, (d.Location?.Column ?? 1) - 1),
                        nodeId = matchedNode
                    });
                    continue;
                }
                var lineIdx = FindBestLineForDiagnostic(d.Message, lines, symbols);
                diagnostics.Add(MakeDiagnostic(lineIdx, 0, Math.Max(1, lines[Math.Min(lineIdx, lines.Length - 1)].TrimEnd('\r').Length),
                    d.Severity == "ERROR" ? 1 : 2, d.Code, d.Message));
                staticItems.Add(new
                {
                    code = d.Code,
                    severity = d.Severity,
                    message = d.Message,
                    line = lineIdx,
                    col = 0,
                    nodeId = matchedNode
                });
            }

            foreach (var v in spec.Verifications)
                foreach (var claim in v.ConservationClaims)
                    diagnostics.Add(Diag(SpanRange(AorgSourceMap.Get(claim), lines)!, 3, "AORG_INDUCTION",
                        $"{v.Name}.{claim.Name} was not checked in the editor. {ConservationDecl.RequiresInduction}", null));

            bool decisionsProved = true;
            foreach (var dp in DecisionIntervalProver.VerifyAll(spec))
            {
                var sym = symbols.FirstOrDefault(s => s.Name == dp.DecisionName);
                int lineIdx = sym?.Line ?? 0;
                decisionItems.Add(new
                {
                    decisionName = dp.DecisionName,
                    propertyName = dp.PropertyName,
                    proved = dp.Proved,
                    counterexample = dp.Counterexample,
                    line = lineIdx
                });
                if (!dp.Proved)
                {
                    if (dp.Failed) decisionsProved = false;
                    diagnostics.Add(MakeDiagnostic(lineIdx, sym?.Col ?? 0, sym?.EndCol ?? 20, dp.Failed ? 1 : 2, "AORG_SMT",
                        $"Decision '{dp.DecisionName}' {(dp.Failed ? "failed" : "skipped")} {dp.PropertyName}: {dp.SkipReason ?? dp.Counterexample}"));
                }
            }

            if (runModelCheck && decisionsProved && !staticDiags.Any(d => d.Severity == "ERROR"))
            {
                foreach (var v in spec.Verifications)
                {
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    var report = OrgModelChecker.Verify(spec, v.BoundedPart(), EditorMaxStates, maxStatesCap: EditorMaxStates);
                    sw.Stop();
                    firstReport ??= report;
                    diagnostics.AddRange(BuildVerificationDiagnostics(uri, lines, spec, v, report));
                    verifyItems.Add(BuildVerificationInspection(spec, v, report, lines, sw.ElapsedMilliseconds));
                }
            }

            inlayItems = BuildInlayHints(spec, lines, decisionItems, verifyItems);
        }
        catch (Exception ex)
        {
            int lineIdx = 0;
            var m = Regex.Match(ex.Message, @"Line\s+(\d+)", RegexOptions.IgnoreCase);
            if (m.Success && int.TryParse(m.Groups[1].Value, out var parsedLine) && parsedLine > 0)
                lineIdx = Math.Min(parsedLine - 1, Math.Max(0, lines.Length - 1));
            parseError = ex.Message;
            parseErrorLine = lineIdx;
            diagnostics.Add(MakeDiagnostic(lineIdx, 0, Math.Max(1, lines[Math.Min(lineIdx, lines.Length - 1)].TrimEnd('\r').Length),
                1, "AORG_PARSE", ex.Message));
        }

        object? topology = null;
        if (spec is not null)
        {
            try
            {
                var emptyCfg = new OrgRuntimeConfig(new Dictionary<string, ModelTierBinding>(), new Dictionary<string, DecisionTierBinding>());
                topology = OrgTopologyBuilder.BuildTopology(spec, emptyCfg, firstReport);
            }
            catch { topology = null; }
        }

        var inspection = new
        {
            uri,
            orgName = spec?.Name,
            orgVersion = spec?.Version,
            modelChecked = runModelCheck,
            parseError,
            parseErrorLine,
            topology,
            symbols = symbols.Select(s => new { name = s.Name, kind = s.Kind, line = s.Line, col = s.Col, endCol = s.EndCol }).ToArray(),
            staticDiagnostics = staticItems,
            decisionProofs = decisionItems,
            verifications = verifyItems,
            inlayHints = inlayItems
        };

        _docs[uri] = new DocumentState(uri, text, spec, symbols, inspection);
        await SendNotificationAsync("textDocument/publishDiagnostics", new { uri, diagnostics }, ct).ConfigureAwait(false);
        if (_documentStateNotifications)
            await SendNotificationAsync("aorg/documentState", inspection, ct).ConfigureAwait(false);
    }

    private static object BuildVerificationInspection(OrgSpec spec, VerifyDecl verify, VerificationReport rep, string[] lines, long elapsedMs)
    {
        var verifySpan = AorgSourceMap.Get(verify);
        int verifyLine = verifySpan is not null && verifySpan.Line > 0
            ? verifySpan.Line - 1
            : FindDeclarationPosition(lines, "verify", verify.Name).Line;

        ViolationExplanation? why = null;
        TraceState? initialState = null;
        var traceSteps = new List<object>();

        if (!rep.Passed && rep.CounterexampleTrace is { Count: > 0 } trace)
        {
            try { why = OrgModelChecker.ExplainViolation(spec, verify, rep); } catch { }
            try { initialState = OrgModelChecker.InitialTraceState(spec, verify); } catch { }

            for (int i = 0; i < trace.Count; i++)
            {
                var step = trace[i];
                int? stepLine = step.Location is { File: null, Line: > 0 } ? step.Location.Line - 1 : null;
                int? stepCol = step.Location is { File: null, Column: > 0 } ? step.Location.Column - 1 : null;
                traceSteps.Add(new
                {
                    step = i + 1,
                    principal = step.Principal,
                    node = step.Node,
                    action = step.Action,
                    line = stepLine,
                    col = stepCol,
                    consumed = step.Consumed,
                    sent = step.Sent,
                    changes = step.Changes,
                    guards = step.Guards?.Select(g => new
                    {
                        kind = g.Kind,
                        expression = g.Expression,
                        passed = g.Passed,
                        bindings = g.Bindings,
                        line = g.Location is { File: null, Line: > 0 } ? (int?)(g.Location.Line - 1) : null
                    }).ToArray(),
                    state = step.State
                });
            }
        }

        int? violatedLine = why?.Location is { File: null, Line: > 0 } ? why.Location.Line - 1 : null;
        return new
        {
            name = verify.Name,
            line = verifyLine,
            passed = rep.Passed,
            failureKind = rep.FailureKind,
            violatedProperty = rep.ViolatedProperty,
            violatedLine,
            totalStates = rep.ExploredStates,
            totalTransitions = rep.TransitionsExplored,
            elapsedMs,
            explanation = why is null ? null : new
            {
                property = why.Property,
                expression = why.Expression,
                instance = why.Instance,
                bindings = why.Bindings,
                line = violatedLine
            },
            initialState,
            trace = traceSteps
        };
    }

    private static List<object> BuildInlayHints(OrgSpec spec, string[] lines, List<object> decisionItems, List<object> verifyItems)
    {
        var hints = new List<object>();
        var toolEffects = spec.Tools.ToDictionary(t => t.Name, t => t.Effect, StringComparer.Ordinal);
        var roleInfo = spec.Roles.ToDictionary(r => r.Name, r => $"sla {r.SlaDuration ?? "none"} · {r.TimeoutAction}", StringComparer.Ordinal);
        var nodeKinds = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var a in spec.Actors) nodeKinds[a.Name] = "actor";
        foreach (var ag in spec.Agents) nodeKinds[ag.Name] = "agent";

        for (int i = 0; i < lines.Length; i++)
        {
            var raw = lines[i].TrimEnd('\r');
            var trimmed = raw.TrimStart();
            if (trimmed.StartsWith("//", StringComparison.Ordinal)) continue;

            // Tool effect badge on `call Tool.op(...)`
            var callMatch = Regex.Match(raw, @"\bcall\s+([A-Za-z_][A-Za-z0-9_]*)\.([A-Za-z_][A-Za-z0-9_]*)\s*\(");
            if (callMatch.Success && toolEffects.TryGetValue(callMatch.Groups[1].Value, out var eff))
            {
                var effName = McpAorgGenerator.FormatEffect(eff);
                var icon = eff == EffectKind.ExternalIrreversible ? "⚡" : eff == EffectKind.ReadOnly ? "◎" : "◈";
                hints.Add(new { line = i, character = raw.Length, label = $"  {icon} {effName}", tooltip = $"Tool {callMatch.Groups[1].Value} declared effect: {effName}" });
                continue;
            }

            // Role SLA badge on `assign <Task>(...) -> {Role}`
            var rtMatch = Regex.Match(raw, @"\bassign\b.*->\s*\{?\s*([A-Za-z_][A-Za-z0-9_]*)");
            if (rtMatch.Success && roleInfo.TryGetValue(rtMatch.Groups[1].Value, out var rInfo))
            {
                hints.Add(new { line = i, character = raw.Length, label = $"  ⏱ {rInfo}", tooltip = $"Role task assigned to {rtMatch.Groups[1].Value}" });
                continue;
            }

            // Target kind badge on `emit Msg(...) -> Target`
            var emitMatch = Regex.Match(raw, @"\bemit\b.*->\s*([A-Za-z_][A-Za-z0-9_]*)");
            if (emitMatch.Success && nodeKinds.TryGetValue(emitMatch.Groups[1].Value, out var targetKind))
            {
                hints.Add(new { line = i, character = raw.Length, label = $"  ({targetKind})", tooltip = $"Dispatches to {targetKind} {emitMatch.Groups[1].Value}" });
            }
        }
        return hints;
    }

    private object? HandleDefinition(string uri, int line, int character)
    {
        if (!_docs.TryGetValue(uri, out var doc)) return null;
        var word = ExtractWordAt(doc.Text, line, character);
        if (string.IsNullOrEmpty(word)) return null;

        var target = doc.Symbols.FirstOrDefault(s => string.Equals(s.Name, word, StringComparison.Ordinal));
        if (target is null) return null;

        return new
        {
            uri,
            range = new
            {
                start = new { line = target.Line, character = target.Col },
                end = new { line = target.Line, character = target.EndCol }
            }
        };
    }

    private object? HandleHover(string uri, int line, int character)
    {
        if (!_docs.TryGetValue(uri, out var doc)) return null;
        var word = ExtractWordAt(doc.Text, line, character);
        if (string.IsNullOrEmpty(word)) return null;

        var target = doc.Symbols.FirstOrDefault(s => string.Equals(s.Name, word, StringComparison.Ordinal));
        if (target is null) return null;

        return new
        {
            contents = new { kind = "markdown", value = target.HoverMarkdown }
        };
    }

    private object HandleDocumentSymbols(string uri)
    {
        if (!_docs.TryGetValue(uri, out var doc)) return Array.Empty<object>();
        return doc.Symbols.Select(s => new
        {
            name = s.Name,
            detail = s.Kind,
            kind = MapLspSymbolKind(s.Kind),
            range = new { start = new { line = s.Line, character = 0 }, end = new { line = s.Line, character = s.EndCol } },
            selectionRange = new { start = new { line = s.Line, character = s.Col }, end = new { line = s.Line, character = s.EndCol } }
        }).ToArray();
    }

    private object[] HandleFormatting(string uri)
    {
        if (!_docs.TryGetValue(uri, out var doc)) return [];
        string formatted;
        try { formatted = AorgFormatter.Format(doc.Text); }
        catch (FormatException) { return []; } // incomplete edit; diagnostics already published
        if (formatted == doc.Text) return [];
        var start = new { line = 0, character = 0 };
        var end = new { line = doc.Text.Count(c => c == '\n'), character = doc.Text.Length - doc.Text.LastIndexOf('\n') - 1 };
        return [new { range = new { start, end }, newText = formatted }];
    }

    private object HandleCompletion(string uri)
    {
        var items = new List<object>();
        foreach (var kw in Keywords)
            items.Add(new { label = kw, kind = 14, detail = "keyword" });
        if (_docs.TryGetValue(uri, out var doc))
        {
            foreach (var s in doc.Symbols)
                items.Add(new { label = s.Name, kind = MapCompletionKind(s.Kind), detail = s.Kind });
        }
        return items;
    }

    private static List<SymbolLocation> IndexSymbols(OrgSpec spec, string[] lines)
    {
        var list = new List<SymbolLocation>();

        void Add(string keyword, string name, string kind, string hover)
        {
            var (line, col) = FindDeclarationPosition(lines, keyword, name);
            list.Add(new SymbolLocation(name, kind, line, col, col + name.Length, hover));
        }

        foreach (var en in spec.Enums)
        {
            var hover = $"```aorg\nenum {en.Name} {{ {string.Join(", ", en.Values)} }}\n```";
            var resultOf = spec.Decisions.FirstOrDefault(d => d.Name + "Result" == en.Name && d.ReturnType == en.Name);
            if (resultOf is not null && FindDeclarationPosition(lines, "enum", en.Name) == (0, 0))
            {
                var (line, col) = FindDeclarationPosition(lines, "decision", resultOf.Name);
                list.Add(new(en.Name, "enum", line, col, col + resultOf.Name.Length, hover));
            }
            else Add("enum", en.Name, "enum", hover);
        }

        foreach (var m in spec.Messages)
        {
            var fields = string.Join(", ", m.Fields.Select(f => $"{f.Name}: {f.TypeName}"));
            Add("msg", m.Name, "msg", $"```aorg\nmsg {m.Name}({fields})\n```");
        }

        foreach (var t in spec.Tools)
        {
            var ops = string.Join("\n  ", t.OpDecls.Select(o => $"{o.Name}({string.Join(", ", o.Params.Select(p => $"{p.Name}: {p.TypeName}"))}) -> {o.ReturnType}"));
            Add("tool", t.Name, "tool", $"```aorg\n{McpAorgGenerator.FormatEffect(t.Effect)} tool {t.Name} {{\n  {ops}\n}}\n```");
        }

        foreach (var mem in spec.Memories)
            Add("memory", mem.Name, "memory", $"```aorg\nmemory {mem.Name}: {mem.Kind.ToString().ToLowerInvariant()} {mem.Classification}\n```");

        foreach (var mg in spec.MemoryGroups)
        {
            var grants = string.Join("\n  ", mg.Grants.Select(g => $"{g.Key}: {string.Join(" | ", g.Value)}"));
            Add("group", mg.Name, "group", $"```aorg\ngroup {mg.Name} {{\n  {grants}\n}}\n```");
        }

        foreach (var j in spec.Judges)
            Add("judge", j.Name, "judge", $"```aorg\njudge {j.Name} // tier={j.DecisionTier}, questions={j.Questions.Count}\n```");

        foreach (var d in spec.Decisions)
        {
            var ps = string.Join(", ", d.Params.Select(p => $"{p.Name}: {p.TypeName}"));
            var policy = d.Protocol is null ? d.HitPolicy : $"protocol({d.Protocol.ProtocolKind})";
            Add("decision", d.Name, "decision", $"```aorg\ndecision {d.Name}({ps}) -> {d.ReturnType} {policy}\n```");
        }

        foreach (var r in spec.Roles)
        {
            var timeout = r.EscalateTarget is null ? r.TimeoutAction : $"escalate({r.EscalateTarget})";
            var sla = r.SlaDuration is null ? "" : $" sla {r.SlaDuration} timeout {timeout}";
            Add("role", r.Name, "role", $"```aorg\nrole {r.Name}{sla}\n```");
        }

        foreach (var task in spec.RoleTaskDecls)
        {
            var span = AorgSourceMap.Get(task);
            var kind = span is { File: null } && lines[span.Line - 1].AsSpan(span.Column - 1).StartsWith("approval") ? "approval" : "task";
            var ps = string.Join(", ", task.Params.Select(p => $"{p.Name}: {p.TypeName}"));
            var fields = string.Join(", ", task.ResponseFields.Select(f => $"{f.Name}: {f.TypeName}"));
            Add(kind, task.Name, kind, $"```aorg\n{kind} {task.Name}({ps})\n// response: {fields}\n```");
        }

        foreach (var ag in spec.Agents)
        {
            var thread = ag.ThreadByField is null ? "" : $"[{ag.ThreadByField}]";
            var tokens = ag.MaxTokens is null ? "" : $" tokens {ag.MaxTokens}";
            var tools = ag.Tools.Count == 0 ? "" : $"\n  tools {string.Join(", ", ag.Tools.Select(t => t.AllowedOps is null ? t.ToolName : $"{t.ToolName}({string.Join(", ", t.AllowedOps)})"))}";
            var emits = ag.Emits.Count == 0 ? "" : $"\n  emits {string.Join(", ", ag.Emits.Select(e => $"{e.MsgType} -> {string.Join(" | ", e.Targets)}"))}";
            var summary = $"```aorg\nagent {ag.Name}{thread} {{\n  model \"{ag.ModelTier}\" turns {ag.MaxTurns}{tokens}{tools}{emits}\n  escalates {ag.EscalatesToRole}\n}}\n```";
            Add("agent", ag.Name, "agent", summary);
        }

        foreach (var ac in spec.Actors)
        {
            var keyNote = ac.KeyBy is not null ? $"[{ac.KeyBy.Name}: {ac.KeyBy.TypeName}]" : "";
            var summary = $"```aorg\nactor {ac.Name}{keyNote}\n// state fields: {ac.StateFields.Count}, handlers: {ac.Handlers.Count}\n```";
            Add("actor", ac.Name, "actor", summary);
        }

        foreach (var sk in spec.SkillDecls)
            Add("skill", sk.Name, "skill", $"```aorg\nskill {sk.Name} {{ source: \"{sk.SourcePath}\" }}\n```");

        foreach (var ex in spec.ExternFunctions)
        {
            var ps = string.Join(", ", ex.Params.Select(p => $"{p.Name}: {p.TypeName}"));
            Add("extern", ex.Name, "extern", $"```aorg\nextern {ex.Name}({ps}) -> {ex.ReturnType}\n```");
        }

        foreach (var ln in spec.LearnLoops)
            Add("learn", ln.Name, "learn", $"```aorg\nlearn {ln.Name} // targets=[{string.Join(", ", ln.Targets)}], evaluator=frozen(\"{ln.FrozenEvaluatorPath}\"), step_size={ln.StepSize}\n```");

        return list;
    }

    private static (int Line, int Col) FindDeclarationPosition(string[] lines, string keyword, string name)
    {
        var pattern = $@"\b{Regex.Escape(keyword)}\s+{Regex.Escape(name)}\b";
        for (int i = 0; i < lines.Length; i++)
        {
            var m = Regex.Match(lines[i], pattern);
            if (m.Success)
            {
                var col = lines[i].IndexOf(name, m.Index + keyword.Length, StringComparison.Ordinal);
                return (i, Math.Max(0, col));
            }
        }
        return (0, 0);
    }

    private static int FindBestLineForDiagnostic(string message, string[] lines, List<SymbolLocation> symbols)
    {
        foreach (Match m in Regex.Matches(message, @"'([A-Za-z_][A-Za-z0-9_]*)'"))
        {
            var sym = symbols.FirstOrDefault(s => s.Name == m.Groups[1].Value);
            if (sym is not null) return sym.Line;
        }
        for (int i = 0; i < lines.Length; i++)
            if (lines[i].Contains("policy ", StringComparison.Ordinal)) return i;
        return 0;
    }

    private static string ExtractWordAt(string text, int line, int character)
    {
        var lines = text.Split('\n');
        if (line < 0 || line >= lines.Length) return "";
        var row = lines[line].TrimEnd('\r');
        if (row.Length == 0) return "";
        int pos = Math.Clamp(character, 0, row.Length - 1);
        if (!IsIdentChar(row[pos]) && pos > 0 && IsIdentChar(row[pos - 1])) pos--;
        if (!IsIdentChar(row[pos])) return "";
        int start = pos, end = pos;
        while (start > 0 && IsIdentChar(row[start - 1])) start--;
        while (end + 1 < row.Length && IsIdentChar(row[end + 1])) end++;
        return row[start..(end + 1)];
    }

    private static bool IsIdentChar(char c) => char.IsLetterOrDigit(c) || c == '_';

    private static int MapLspSymbolKind(string kind) => kind switch
    {
        "enum" => 10,
        "msg" => 23,
        "tool" => 11,
        "memory" => 13,
        "group" => 3,
        "judge" or "decision" or "extern" or "task" or "approval" => 12,
        "role" => 8,
        "agent" or "actor" => 5,
        _ => 14
    };

    private static int MapCompletionKind(string kind) => kind switch
    {
        "msg" or "enum" => 22,
        "tool" => 8,
        "judge" or "decision" or "extern" or "task" or "approval" => 3,
        "agent" or "actor" => 7,
        _ => 6
    };

    /// <summary>LSP range for a span in this document (null for spans from imported files). Multi-line spans squiggle their first line.</summary>
    private static object? SpanRange(SourceSpan? span, string[] lines)
    {
        if (span is null || span.File is not null || span.Line < 1 || span.Line > lines.Length) return null;
        int line = span.Line - 1;
        int start = Math.Max(0, span.Column - 1);
        int end = span.EndLine == span.Line ? span.EndColumn - 1 : lines[line].TrimEnd('\r').Length;
        return new { start = new { line, character = start }, end = new { line, character = Math.Max(start + 1, end) } };
    }

    /// <summary>
    /// Model-checking diagnostics: the violated property gets an error with the whole counterexample attached as related
    /// information (one entry per step at its handler), and the guards that let the final actor step through get an
    /// information squiggle with the concrete values that satisfied them.
    /// </summary>
    internal static List<object> BuildVerificationDiagnostics(string uri, string[] lines, OrgSpec spec, VerifyDecl verify, VerificationReport rep)
    {
        var result = new List<object>();
        if (rep.Passed) return result;
        var verifyRange = SpanRange(AorgSourceMap.Get(verify), lines) ?? SpanRange(new SourceSpan(1, 1, 1, 2), lines);

        if (rep.FailureKind == "StateLimitExceeded")
        {
            // The editor caps every run at EditorMaxStates, even when the spec's `max_states` bound allows more.
            var declared = verify.Bounds.TryGetValue("MaxStates", out var ms) && ms.Count > 0 ? Convert.ToInt32(ms[0], System.Globalization.CultureInfo.InvariantCulture) : EditorMaxStates;
            var truncated = declared > EditorMaxStates ? $" The editor run was truncated at {EditorMaxStates} states; the spec allows max_states: {declared}." : "";
            var command = spec.Verifications.Any(v => v.ConservationClaims.Count > 0)
                ? "aorg verify <spec.aorg> --backend induction" : "aorg verify";
            result.Add(Diag(verifyRange!, 2, "AORG_VERIFY_LIMIT",
                $"verify {verify.Name}: state space not exhausted in the editor budget ({rep.ViolatedProperty}).{truncated} Run `{command}` for a full check.", null));
            return result;
        }

        var trace = rep.CounterexampleTrace ?? [];
        var why = OrgModelChecker.ExplainViolation(spec, verify, rep);
        var related = new List<object>();
        for (int i = 0; i < trace.Count; i++)
        {
            var r = SpanRange(trace[i].Location, lines);
            if (r is not null)
                related.Add(new { location = new { uri, range = r }, message = $"Step {i + 1}: [{trace[i].Principal}] {trace[i].Action}" });
        }

        var steps = trace.Count == 0 ? "in the initial state" : $"after {trace.Count} step(s): " +
            string.Join(" → ", trace.Select(s => $"[{s.Principal}] {s.Action}"));
        string message;
        if (why is not null)
        {
            var binds = why.Bindings.Count == 0 ? "" : $" [{string.Join(", ", why.Bindings.Select(kv => $"{kv.Key}={kv.Value}"))}]";
            message = $"verify {verify.Name}: {rep.FailureKind} '{why.Property}' violated{(why.Instance is null ? "" : $" by {why.Instance}")}{binds} {steps}";
        }
        else
        {
            message = $"verify {verify.Name}: {rep.FailureKind} {rep.ViolatedProperty} {steps}";
        }
        var propRange = SpanRange(why?.Location, lines) ?? verifyRange!;
        result.Add(Diag(propRange, 1, "AORG_VERIFY", message, related));

        var lastActorStep = trace.LastOrDefault(s => s.Guards is { Count: > 0 });
        if (lastActorStep is not null)
        {
            int stepNo = trace.ToList().IndexOf(lastActorStep) + 1;
            foreach (var g in lastActorStep.Guards!)
            {
                var gr = SpanRange(g.Location, lines);
                if (gr is null) continue;
                var binds = g.Bindings.Count == 0 ? "" : $" with {string.Join(", ", g.Bindings.Select(kv => $"{kv.Key}={kv.Value}"))}";
                var verdict = g.Kind == "if" ? (g.Passed ? "took the then-branch" : "took the else-branch") : g.Passed ? "let the counterexample through" : "blocked the message";
                result.Add(Diag(gr, 3, "AORG_VERIFY_GUARD",
                    $"`{g.Kind} {g.Expression}` {verdict}{binds} (step {stepNo} of the {rep.ViolatedProperty} counterexample)", null));
            }
        }
        return result;
    }

    private static object Diag(object range, int severity, string code, string message, List<object>? related) => related is { Count: > 0 }
        ? new { range, severity, code, source = "aorg", message, relatedInformation = related }
        : new { range, severity, code, source = "aorg", message };

    private static object MakeDiagnostic(int line, int startCol, int endCol, int severity, string code, string message) => new
    {
        range = new
        {
            start = new { line, character = startCol },
            end = new { line, character = Math.Max(startCol + 1, endCol) }
        },
        severity,
        code,
        source = "aorg",
        message
    };

    private static string? UriToPath(string uri)
    {
        if (Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.IsFile)
            return u.LocalPath;
        return null;
    }

    private const int MaxHeaderBytes = 16 * 1024;
    private const int MaxContentBytes = 16 * 1024 * 1024;

    private async Task<string?> ReadMessageAsync(CancellationToken ct)
    {
        var headerBuf = new List<byte>();
        var one = new byte[1];
        while (true)
        {
            int n = await input.ReadAsync(one, ct).ConfigureAwait(false);
            if (n == 0) return null;
            headerBuf.Add(one[0]);
            if (headerBuf.Count > MaxHeaderBytes)
                throw new InvalidDataException("LSP header exceeds maximum allowed size.");
            int len = headerBuf.Count;
            if (len >= 4 && headerBuf[len - 4] == '\r' && headerBuf[len - 3] == '\n'
                         && headerBuf[len - 2] == '\r' && headerBuf[len - 1] == '\n')
                break;
        }

        var headerText = Encoding.ASCII.GetString(headerBuf.ToArray());
        int contentLength = -1;
        foreach (var line in headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
        {
            if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
            {
                if (!int.TryParse(line["Content-Length:".Length..].Trim(), out contentLength))
                    throw new InvalidDataException("Malformed Content-Length header.");
            }
        }
        if (contentLength <= 0 || contentLength > MaxContentBytes)
            throw new InvalidDataException($"Invalid Content-Length: {contentLength}");

        var body = new byte[contentLength];
        int read = 0;
        while (read < contentLength)
        {
            int n = await input.ReadAsync(body.AsMemory(read, contentLength - read), ct).ConfigureAwait(false);
            if (n == 0) return null;
            read += n;
        }
        return Encoding.UTF8.GetString(body);
    }

    private Task SendResponseAsync(JsonElement id, object? result, CancellationToken ct)
        => SendRawAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }), ct);

    private Task SendErrorAsync(JsonElement id, int code, string message, CancellationToken ct)
        => SendRawAsync(JsonSerializer.Serialize(new
        {
            jsonrpc = "2.0",
            id = id.ValueKind == JsonValueKind.Undefined ? (object?)null : id,
            error = new { code, message }
        }), ct);

    private Task SendNotificationAsync(string method, object @params, CancellationToken ct)
        => SendRawAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", method, @params }), ct);

    private async Task SendRawAsync(string json, CancellationToken ct)
    {
        var bytes = Encoding.UTF8.GetBytes(json);
        var header = Encoding.ASCII.GetBytes($"Content-Length: {bytes.Length}\r\n\r\n");
        await _writeLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await output.WriteAsync(header, ct).ConfigureAwait(false);
            await output.WriteAsync(bytes, ct).ConfigureAwait(false);
            await output.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
