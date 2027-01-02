#!/usr/bin/env python3
"""Prove the desktop acceptance tests can fail: break one safeguard at a time and require the named test to notice.

Runs against a scratch copy of the source tree, so a crash can't leave a safeguard broken in the checkout.
"""
from __future__ import annotations

import argparse
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DESKTOP = "src/maf/AutoOrg.Server/Desktop/"
HOSTED = "src/maf/AutoOrg.Server/Hosted/"
MOVING = "src/maf/AutoOrg.Server/Moving/"
EVENTS = "src/maf/AutoOrg.Server/Events/"
# (safeguard, file, original, broken, test that must fail)
SAFEGUARDS = [
    ("approvals need the owner", DESKTOP + "OwnerGate.cs",
     "if (await ConsumeGrantAsync(ctx, body) is null) await next(ctx);", "if (true) await next(ctx);", "P1-06"),
    ("live changes need the owner", DESKTOP + "OwnerGate.cs",
     "return candidate.LawSha256 != record.LawSha256 ||", "return false && candidate.LawSha256 != record.LawSha256 ||", "P1-07"),
    ("binding changes need the owner", DESKTOP + "OwnerGate.cs",
     '|| (bindings ?? "") != (record.BindingsToml ?? "");', ";", "P1-09"),
    ("a proposal is tied to its generation", DESKTOP + "OwnerGate.cs",
     "current.Generation != p.Generation ||", "false ||", "P1-10",
     ("record.Generation != generation ||", "false ||")),  # checked again when the approved request arrives
    ("user verification is required", DESKTOP + "OwnerPasskey.cs",
     "AllowedCredentials = current.All().Select(Describe).ToList(),\n            UserVerification = UserVerificationRequirement.Required",
     "AllowedCredentials = current.All().Select(Describe).ToList(),\n            UserVerification = UserVerificationRequirement.Discouraged", "P1-10b"),
    ("drafts simulate tools", DESKTOP + "DesktopProfile.cs",
     "if (rec.IsDraft) return effective;", "", "P1-11"),
    ("draft state stays apart", DESKTOP + "DesktopProfile.cs",
     '$"{rec.InboxScope}~draft"', "rec.InboxScope", "P1-11"),
    ("the environment is not readable", DESKTOP + "DesktopProfile.cs",
     "if (NonSecretReference().IsMatch(toml))", "if (false)", "P1-11b"),
    ("a reset discards what was waiting", DESKTOP + "OwnerReset.cs",
     "foreach (var task in await tasks.ListAsync(scope, default).ConfigureAwait(false)) await tasks.TryRemoveAsync(scope, task.TaskId, default).ConfigureAwait(false);", "", "P1-12"),
    ("host names are checked", DESKTOP + "OwnerGate.cs",
     'ctx.Request.Host is not { Host: "localhost" or "127.0.0.1" } host || host.Port != _profile.Port', "false", "other sites and hosts"),
    ("whoever answers proves to be the host", DESKTOP + "DesktopHost.cs",
     ", ConnectCallback = HostIdentity.ConnectAsync", "", "whoever has the port"),
    ("a proof is good for one port", DESKTOP + "HostIdentity.cs",
     "aorg host\\n{port}\\n{challenge}", "aorg host\\n{challenge}", "whoever has the port"),
    ("one offer arrives at a time", MOVING + "IncomingMoves.cs",
     'owner.Store.LockAsync("offers", ct)', 'owner.Store.LockAsync(Guid.NewGuid().ToString(), ct)', "what arrives is checked"),
    ("a move that is taken back late leaves a newer one alone", MOVING + "IncomingMoves.cs",
     "if (!IsHeld(owner, move.OrgId) && ", "if (", "taking back an earlier move"),
    ("a cancelled move is taken back in the end", MOVING + "OutgoingMoves.cs",
     "if (now - pending.Since < LongestWithdrawal)", "if (false)", "a move that is cancelled while the server is down"),
    ("history is restored", DESKTOP + "FlightJournal.cs",
     "engine.RestoreFlightLog(Read(path));", "", "P1-05"),
    ("a redeploy is not a resume", DESKTOP + "OwnerGate.cs",
     'if (record.Status != "active" && !action.Equals("upgrade", StringComparison.OrdinalIgnoreCase)) return true;', "", "redeploying identical"),
    ("source is self-contained", "src/core/AutoOrg.Core/AorgParser.cs",
     "if (_selfContained)", "if (false)", "source can’t pull in"),
    # Proposal and inspection both consult this decision. Mutating only the proposal
    # leaves the inspection blocked and tests an internal error instead of the invariant.
    ("running a program needs the owner", DESKTOP + "DesktopConnections.cs",
     'return ($"Connect the tool {target.Name}", points);',
     'return target.Url is null ? null : ($"Connect the tool {target.Name}", points);', "P2-11 running a program"),
    ("raising a spending limit needs the owner", DESKTOP + "DesktopConnections.cs",
     'return next > Spend.LimitFor(orgId, org.InboxScope) ? "Raising a spending limit needs your passkey." : null;', "return null;", "P2-10 raising"),
    ("a live organization's secrets need the owner", DESKTOP + "DesktopConnections.cs",
     '"secrets" => Users(live, o => DesktopProfile.SecretNames(o.BindingsToml).Contains(name)),', '"secrets" => [],', "a secret a live"),
    ("spending is counted", DESKTOP + "SpendMeter.cs",
     "account.Usd - _usd + Math.Max(0, cost ?? _usd)", "account.Usd - _usd", "P2-10 calls stop"),
    ("secrets are redacted", DESKTOP + "SecretRedactor.cs",
     "foreach (var form in Current().Forms)", "foreach (var form in Array.Empty<string>())", "P2-09"),
    ("the owner reads the consent page unmasked", DESKTOP + "SecretRedactor.cs",
     'path.StartsWithSegments("/owner") ||', "", "the consent page shows what is approved"),
    ("paths are matched exactly", DESKTOP + "OwnerGate.cs",
     "i < segs.Length && segs[i] == value;", "i < segs.Length && segs[i].Equals(value, StringComparison.OrdinalIgnoreCase);", "a path in another letter case"),
    ("an approval covers the connections shown", DESKTOP + "OwnerGate.cs",
     "grant.Generation is not null && grant.Connections != ConnectionsAfter(record!, body)", "false", "the model on the approval page"),
    ("a slow connection change is checked again", DESKTOP + "DesktopConnections.cs",
     "if (!approved && await UsersAsync(kind, name, CancellationToken.None)", "if (false && await UsersAsync(kind, name, CancellationToken.None)", "the model on the approval page"),
    ("the diff shows every differing character", DESKTOP + "ConsentSummary.cs",
     'var now = after.Replace("\\r\\n", "\\n").Split', 'var now = after.ReplaceLineEndings("\\n").Split', "a line ending that only"),
    ("spending never goes down", "src/maf/AutoOrg.Runtime.Maf/ModelCapabilities.cs",
     "(inputTokens, outputTokens) = (Math.Max(0, inputTokens), Math.Max(0, outputTokens));", "", "a service that reports impossible"),
    ("invisible characters are marked", DESKTOP + "owner.js",
     "\\p{Default_Ignorable_Code_Point}\\u2800", "", "invisible characters are shown"),
    ("a connection of either kind counts as used", DESKTOP + "ModelConnection.cs",
     '(string.Equals(provider.Trim(), OpenRouter, StringComparison.OrdinalIgnoreCase)\n                || _keyProviders.Values.Any(p => string.Equals(p.Name, provider.Trim(), StringComparison.OrdinalIgnoreCase)))',
     "string.Equals(provider, Current?.Driver, StringComparison.OrdinalIgnoreCase)", "a model connection of another kind"),
    ("live work survives a return to draft", DESKTOP + "OwnerGate.cs",
     '&& await WasLiveAsync(orgId, ctx.RequestAborted)) draft = false;', "&& false) draft = false;", "work stored while live"),
    ("delayed work needs the owner", DESKTOP + "OwnerGate.cs",
     "return Access.Delivery;", "return Access.Agent;", "D1-01"),
    ("a late repeat needs a check", DESKTOP + "DelayedWork.cs",
     "item.NeedsConfirmation && !checkedFirst)", "false)", "D1-02"),
    ("errors of delayed work are redacted", DESKTOP + "DelayedWork.cs",
     "batch.LastError is { } error ? redactor.Redact(error) : null", "batch.LastError", "D1-03"),
    ("double slashes are refused", DESKTOP + "OwnerGate.cs",
     """if (path.Contains("//", StringComparison.Ordinal) || path.Contains('\\\\'))""", "if (false)", "an approved request can only go"),

    ("ids lead only into the caller's own part", HOSTED + "HostedAccess.cs",
     # Only bypass qualification for an internal ID. Public IDs such as desk-7k2 must still work.
     "parts[2] = owner.Inside(parts[2]);",
     "parts[2] = parts[2].Length > owner.Prefix.Length && parts[2].IndexOf(HostOwner.KeySeparator) == owner.Key.Length"
     " ? parts[2] : owner.Inside(parts[2]);", "P3-02 nothing says"),
    ("streams are cut to the caller's part", "src/maf/AutoOrg.Server/ControlPlaneHostBuilder.cs",
     "hosted is null ? null : ctx => OwnerGate.CallerOf(ctx).Owner.Owns", "null", "P3-02 pages that stay open"),
    ("a token has to be made out to this server", HOSTED + "HostedTokens.cs",
     "RequireAudience = true,", "ValidateAudience = false,", "P3-03 only a good token"),
    ("a token has to be signed", HOSTED + "HostedTokens.cs",
     "RequireSignedTokens = true,", "RequireSignedTokens = false, SignatureValidator = (t, _) => new JsonWebToken(t),", "P3-03 only a good token"),
    ("a withdrawn token stops working", HOSTED + "HostedTokens.cs",
     "if (!active)", "if (false)", "P3-03 a withdrawn token"),
    ("a token doesn't open the owner's pages", HOSTED + "HostedAccess.cs",
     'if (bearer is not null || ctx.Request.Headers.ContainsKey("Authorization"))', "if (false)", "an AI app’s token can’t act",
     ("if (ReadSession(ctx) is not { } person)", "if ((bearer is null ? ReadSession(ctx) : await AdmitAgentAsync(ctx, bearer)) is not { } person)"),
     ("if (!IsRead(method) && ctx.Request.Headers.Origin.ToString() != _options.Origin)", "if (bearer is null && !IsRead(method) && ctx.Request.Headers.Origin.ToString() != _options.Origin)")),
    ("other sites can't use a person's cookie", HOSTED + "HostedAccess.cs",
     "if (!IsRead(method) && ctx.Request.Headers.Origin.ToString() != _options.Origin)", "if (false)", "another site can’t use"),
    ("no spelling of an address opens it", HOSTED + "HostedAccess.cs",
     "if (ReadSession(ctx) is not { } person)", "if (IsRead(method) && segs.Any(s => s.Any(char.IsAsciiLetterUpper))) return (true, null);\n        if (ReadSession(ctx) is not { } person)", "nothing opens without a credential"),
    ("the first passkey takes a fresh sign-in", HOSTED + "HostedAccess.cs",
     "SignedInAt is { } at && DateTimeOffset.UtcNow - at < TimeSpan.FromMinutes(5);", "true;", "a second passkey needs the first"),
    ("organizations reach only the public internet", DESKTOP + "OutboundHttp.cs",
     "publicOnly ? !IsPublic(ip) : IsBlocked(ip)", "IsBlocked(ip)", "organizations can’t use the server"),
    ("only listed bindings are allowed", HOSTED + "HostedBindings.cs",
     """if (!mcp && !Is(tool.Backend, "http")) throw""", "if (false) throw", "organizations can’t use the server",
     ('throw No($"[externs.{name}] must be', 'if (false) throw No($"[externs.{name}] must be')),
    ("an approval is carried out once", DESKTOP + "OwnerGate.cs",
     "(proposal is null || !owner.Proposals.TryApply(ceremony.ProposalId))", "proposal is null", "P3-04 an approval",
     ("record.Generation != generation ||", "false ||"), ("current.Generation != p.Generation ||", "false ||")),  # a second one is also out of date
    ("an approval holds the connections on every replica", DESKTOP + "DesktopConnections.cs",
     'await using var turn = await _owner.Store.LockAsync("connections", ct).ConfigureAwait(false);', "", "what an approval connects to"),
    ("a stored secret is tied to its owner", HOSTED + "SecretSealer.cs",
     'private string Purpose(string name) => $"{owner}\\n{name}";', 'private string Purpose(string name) => $"{owner[..0]}\\n{name}";', "secrets are unreadable"),
    ("one person's secrets don't mask another's pages", DESKTOP + "DesktopConnections.cs",
     "public SecretRedactor Redactor { get; } = new();", "private static readonly SecretRedactor Everyone = new();\n    public SecretRedactor Redactor => Everyone;", "one person’s secrets"),
    ("the audit log only grows", "src/maf/AutoOrg.Plugin.Postgres/PostgresHostStore.cs",
     "WHEN (OLD.log = '{AuditLog}')", "WHEN (FALSE)", "P3-05"),
    ("a moved organization starts only when released", MOVING + "IncomingMoves.cs",
     "if (!ServerSecurityPolicy.FixedTimeEquals(OrgParcel.Hash(release), move.ReleaseSha256))", "if (false)", "what arrives is checked"),
    ("only its computer takes a move back", MOVING + "IncomingMoves.cs",
     "if (!ServerSecurityPolicy.FixedTimeEquals(OrgParcel.Hash(release), move.WithdrawalSha256))", "if (false)", "what arrives is checked"),
    ("a cancelled move is finished after a crash", MOVING + "OutgoingMoves.cs",
     "await KeepAsync(await registry.GetAsync(move.OrgId, ct).ConfigureAwait(false), move, ct).ConfigureAwait(false);", "", "P3-06 the computer dies while cancelling"),
    ("a decision has one name on every replica", "src/maf/AutoOrg.Server/OrgMounts.cs",
     "_hosted?.DecisionKey ?? DeferredRoleTaskInbox.IdKeyFrom(srvCfg)", "DeferredRoleTaskInbox.IdKeyFrom(srvCfg)", "a decision that was answered"),
    ("each person has a share", HOSTED + "TurnShare.cs",
     "private readonly SemaphoreSlim _free = new(places, places);", "private readonly SemaphoreSlim _free = new(1000, 1000);", "one person’s slow work"),
    ("replies are limited", DESKTOP + "OutboundHttp.cs",
     "return (_read += read) <= Limited.MaxBytes", "return (_read += read) >= 0", "a service that never stops sending doesn’t"),
    ("one event can't fill a shared server's memory", DESKTOP + "OutboundHttp.cs",
     "return Math.Max(longest, _read) > Limited.MaxEventBytes", "return Math.Max(longest, _read) < 0", "E2-26"),
    ("what arrives live follows the live rules", "src/maf/AutoOrg.Server/Moving/OrgParcel.cs",
     "if (parcel.ToolMode == OrgDeploymentRecord.LiveMode && ConsentSummary.NotForLive", "if (false && ConsentSummary.NotForLive", "what arrives is checked"),
    ("drafts don't listen", EVENTS + "EventListener.cs",
     'record is { Status: "active", IsDraft: false }', 'record is { Status: "active" }', "E1-09"),
    ("too many messages stop it", EVENTS + "EventListener.cs",
     "if (next.Recent.Count >= entry.MaxPerHour)", "if (false)", "E1-08 answering itself"),
    ("starting again after that needs the owner", EVENTS + "EventListener.cs",
     "state.StoppedBy == EventState.OverLimit && !approved(ctx)", "false", "E1-08 answering itself"),
    ("resuming doesn't start the count again", EVENTS + "EventState.cs",
     "Recent = StoppedBy == OverLimit ? [] : Recent", "Recent = []", "E1-24"),
    ("the first approval says what is read", DESKTOP + "OwnerGate.cs",
     "mine.FirstConsent(body)", "mine.InspectionConsent(body)", "E1-25"),
    ("a service can't put a secret in a message", EVENTS + "EventListener.cs",
     "result = result.Redacted(connections.RedactorFor(record));", "", "E1-26"),
    ("a place is saved only after its event is stored", EVENTS + "EventListener.Told.cs",
     'await DeliverAsync(record, name, entry, held, about).ConfigureAwait(false);\n                        Reached(held, about, started: false);',
     'Reached(held, about, started: false);\n                        await DeliverAsync(record, name, entry, held, about).ConfigureAwait(false);', "E2-12"),
    ("an event that changed isn't guessed at", EVENTS + "EventListener.Told.cs",
     "if (EventSubscriptions.EventProblem(entry, offered) is { } problem)", "if (offered.Count == 0 && EventSubscriptions.EventProblem(entry, offered) is { } problem)", "E2-06"),
    ("pausing ends a connection", EVENTS + "EventListener.cs",
     "                End(key);\n", "", "E2-11"),
    ("a dead connection is noticed", EVENTS + "EventListener.Told.cs",
     "if (DateTimeOffset.UtcNow - heardAt > silence)", "if (false)", "E2-07"),
    ("an event can't put a secret in a message", EVENTS + "EventListener.Told.cs",
     ".Redacted(_profile.OwnerOf(record.OrgId).Connections.RedactorFor(record))", "", "E2-17"),
    ("a place in the events can't hold a secret", EVENTS + "EventListener.Told.cs",
     "if (cursor is not null && held.HasSecret(cursor))", "if (false)", "E2-29"),
    ("resources leave connections for events", EVENTS + "EventListener.Told.cs",
     "place.CurrentCount <= StreamsPerOwner / 2 || ", "", "E2-28"),
    ("one replica is told at a time", EVENTS + "EventListener.Told.cs",
     "held.LeasedTo != _me && held.LeasedUntil > now", "false", "E2-18"),
    ("a server without events isn't asked", EVENTS + "McpEvents.cs",
     "if (!AreOffered(link)) return [];", "", "E2-09"),
    ("a repeated check has the same key", EVENTS + "EventListener.cs",
     "item.Payload[McpGateway.IdempotencyArgument] = next.MessageKey(item);", "", "E1-04 a crash after"),
    ("one replica checks at a time", EVENTS + "EventListener.Told.cs",
     "held.LeasedTo != _me && held.LeasedUntil > now", "false", "E1-15"),
    ("an unlabelled tool isn't read before the owner agrees", DESKTOP + "DesktopConnections.cs",
     "if (labelled && InspectionConsent(body) is null) return null;", "return null;", "E1-21"),
    ("a shape has no secrets", DESKTOP + "ToolConnections.cs",
     "result = result.Redacted(_redactor);\n        var shape", "var shape", "E1-29"),
    ("a program with a secret is the one that was connected", DESKTOP + "ToolConnections.cs",
     "DesktopProfile.ResolveSecrets(text, DesktopProfile.UnresolvedSecret)", "text", "E1-28"),
    ("replicas don't ask again before it is time", EVENTS + "EventListener.Told.cs",
     "if (!held.IsDue(now, signedIn))", "if (false)", "E1-30"),
    ("a shape has no values", EVENTS + "EventMapper.cs",
     'JsonValueKind.String => "text"', "JsonValueKind.String => value.GetValue<string>()", "E1-22 the AI app learns"),
    ("an app is told that it missed something", "src/core/AutoOrg.Runtime/InboxStores.cs",
     "more, from < purged)", "more, false)", "E3-04"),
    ("a place belongs to one run of an organization", EVENTS + "OutputFeed.cs",
     "(from, truncated) = theirs == run ? (seq, false) : (0, true);", "(from, truncated) = (seq, false);", "E3-05"),
    ("only what is sent to the outside can be followed", EVENTS + "OutputFeed.cs",
     "if (message is not null && Of(org.Engine.ActiveBundle.Spec).All(o => o.Message != message))", "if (false)", "E3-08"),
    ("a stream ends with its app", DESKTOP + "McpStdioServer.cs",
     "new ClosingStream(Console.OpenStandardInput(), closed.Cancel)", "Console.OpenStandardInput()", "E3-08"),
    ("following an event doesn't start the host", EVENTS + "EventsServer.cs",
     "using var http = await link.ConnectAsync(ct, start: false);", "using var http = await link.ConnectAsync(ct);", "E3-03"),
    ("an app that leaves out what is old isn't told of the same gap twice", EVENTS + "OutputFeed.cs",
     "(from, truncated, more) = (old[^1].Seq, true,", "(from, truncated, more) = (from, true, false &&", "E3-14"),
    ("a stream is never silent for longer than was promised", EVENTS + "EventsServer.cs",
     "await BeatDuringAsync(reading);", "", "E3-15"),
    ("a program whose app is gone ends", DESKTOP + "McpStdioServer.cs",
     "closed.Token.Register(() => _ = LeaveWhenStuckAsync(stdout));", "", "E3-16"),
    ("a stopped stream doesn't garble the others", EVENTS + "EventsServer.cs",
     "link.IsLocal ? default : ct);", "ct);", "E3-12"),
    ("a person's open streams are limited", EVENTS + "EventsServer.cs",
     "(_, open) => open + 1) > MaxStreams)", "(_, open) => open + 1) > int.MaxValue)", "E3-11"),
    ("a stream on a server ends in time", EVENTS + "EventsServer.cs",
     "ended.CancelAfter(_maxStream);", "", "E3-10"),
    ("organizations recover independently", "src/maf/AutoOrg.Server/Background/OutboxRecoveryService.cs",
     "_running[target.OrgId] = RecoverAsync(target, PlacesFor(target.Owner), stopping);",
     "RecoverAsync(target, PlacesFor(target.Owner), stopping).GetAwaiter().GetResult();", "one person’s stuck deliveries"),
]



# Use the safeguard name as an assertion message unless the case already names the invariant.
ASSERTIONS = {"a repeated check has the same key": "listener replay must reuse the original inbox identities"}

# These checks first rule out an operational failure, then call assert.fail
# for the observed regression. An ordinary comparison with the same message
# (e.g. child exit 1 vs 0) is insufficient evidence.
EXPLICIT_FAILURES = {
    "spending is counted",
    "a person's open streams are limited",
    "the owner reads the consent page unmasked", "an approval is carried out once",
    "resources leave connections for events", "a program with a secret is the one that was connected",
    "whoever answers proves to be the host", "a proof is good for one port",
    "a reset discards what was waiting", "running a program needs the owner",
    "the environment is not readable", "organizations reach only the public internet",
    "only listed bindings are allowed", "ids lead only into the caller's own part",
    "an approval holds the connections on every replica", "a decision has one name on every replica",
    "one offer arrives at a time", "a program whose app is gone ends", "a stream ends with its app",
    "a stopped stream doesn't garble the others",
}


class Inconclusive(ValueError):
    """The process did not prove whether this mutation was detected."""


def parse_results(output: str, exit_code: int) -> list[dict]:
    """Read the Node 24 reporter stream. IDs are local to one entry file, including imported cases."""
    if exit_code not in (0, 1):
        raise Inconclusive(f"Node exited with status {exit_code}")
    try:
        events = [json.loads(line) for line in output.splitlines()]
        if not events or events[-1]["type"] != "test:summary":
            raise Inconclusive("missing final Node summary")
        summary = events.pop()
        counts = summary["counts"]
        if counts["cancelled"]:
            failure = next((e for e in events if e["type"] == "test:fail"), {})
            raise Inconclusive(f"Node cancelled or timed out a test: {failure.get('name')} {failure.get('message')}")
        if not counts["tests"]:
            raise Inconclusive("no matching tests")
        by_id = {}
        for event in events:
            if (event["type"] not in ("test:pass", "test:fail") or event["kind"] not in ("test", "suite")
                    or any(not isinstance(event[k], str) or not event[k] for k in ("name", "file", "entry"))
                    or any(type(event[k]) is not int or event[k] < 0 for k in ("testId", "parentId", "nesting"))
                    or type(event["skip"]) is not bool or type(event["todo"]) is not bool
                    or not isinstance(event.get("message", ""), str)):
                raise Inconclusive("unexpected Node result")
            key = (event["entry"], event["testId"])
            if key in by_id:
                raise Inconclusive(f"duplicate test ID {key}")
            by_id[key] = event

        leaves = []
        failed_suites = set()
        expected_failed_suites = set()
        for key, event in by_id.items():
            failed = event["type"] == "test:fail"
            if event["kind"] == "suite":
                if failed:
                    if event.get("failure") != "subtestsFailed":
                        raise Inconclusive(f"suite setup/teardown failed: {event.get('message')}")
                    failed_suites.add(key)
                continue
            leaf = event.copy()
            names = [event["name"]]
            ancestor = event
            while ancestor["nesting"] > 0:
                parent_key = (event["entry"], ancestor["parentId"])
                parent = by_id[parent_key]
                if parent["kind"] != "suite" or parent["nesting"] != ancestor["nesting"] - 1:
                    raise Inconclusive("invalid suite nesting")
                if failed:
                    expected_failed_suites.add(parent_key)
                names.append(parent["name"])
                ancestor = parent
            if ancestor["parentId"] != 0:
                raise Inconclusive("top-level result has a parent")
            leaf["identity"] = (event["entry"], event["file"], *reversed(names))
            leaves.append(leaf)
        if expected_failed_suites != failed_suites:
            raise Inconclusive("unexpected suite failure or missing parent result")
        actual = {
            "tests": len(leaves), "suites": len(events) - len(leaves),
            "failed": sum(e["type"] == "test:fail" for e in leaves),
            "skipped": sum(e["skip"] for e in leaves), "todo": sum(e["todo"] for e in leaves),
        }
        actual["passed"] = len(leaves) - actual["failed"] - actual["skipped"] - actual["todo"]
        if (any(type(counts[k]) is not int or counts[k] != n for k, n in actual.items())
                or summary["success"] is not (exit_code == 0)
                or bool(actual["failed"]) != bool(exit_code)):
            raise Inconclusive("Node results disagree with summary or exit status")
        return leaves
    except (KeyError, TypeError, json.JSONDecodeError) as exc:
        raise Inconclusive(f"malformed Node results: {exc}") from exc


def find_control(leaves: list[dict], entry: str, pattern: str) -> tuple:
    if any(e["type"] != "test:pass" for e in leaves):
        raise Inconclusive("the unmodified control failed")
    targets = [e for e in leaves if e["entry"] == entry and re.search(re.escape(pattern) + r"\b", e["name"])]
    if len(targets) != 1:
        raise Inconclusive(f"expected exactly one control for {pattern!r}, found {len(targets)}")
    if targets[0]["skip"] or targets[0]["todo"]:
        raise Inconclusive(f"skipped control for {pattern!r} (check Docker or AORG_TEST_POSTGRES)")
    return targets[0]["identity"]


def detected(run: subprocess.CompletedProcess, identity: tuple, safeguard: str) -> bool:
    leaves = parse_results(run.stdout, run.returncode)
    if len(leaves) != 1 or leaves[0]["identity"] != identity:
        raise Inconclusive(f"expected only {identity!r}, got {[e['identity'] for e in leaves]}")
    leaf = leaves[0]
    if leaf["skip"] or leaf["todo"]:
        raise Inconclusive("skipped target")
    if leaf["type"] == "test:pass":
        return False
    # Only an assertion with the intended invariant as its message can kill a mutant.
    # Timeouts, hook failures and unrelated assertions within the right test are inconclusive.
    message = leaf.get("message", "")
    expected = ASSERTIONS.get(safeguard, safeguard)
    # A matching message alone cannot establish that the operation succeeded.
    if "status" in leaf and (type(leaf["status"]) is not int or not 100 <= leaf["status"] < 600):
        raise Inconclusive(f"invalid HTTP status in {safeguard}")
    if leaf.get("status", 0) >= 500:
        raise Inconclusive(f"unexpected HTTP {leaf['status']} in {safeguard}")
    if safeguard in EXPLICIT_FAILURES and leaf.get("operator") != "fail":
        raise Inconclusive(f"no explicit regression marker for {safeguard}: {message}")
    if (leaf.get("failure") != "testCodeFailure" or leaf.get("code") != "ERR_ASSERTION"
            or message.split("\n", 1)[0].split(": ", 1)[0] != expected):
        raise Inconclusive(f"unexpected failure: {leaf.get('failure')} {leaf.get('code')} {message}\n{leaf.get('stack')}")
    return True


def run_node(entry: str, pattern: str, exe: Path) -> subprocess.CompletedProcess:
    return subprocess.run(
        ["node", "--test", "--test-force-exit", "--test-timeout=90000",
         "--test-reporter=./safeguard-reporter.mjs", f"--test-name-pattern={pattern}", entry],
        cwd=ROOT / "tests/desktop", env={**os.environ, "AORG_SERVER": str(exe)}, capture_output=True, text=True)


def build(project: Path, *, restore: bool) -> None:
    cmd = ["dotnet", "build", str(project), "-v", "q", "--nologo"]
    if not restore:
        cmd.append("--no-restore")
    run = subprocess.run(cmd, capture_output=True, text=True)
    if run.returncode:
        raise Inconclusive(f"build failed ({run.returncode})\n{run.stdout[-2000:]}{run.stderr[-500:]}")


def check(safeguard: tuple, tree: Path, identity: tuple) -> bool:
    name, file, original, broken, _, *more = safeguard
    path = tree / file
    source = path.read_text(encoding="utf-8")
    changed = source
    for old, new in [(original, broken), *more]:
        if changed.count(old) != 1 or old == new:
            raise Inconclusive(f"stale mutation in {file}")
        changed = changed.replace(old, new)
    project = tree / "src/maf/AutoOrg.Server"
    exe = project / "bin/Debug/net10.0" / ("aorg-server.exe" if os.name == "nt" else "aorg-server")
    try:
        path.write_text(changed, encoding="utf-8")
        build(project, restore=not (project / "obj/project.assets.json").is_file())
        run = run_node(identity[0], "^" + re.escape(identity[-1]) + "$", exe)
        try:
            return detected(run, identity, name)
        except Inconclusive as exc:
            raise Inconclusive(f"{exc} (exit {run.returncode})\n{run.stderr[-1000:]}") from exc
    finally:
        path.write_text(source, encoding="utf-8")


def test_files(selected: list[tuple]) -> dict[str, str]:
    desktop = ROOT / "tests/desktop"
    texts = {p.name: p.read_text(encoding="utf-8") for p in desktop.glob("*.test.mjs")}
    texts["phase1.test.mjs"] += (desktop / "phase1.cases.mjs").read_text(encoding="utf-8")
    cases = {}
    for _, _, _, _, test, *_ in selected:
        matches = [entry for entry, text in texts.items()
                   if any("test(" in line and test in line for line in text.splitlines())]
        if len(matches) != 1:
            raise Inconclusive(f"expected one test file for {test!r}: {matches}")
        cases[test] = matches[0]
    return cases


def run_controls(cases: dict[str, str], exe: Path) -> dict[str, tuple]:
    """Validate each selected case on this job's unmodified build before mutating it."""
    identities = {}
    for entry in sorted(set(cases.values())):
        targets = [test for test, file in cases.items() if file == entry]
        pattern = "|".join(re.escape(test) + r"\b" for test in targets)
        run = run_node(entry, pattern, exe)
        try:
            leaves = parse_results(run.stdout, run.returncode)
            if run.returncode:
                failed = next(leaf for leaf in leaves if leaf["type"] == "test:fail")
                raise Inconclusive(f"{failed['name']} failed: {failed.get('message')}")
            for test in targets:
                identities[test] = find_control(leaves, entry, test)
        except Inconclusive as exc:
            raise Inconclusive(f"{entry} (exit {run.returncode}): {exc}\n{run.stderr[-500:]}") from exc
        print(f"{entry} passed {len(targets)} selected controls", flush=True)
    return identities


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--only", help="run safeguards whose name contains this text")
    args = parser.parse_args()
    selected = [s for s in SAFEGUARDS if not args.only or args.only in s[0]]
    if not selected:
        parser.error("no safeguards selected")
    caught = survived = inconclusive = 0
    with tempfile.TemporaryDirectory(prefix="aorg-safeguards-") as scratch:
        tree = Path(scratch).resolve() / "repo"  # macOS temp paths are symlinks, which breaks NuGet restore
        tracked = subprocess.run(["git", "ls-files", "-co", "--exclude-standard", "src/core", "src/maf", "src/mission-control",
                                  "src/verification-dashboard", "src/Directory.Build.props", "skills", "docs/language", "templates",
                                  "infra", "specs"], cwd=ROOT, check=True, capture_output=True, text=True).stdout.splitlines()
        for name in tracked:
            if (ROOT / name).is_file():
                (tree / name).parent.mkdir(parents=True, exist_ok=True)
                shutil.copy2(ROOT / name, tree / name)
        project = tree / "src/maf/AutoOrg.Server"
        exe = project / "bin/Debug/net10.0" / ("aorg-server.exe" if os.name == "nt" else "aorg-server")
        try:
            cases = test_files(selected)
            build(project, restore=True)
            identities = run_controls(cases, exe)
            print(f"controls={len(identities)} selected_mutations={len(selected)}", flush=True)
        except (Inconclusive, OSError) as exc:
            print(f"INCONCLUSIVE control: {exc}")
            inconclusive = len(selected)
        else:
            for safeguard in selected:
                name, _, _, _, test, *_ = safeguard
                try:
                    killed = check(safeguard, tree, identities[test])
                    caught += killed
                    survived += not killed
                    print(f"{'detected' if killed else 'SURVIVED'} {name} ({test})", flush=True)
                except (Inconclusive, OSError) as exc:
                    inconclusive += 1
                    print(f"INCONCLUSIVE {name} ({test}): {exc}", flush=True)
    print(f"evaluated={len(selected)} detected={caught} surviving={survived} inconclusive={inconclusive}")
    return 0 if caught == len(selected) else 1


if __name__ == "__main__":
    sys.exit(main())
