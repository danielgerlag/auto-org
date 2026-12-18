using System.Text;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Runtime.Maf;
using AutoOrg.Verify;
using DocumentReviewDesk.Contracts;

var deskDir = File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "desk.aorg"))
    ? Directory.GetCurrentDirectory()
    : File.Exists(Path.Combine(Directory.GetCurrentDirectory(), "..", "desk.aorg"))
        ? Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), ".."))
        : Path.Combine(Directory.GetCurrentDirectory(), "examples", "DocumentReviewDesk");

var aorgSource = await File.ReadAllTextAsync(Path.Combine(deskDir, "desk.aorg"));
var spec = AorgParser.Parse(aorgSource);
var proof = ProofCertifier.Certify(spec);
if (proof.Certificate is not { } certificate) throw new Exception(string.Join("; ", proof.Failures));
var bundle = ProofCertifier.Seal(spec, aorgSource, certificate);

Console.WriteLine($"Verified `{spec.Name}` ({certificate.Coverage.ExploredStates} states, {certificate.Coverage.PropertiesProved} properties)");

for (int i = 0; i < args.Length - 1; i++)
{
    if (args[i] == "--export-bundle")
    {
        await File.WriteAllTextAsync(args[i + 1], bundle.ToManifestJson());
        Console.WriteLine($"Exported verified OrgBundle -> {args[i + 1]}");
        return;
    }
}

var config = OrgRuntimeConfig.FromBindingsFile(Path.Combine(deskDir, "bindings", "aorg.dev.toml"), spec);

await using var engine = new OrgFabricEngine(
    bundle,
    ProofPolicy.DevBfs,
    config,
    toolAdapters: [],
    roleTaskHandler: new AutoRespondRoleTaskHandler(spec));

// Upload sample files from examples/DocumentReviewDesk/sample-files/ into the org's file store
var sampleDir = Path.Combine(deskDir, "sample-files");
var docFile = await engine.Files.PutBytesAsync(engine.FileScope, await File.ReadAllBytesAsync(Path.Combine(sampleDir, "invoice-042.pdf")), "application/pdf", "invoice-042.pdf");
var csvFile = await engine.Files.PutBytesAsync(engine.FileScope, await File.ReadAllBytesAsync(Path.Combine(sampleDir, "line-items.csv")), "text/csv", "line-items.csv");
var pngFile = await engine.Files.PutBytesAsync(engine.FileScope, await File.ReadAllBytesAsync(Path.Combine(sampleDir, "receipt-stamp.png")), "image/png", "receipt-stamp.png");

Console.WriteLine($"Uploaded invoice={docFile.Id} ({docFile.SizeBytes} B), csv={csvFile.Id}, png={pngFile.Id}");

var req = new ReviewRequest("CASE-042", docFile, [csvFile, pngFile]);
await engine.SubmitExternalAsync("CASE-042", "External", DocumentReviewDeskNames.Actors.IntakeActor, nameof(ReviewRequest), req.ToPayload());

Console.WriteLine("\nFlight log:");
foreach (var ev in engine.FlightLog.Where(f => f.CorrelationId == "CASE-042"))
    Console.WriteLine($"  • {ev.EventKind,-24} | {ev.Principal,-26} | {ev.Detail}");

var output = engine.GetExternalOutputs("CASE-042").SingleOrDefault()
    ?? throw new InvalidOperationException("Expected ReviewCompleted output to External.");

Console.WriteLine($"\nSummary: {output.Payload["summary"]}");
if (OrgFile.TryFromObject(output.Payload["report"], out var reportFile, out _) && reportFile is not null)
{
    var loaded = await engine.Files.ReadBytesAsync(engine.FileScope, reportFile.Id)
        ?? throw new InvalidOperationException($"Report file '{reportFile.Id}' missing from file store.");
    Console.WriteLine($"\n--- Generated Report: {reportFile.Filename} ({reportFile.Id}, sha256={reportFile.Sha256[..12]}...) ---");
    Console.WriteLine(Encoding.UTF8.GetString(loaded.Bytes));
}
