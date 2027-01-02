using System.Globalization;

namespace AutoOrg.Cli;

internal static class CliOptions
{
    private const string InductionFlags = "--no-strengthen --learn-clauses --alethe --sat-witness";
    private const string InductionValues = "--depth --timeout-ms --propose-cmd --validate-samples --validate-seed --emit-smt --check-smt";
    private const string MutationFlags = "--json --allow-survivors";
    private const string MutationValues = "--verify --operators --max-mutants --max-states";

    // Commands with their own strict argument parser (e.g. report and deploy) are not listed here.
    private static (string Flags, string Values, string? OptionalValue)? ForCommand(string command, string[] args) =>
        command switch
        {
            "fmt" => ("--check", "", null),
            "verify" when args.Contains("--mutate") =>
                ($"--mutate --fail-on-vacuity {MutationFlags}", $"--backend {MutationValues}", null),
            "verify" => ($"--fail-on-vacuity --show-domains --refine-domains --verbose --json {InductionFlags}",
                $"--backend --emit-tla --emit-test --trace-json --refine-depth {InductionValues}", null),
            "prove" => ($"--json --apply --write {InductionFlags}", InductionValues, null),
            "discover" => ("--json", "--max-states", null),
            "bindings" => ("", "--bindings --fixture --input --output", null),
            "mutate" => (MutationFlags, MutationValues, null),
            "build" => ("--strict --alethe-evidence --refine-domains", "-o --backend --sign-key --tlog --refine-depth", null),
            "keygen" => ("--force", "-o", null),
            "verify-bundle" => ("--reverify --check-evidence --require-checked --require-tlog --require-runtime-conformance",
                "--policy --trusted-key --min-verifier-version --advisories --advisory-key --advisories-sha256 --tlog-key", null),
            "tlog" when args.FirstOrDefault() == "init" => ("", "--origin", null),
            "tlog" when args.FirstOrDefault() == "append" => ("", "--log", null),
            "advisories" => ("", "-o --sign-key", null),
            "fetch" => ("--update", "", null),
            "skill" when string.Equals(args.FirstOrDefault(), "install", StringComparison.OrdinalIgnoreCase) =>
                ("--global", "--dir --target --only", null),
            "skill" => ("", "--dir --name", null),
            "contracts" => ("", "-o --lang", null),
            "diff" => ("--impact --json", "--bindings --max-states --fail-on --json-out --markdown --old-label --new-label", "--trace"),
            "conformance" => ("", "-o", null),
            "replay" or "lsp" or "tlog" => ("", "", null),
            "curate" => ("--list", "--bindings --store --approve --reject", null),
            "learn" => ("--apply", "--trace --labels --learn --bindings --out --approved-by", null),
            "shadow-report" => ("--json", "", null),
            "simulate" => ("--json", "--world --runs --seed --bindings", null),
            "certify" when args.Contains("--benchmark") => ("--benchmark --json", "--builtin --adapter --seed --size --repeat --warmup --concurrency --seconds --timeout-ms --baseline --report-dir", null),
            "certify" when args.Contains("--profile") => ("--json --faults --verbose", "--profile --builtin --adapter --suite --report-dir --store", null),
            "certify" when args.Contains("--capabilities") => ("--capabilities --json", "--builtin --adapter --timeout-ms", null),
            "certify" when args.Contains("--interop") => ("--interop", "--builtin --adapter --store --report-dir", null),
            "certify" when args.Contains("--model") || args.Contains("--replay") => ("--json --verbose", "--builtin --adapter --model --depth --replay --timeout-ms --report-dir", null),
            "certify" when args.Contains("--compare") => ("--compare --json --verbose", "--builtin --adapter --seed --count --seconds --case --timeout-ms --report-dir", null),
            "certify" => ("--json --verbose", "--builtin --adapter --suite --timeout-ms --report-dir", null),
            "init" => ("", "--target", null),
            "run" => ("--mock-tools --auto-approve", "--bindings --tools-assembly --opt", null),
            "viz" => ("--mock-tools --prove", "--port --bindings --tools-assembly --opt", null),
            "ui" => ("", "--connect --config --port", null),
            _ => null
        };

    public static void Validate(string command, string[] args)
    {
        if (ForCommand(command, args) is not { } options)
            return;
        var flags = options.Flags.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var values = options.Values.Split(' ', StringSplitOptions.RemoveEmptyEntries);

        for (int i = 0; i < args.Length; i++)
        {
            var arg = args[i];
            if (command == "certify" && !arg.StartsWith('-'))
                throw new ArgumentException($"Unexpected argument '{arg}'. Run `aorg certify --help` for usage.");
            if (!arg.StartsWith('-') || flags.Contains(arg)) continue;

            bool optional = arg == options.OptionalValue;
            if (optional || values.Contains(arg))
            {
                if (i + 1 < args.Length && IsValue(args[i + 1])) i++;
                else if (!optional) throw new ArgumentException($"{arg} requires a value.");
                continue;
            }

            var name = arg.Split('=', 2)[0];
            if (arg != name && (flags.Contains(name) || values.Contains(name) || name == options.OptionalValue))
            {
                var usage = flags.Contains(name) ? name : $"{name} <value>";
                throw new ArgumentException($"'{name}=...' is not supported. Use '{usage}' instead.");
            }
            var suggestion = CliTheme.SuggestCommand(name, flags.Concat(values)
                .Concat(options.OptionalValue is { } opt ? [opt] : []));
            var hint = suggestion is null ? "" : $" Did you mean '{suggestion}'?";
            throw new ArgumentException($"Unknown option '{name}' for 'aorg {command}'.{hint} Run `aorg {command} --help` for usage.");
        }
    }

    private static bool IsValue(string arg) => !string.IsNullOrWhiteSpace(arg)
        && (!arg.StartsWith('-') || double.TryParse(arg, NumberStyles.Float, CultureInfo.InvariantCulture, out _));
}
