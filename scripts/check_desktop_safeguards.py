#!/usr/bin/env python3
"""Prove the desktop acceptance tests can fail: break one safeguard at a time and require the named test to notice.

Runs against a scratch copy of the source tree, so a crash can't leave a safeguard broken in the checkout.
"""
from __future__ import annotations

import argparse
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

ROOT = Path(__file__).resolve().parents[1]
DESKTOP = "src/maf/AutoOrg.Server/Desktop/"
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
     "AllowedCredentials = [new PublicKeyCredentialDescriptor(Convert.FromBase64String(credential.Id))],\n            UserVerification = UserVerificationRequirement.Required",
     "AllowedCredentials = [new PublicKeyCredentialDescriptor(Convert.FromBase64String(credential.Id))],\n            UserVerification = UserVerificationRequirement.Discouraged", "P1-10b"),
    ("drafts simulate tools", DESKTOP + "DesktopProfile.cs",
     "if (rec.IsDraft) return effective;", "", "P1-11"),
    ("draft state stays apart", DESKTOP + "DesktopProfile.cs",
     '$"{rec.InboxScope}~draft"', "rec.InboxScope", "P1-11"),
    ("the environment is not readable", DESKTOP + "DesktopProfile.cs",
     "if (NonSecretReference().IsMatch(toml))", "if (false)", "P1-11b"),
    ("a reset discards what was waiting", DESKTOP + "DesktopCommands.cs",
     "foreach (var task in await tasks.ListAsync(scope, default)) await tasks.TryRemoveAsync(scope, task.TaskId, default);", "", "P1-12"),
    ("host names are checked", DESKTOP + "OwnerGate.cs",
     'ctx.Request.Host is not { Host: "localhost" or "127.0.0.1" } host || host.Port != _profile.Port', "false", "other sites"),
    ("history is restored", DESKTOP + "FlightJournal.cs",
     "engine.RestoreFlightLog(journal.ReadRecent());", "", "P1-05"),
    ("a redeploy is not a resume", DESKTOP + "OwnerGate.cs",
     'if (record.Status != "active" && !action.Equals("upgrade", StringComparison.OrdinalIgnoreCase)) return true;', "", "redeploying identical"),
    ("source is self-contained", "src/core/AutoOrg.Core/AorgParser.cs",
     "if (_selfContained)", "if (false)", "source can’t pull in"),
    ("running a program needs the owner", DESKTOP + "OwnerGate.cs",
     "if (!_profile.Connections.IsInspected(body) &&", "if (false &&", "P2-11 running a program"),
    ("raising a spending limit needs the owner", DESKTOP + "DesktopConnections.cs",
     'return next > Spend.LimitFor(orgId, org.InboxScope) ? "Raising a spending limit needs your passkey." : null;', "return null;", "P2-10 raising"),
    ("a live organization's secrets need the owner", DESKTOP + "DesktopConnections.cs",
     '"secrets" => Users(live, o => DesktopProfile.SecretNames(o.BindingsToml).Contains(name)),', '"secrets" => [],', "a secret a live"),
    ("spending is counted", DESKTOP + "SpendMeter.cs",
     "account.Settled += Math.Max(0, cost ?? _usd);", "", "P2-10 calls stop"),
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
    ("spending never goes down", DESKTOP + "ModelPrices.cs",
     "(inputTokens, outputTokens) = (Math.Max(0, inputTokens), Math.Max(0, outputTokens));", "", "a service that reports impossible"),
    ("invisible characters are marked", DESKTOP + "owner.js",
     "\\p{Default_Ignorable_Code_Point}\\u2800", "", "invisible characters are shown"),
    ("a connection of either kind counts as used", DESKTOP + "ModelConnection.cs",
     "(OpenRouterProviders.IsOpenRouter(provider) || string.Equals(provider, GitHubCopilotProviders.Name, StringComparison.OrdinalIgnoreCase))",
     "string.Equals(provider, _current?.Driver, StringComparison.OrdinalIgnoreCase)", "a model connection of another kind"),
    ("live work survives a return to draft", DESKTOP + "OwnerGate.cs",
     '.Any(h => h.Action == $"mode:{OrgDeploymentRecord.LiveMode}")) draft = false;', ".Any(h => false)) draft = false;", "work stored while live"),
    ("double slashes are refused", DESKTOP + "OwnerGate.cs",
     """if (path.Contains("//", StringComparison.Ordinal) || path.Contains('\\\\'))""", "if (false)", "an approved request can only go"),
]


def main() -> int:
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--only", help="run safeguards whose name contains this text")
    args = parser.parse_args()
    survivors = []
    tests = sorted(p.name for p in (ROOT / "tests/desktop").glob("*.test.mjs"))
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
        for safeguard, file, original, broken, test, *more in SAFEGUARDS:
            if args.only and args.only not in safeguard:
                continue
            path = tree / file
            source = path.read_text(encoding="utf-8")
            edits = [(original, broken), *more]
            if any(source.count(old) != 1 for old, _ in edits):
                print(f"STALE     {safeguard}: update this script, the code it breaks has changed")
                survivors.append(safeguard)
                continue
            changed = source
            for old, new in edits:
                changed = changed.replace(old, new)
            path.write_text(changed, encoding="utf-8")
            try:
                build = subprocess.run(["dotnet", "build", str(project), "-v", "q", "--nologo"], capture_output=True, text=True)
                if build.returncode:
                    print(f"NO BUILD  {safeguard}\n{build.stdout[:400]}")
                    survivors.append(safeguard)
                    continue
                run = subprocess.run(["node", "--test", "--test-force-exit", "--test-timeout=60000", f"--test-name-pattern={test}\\b", *tests],
                                     cwd=ROOT / "tests/desktop", env={**os.environ, "AORG_SERVER": str(exe)}, capture_output=True, text=True)
                if not re.search(r"^\S+ tests [1-9]", run.stdout, re.M):
                    print(f"NO TEST   {safeguard}: nothing is named {test!r}")
                    survivors.append(safeguard)
                    continue
                caught = run.returncode != 0 and "✖" in run.stdout
                print(f"{'caught' if caught else 'SURVIVED':<9} {safeguard} ({test})", flush=True)
                if not caught:
                    survivors.append(safeguard)
            finally:
                path.write_text(source, encoding="utf-8")
    return 1 if survivors else 0


if __name__ == "__main__":
    sys.exit(main())
