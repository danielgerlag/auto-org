using System.Diagnostics;
using System.Text.Json.Nodes;
using AutoOrg.Core;
using AutoOrg.Runtime;
using AutoOrg.Verify;
using AutoOrg.Visualizer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;

namespace AutoOrg.Server;

/// <summary>Checks a program without deploying it. The answer says how far it got: parsed, analyzed, model-checked, sealed.</summary>
internal static class VerifyHttp
{
    public static void MapEndpoint(WebApplication app, ServerSecurityPolicy security) => app.MapRead(security, "/v1/verify", async ctx =>
    {
        if (!ServerJsonHelpers.TryParseJsonObject(await ctx.ReadBodyAsync(), out var body, out var parseError))
            return Unreadable(parseError);
        return body!["aorgSource"] is JsonValue value && value.TryGetValue<string>(out var source) && !string.IsNullOrWhiteSpace(source)
            ? Verify(source)
            : Unreadable("Missing 'aorgSource'.");
    }, method: "POST");

    private static IResult Unreadable(string error) => Results.Json(new { ok = false, stage = "parse", error }, statusCode: StatusCodes.Status400BadRequest);

    private static IResult Verify(string aorgSource)
    {
        var parseSw = Stopwatch.StartNew();
        OrgSpec spec;
        try
        {
            spec = AorgParser.ParseSelfContained(aorgSource);
            parseSw.Stop();
        }
        catch (AorgNestingException ex) { return Unreadable(ex.Message); }
        catch (Exception ex)
        {
            parseSw.Stop();
            return Results.Json(new
            {
                ok = false,
                failedStage = "parse",
                parse = new { ok = false, elapsedMs = Math.Round(parseSw.Elapsed.TotalMilliseconds, 2), error = ex.Message }
            });
        }

        var parseSummary = new
        {
            ok = true,
            elapsedMs = Math.Round(parseSw.Elapsed.TotalMilliseconds, 2),
            orgName = spec.Name,
            orgVersion = spec.Version,
            actors = spec.Actors.Count,
            agents = spec.Agents.Count,
            judges = spec.Judges.Count,
            decisions = spec.Decisions.Count,
            tools = spec.Tools.Count,
            roles = spec.Roles.Count,
            domains = spec.Domains.Count,
            policies = spec.Policies.Count,
            messages = spec.Messages.Count,
            verifies = spec.Verifications.Count
        };

        var emptyConfig = new OrgRuntimeConfig(
            new Dictionary<string, ModelTierBinding>(),
            new Dictionary<string, DecisionTierBinding>());
        var topology = OrgTopologyBuilder.BuildTopology(spec, emptyConfig, null);
        var staticSw = Stopwatch.StartNew();
        var diags = StaticAnalyzer.Analyze(spec);
        staticSw.Stop();
        var errors = diags.Where(d => d.Severity == "ERROR").Select(d => new { code = d.Code, severity = d.Severity, message = d.Message }).ToArray();
        var warnings = diags.Where(d => d.Severity != "ERROR").Select(d => new { code = d.Code, severity = d.Severity, message = d.Message }).ToArray();
        var staticSummary = new
        {
            ok = errors.Length == 0,
            elapsedMs = Math.Round(staticSw.Elapsed.TotalMilliseconds, 2),
            errorCount = errors.Length,
            warningCount = warnings.Length,
            errors,
            warnings
        };
        if (errors.Length > 0)
        {
            return Results.Json(new
            {
                ok = false,
                failedStage = "static",
                parse = parseSummary,
                staticAnalysis = staticSummary,
                topology
            });
        }

        var verifySw = Stopwatch.StartNew();
        long totalStates = 0, totalTransitions = 0;
        bool allPassed = true;
        var blocks = new List<object>();
        foreach (var v in spec.Verifications)
        {
            var rep = OrgModelChecker.Verify(spec, v, maxStates: 50_000);
            totalStates += rep.ExploredStates;
            totalTransitions += rep.TransitionsExplored;
            if (!rep.Passed) allPassed = false;
            var trace = rep.CounterexampleTrace?.Take(30).Select(step => new
            {
                node = step.Node,
                action = step.Action,
                consumed = step.Consumed,
                changes = step.Changes
            }).ToArray();
            blocks.Add(new
            {
                verifyName = rep.VerifyName,
                passed = rep.Passed,
                exploredStates = rep.ExploredStates,
                transitionsExplored = rep.TransitionsExplored,
                elapsedMs = rep.ElapsedMs,
                violatedProperty = rep.ViolatedProperty,
                failureKind = rep.FailureKind,
                coverage = rep.Coverage is not { } c ? null : new
                {
                    handlersTotal = c.HandlersTotal,
                    handlersCompleted = c.HandlersCompleted,
                    branchesTotal = c.BranchesTotal,
                    branchesTaken = c.BranchesTaken,
                    decisionRowsTotal = c.DecisionRowsTotal,
                    decisionRowsHit = c.DecisionRowsHit,
                    vacuousInvariants = c.VacuousInvariants
                },
                counterexampleTrace = trace
            });
        }
        verifySw.Stop();
        var verifySummary = new
        {
            ok = allPassed,
            elapsedMs = Math.Round(verifySw.Elapsed.TotalMilliseconds, 2),
            blocksCount = blocks.Count,
            totalStates,
            totalTransitions,
            blocks
        };

        var sealSw = Stopwatch.StartNew();
        var bundle = OrgBundle.Build(spec, aorgSource);
        sealSw.Stop();
        var sealSummary = new
        {
            ok = allPassed,
            elapsedMs = Math.Round(sealSw.Elapsed.TotalMilliseconds, 2),
            lawSha256 = bundle.LawSha256,
            contractSha256 = bundle.ContractSha256
        };

        return Results.Json(new
        {
            ok = allPassed,
            failedStage = allPassed ? null : "verify",
            parse = parseSummary,
            staticAnalysis = staticSummary,
            modelCheck = verifySummary,
            seal = sealSummary,
            topology
        });
    }
}
