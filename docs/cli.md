---
title: CLI & Authoring Skills
description: Complete aorg CLI reference and AI agent authoring/implementation skills.
---

# `aorg` CLI reference and authoring skills

## `aorg` CLI commands (`AutoOrg.Cli`)

### Install

::: code-group
```bash [macOS or Linux (Homebrew)]
brew install autonomous-organization/tap/aorg
```

```powershell [Windows (Chocolatey)]
choco install aorg --pre
```
:::

Using winget, Scoop, `.NET` global tools, GitHub Releases archives, or building from source? See [Other install methods](/installing-other). To skip installing from a local clone, run `dotnet run --project src/core/AutoOrg.Cli -- <command>`.

### Commands

Use separate arguments for options and their values, such as `--backend induction`. Unknown options and `--option=value` syntax are errors. `aorg diff --fail-on confirmed|review` requires `--impact`.

Use `aorg ui [--connect <origin>]... [--config fleet.json] [--port 5180]` for a read-only [Mission Control fleet](/server#mission-control). It listens on loopback and defaults to `http://127.0.0.1:8080` as its source. This is separate from `aorg viz`, which runs a spec.

| Command | Purpose |
| :--- | :--- |
| `aorg fmt <file> [--check]` | Format a UTF-8 organization or library in place. Invalid syntax, binary controls and malformed UTF-8 leave the file untouched. Formatting checks syntax without reading imported files. `--check` leaves the file unchanged and exits `1` if it needs formatting. Formatting is not a substitute for `aorg verify`. |
| `aorg verify <spec.aorg> [--emit-tla <dir>] [--emit-test <dir>] [--backend bfs\|tlc\|apalache\|z3\|induction] [--fail-on-vacuity] [--show-domains] [--refine-domains [--refine-depth N]] [--trace-json <file>] [--mutate] [--json]` | Parses `.aorg`, runs static policy/taint checks, proves `decision` tables and continuous `tunable` bounds, checks multi-domain assume-guarantee contracts, runs bounded model checking with the built-in BFS checker, then the extra engine named by `--backend` (`tlc` adds an exhaustive TLC run, `apalache` emits a Snowcat-typed TLA+ module with per-message-type bag mailboxes and runs bounded `apalache-mc check`, `z3` an external SMT check of decision tables, `induction` the unbounded proofs of `aorg prove`), and optionally emits `.tla` and `.cfg` files. Prints a `[COVER]` line, a `[REDUCE]` line per state-space reduction applied, and warnings for scope bounds that were hit (`Bound:`), handlers/branches/decision rows never exercised, and vacuous properties. `--fail-on-vacuity` fails on unexercised invariant antecedents or domains and `eventually` goals already true at initialization; `--show-domains` prints the auto-derived value domains; `--refine-domains` adds SMT-harvested boundary values to them, re-runs BFS and reports `[DOMAIN]` findings the derived domains missed (see [Refining domains with the prover](/verification/model-checking#refining-domains-with-the-prover)). `--emit-test` writes each counterexample as `<Org>_<Verify>.replay.json` plus an xUnit test, `<Org>_<Verify>_CounterexampleTests.cs`, that replays it against the runtime and fails until the bug is fixed (see [Replaying counterexamples on the runtime](/verification/model-checking#replaying-counterexamples-on-the-runtime)). Counterexamples (BFS and TLC) are printed as `.aorg`-level steps with source lines, the guards that let each step through, and per-step state diffs, with the loop of a BFS liveness lasso marked; `--trace-json` also writes the structured trace. `--mutate` runs `aorg mutate` instead. Ends with an [assurance matrix](/verification/unbounded-proofs#assurance-matrix) giving each declared property's strongest evidence and, when it is not the strongest level, the main reason and a fix. `--json` prints `{ OrgName, Passed, AssuranceMatrix }` on stdout. A parse failure sets `Passed` to `false`, includes an `Error` message and exits with code `1`. See [Reading a counterexample](/verification/model-checking#reading-a-counterexample). |
| `aorg report [path\|glob]... [--out <dir>] [--json [file]] [--sarif <file>] [--markdown <file>] [--history <file>] [--backend bfs\|tlc\|apalache\|z3\|induction] [--mutate] [--fail-on-vacuity] [--strict] [--allow-failures] [--exclude <glob>]... [--expected-fail <glob>]...` | Discovers all matching `.aorg` specs across a repository, runs verification/certification (and optional `--mutate`), and emits a normalized JSON report (`https://auto-org.dev/verification-report/v1`), SARIF 2.1.0 diagnostics for GitHub Code Scanning, a GitHub-flavored Markdown summary, rolling `history.json` trend data, and a self-contained static HTML Verification Dashboard (`index.html` + `report.json` + interactive topology SVG and step-by-step counterexample debugger). Use `danielgerlag/auto-org/actions/verify-dashboard@main` in GitHub Actions to run this automatically on PRs and publish to GitHub Pages. |
| `aorg discover <spec.aorg> [--max-states N] [--json]` | Suggests pasteable actor invariants and reviews irreversible operations. Reports [evidence levels and limits](/verification/model-checking#invariant-discovery) separately. Read-only; exit 0 means a report was produced, not that verification passed. |
| `aorg prove <spec.aorg> [--depth N] [--no-strengthen] [--learn-clauses] [--propose-cmd "<cmd>"] [--timeout-ms N] [--json] [--apply [--write]]` | Proves per-actor invariants **without bounds** (all keys, all payload values, all interleavings), [ranked responses under fair delivery](/verification/unbounded-proofs#ranked-responses) and domain assume/guarantee predicate contracts with [bundled Z3 or a configured SMT solver](/verification/unbounded-proofs#solver). Prints counterexamples to induction, solver-checked strengthening lemmas, and real-bug traces; says what stayed bounded-only, and ends with an [assurance matrix](/verification/unbounded-proofs#assurance-matrix) (also `AssuranceMatrix` in `--json`). `--apply` shows a diff that [declares the suggested lemmas](/verification/unbounded-proofs#declaring-suggested-lemmas) as explicit invariants and re-proves the patched spec without lemma search; `--write` also updates the file. `--learn-clauses` adds [Boolean clause learning](/verification/unbounded-proofs#boolean-clause-learning). Also available as `aorg verify --backend induction` (bounded checks first). Fails with `UNAVAILABLE` when no solver is available. |
| `aorg mutate <spec.aorg> [--verify <Name>] [--operators <op,...>] [--max-mutants N] [--max-states N] [--json] [--allow-survivors]` | Mutates guards, decision tables, approvals, irreversible calls, message destinations and action order against unchanged `verify` blocks. Reports source-linked survivors with coverage hints. Exits 1 on incomplete runs (including truncation or no mutants) or on survivors unless `--allow-survivors`. See [Spec mutation testing](/verification/model-checking#spec-mutation-testing-do-your-invariants-have-teeth). |
| `aorg build <spec.aorg> [-o <bundle.orgir.json>] [--backend bfs\|tlc\|apalache\|z3\|induction] [--sign-key <key.pem>] [--strict] [--refine-domains]` | Verifies the spec and seals a portable, proof-carrying `OrgBundle` (`*.orgir.json`) with `contract_sha256`, `law_sha256`, structured JSON IR for `.NET` and `Python` runtimes, and a [proof certificate](/verification/certificates-and-trust#proof-carrying-bundles-certificates-and-trust). The certificate records bounds (with derived domains, reductions, and scope limits hit), engines, coverage (vacuous properties, never-exercised handlers), per-property results, and the verifier build. Its tier is `strict_formal` only for an exhaustive, non-vacuous proof with zero skipped decisions in which every requested engine completed; otherwise it is `dev_bfs`. `--backend induction` also runs `aorg prove` and records unbounded per-obligation results: a violated obligation fails the build, and a proved one inside the fuzz-validated fragment can discharge bounded vacuity of the same property. `--sign-key` (or `AORG_PROOF_SIGNING_KEY`) DSSE-signs the certificate with an ECDSA P-256 key. `--strict` fails the build unless the tier is `strict_formal`. `--refine-domains` checks each block with SMT-refined domains and records the added values in the certificate (`refinedBounds`). |
| `aorg keygen [-o <prefix>] [--force]` | Generates an ECDSA P-256 proof signing key pair: `<prefix>.key.pem` (private, for `aorg build --sign-key`) and `<prefix>.pub.pem` (public, for `--trusted-key` / `AORG_PROOF_TRUSTED_KEYS`). Default prefix `aorg-proof`. |
| `aorg verify-bundle <bundle.orgir.json> [--policy dev\|strict\|unsafe] [--trusted-key <pub.pem\|dir>]... [--min-verifier-version <semver>] [--reverify]` | Checks a bundle exactly as a runtime would (default policy `strict`): hashes, signature, certificate binding, optional minimum verifier version (`--min-verifier-version` or `AORG_PROOF_MIN_VERIFIER_VERSION`), and strict-formal rules. It prints the digests and certificate summary. `--reverify` re-runs the BFS model checker instead of requiring a signature. Without `--trusted-key` it reads `AORG_PROOF_TRUSTED_KEYS`. |
| `aorg simulate <spec.aorg> [--world <Name>] [--runs N] [--seed N] [--bindings <file.toml>] [--json]` | Runs deterministic seeded Monte Carlo traffic simulations offline to report p50/p95/p99 latency, human queue load, mean USD cost, and SLA/budget breach rates. |
| `aorg fetch <spec.aorg> [--update]` | Resolves remote `github:` and `https:` `import`s and `skill`s, pins immutable commit SHAs and SHA-256 digests in `aorg.lock`, and populates `.aorg/cache/` so `verify`, `build`, and runtime stay offline. |
| `aorg skill install [--target agents\|copilot\|claude\|codex\|all] [--global] [--dir <path>] [--only author\|implement]` | Installs the bundled `auto-org-author` and `auto-org-implement` coding-agent `SKILL.md` files matching this CLI version into project-local (`.agents/skills`, `.github/skills`, `.claude/skills`) or `--global` user skill directories. |
| `aorg skill add <github:...\|https://...> [--dir <dir>] [--name <SkillName>]` | Fetches and pins a remote skill into `aorg.lock` and prints its `.aorg` declaration snippet. |
| `aorg mcp import (--url <url> \| --cmd <cmd> \| --stdio "<cmd>" \| --bindings <toml> --tool <Name> \| --mcp-json <json> [--server <name>] \| -- <cmd> <args...>) [--name <Name>] [--snippet] [--single] [--effect <class>] [-o <file.aorg>] [--emit-bindings <file.toml>] [--json]` | Introspects any stdio or Streamable HTTP MCP server via JSON-RPC `tools/list` (with pagination) and generates an importable `.aorg` `lib` (or bare `--snippet` `tool` blocks) plus matching `[tools.<Name>]` TOML bindings (including `map.*` entries for sanitized op names). Splits tools by MCP `annotations` (`readOnlyHint` → `<Name>Read`, `destructiveHint` → `<Name>Irreversible`, otherwise `<Name>Mutate`) when annotations differ, unless `--single` or `--effect` is passed. See [Tool Libraries & MCP Import](/tool-libraries). |
| `aorg contracts <spec.aorg> --lang csharp\|python [-o <file>]` | Generates zero-logic typed message DTOs, enums, name constants, and tool interfaces (`I*Tool` in C# or `Protocol` in Python). |
| `aorg diff <old.aorg> <new.aorg> [--impact [--trace [<flight.jsonl> [--bindings <file.toml>]]] [--json] [--json-out <file>] [--markdown <file>] [--max-states N] [--fail-on confirmed\|review] [--old-label <name>] [--new-label <name>]]` | Compares `contract_sha256`, `law_sha256`, and actor state schemas to classify an upgrade as `NO_SEMANTIC_CHANGE`, `HOT_SWAP_SAFE`, `MIGRATION_SAFE`, or `REDEPLOY_REQUIRED`. `--impact` adds a [behavioral policy diff](#behavioral-policy-diffs): re-check the old guarantees, flag changed authority or coverage, and optionally replay historical requests. |
| `aorg conformance <spec.aorg> -o <vectors.json>` | Exports golden deterministic step-kernel execution vectors for cross-language runtime parity tests. |
| `aorg replay <bundle.orgir.json> <trace.json\|trace.jsonl>` | Deterministically replays recorded execution traces (including pre-commit judge/tool results) to verify invariants and deduplication offline. |
| `aorg replay <scenario.replay.json>` | Replays a model-checker counterexample written by `aorg verify --emit-test` against the real `OrgFabricEngine` with scripted agents, tools, judges, and approvals, and prints whether the violation reproduces plus a step-by-step log. Exits `1` when it reproduces, `2` when the replay is inconclusive, `0` otherwise. |
| `aorg curate <spec.aorg> [--bindings <file.toml>] [--store <Mem>] [--list \| --approve <idx\|all> \| --reject <idx\|all>]` | Inspects quarantine-staged memory proposals with closest-canonical diff previews and promotes or discards entries. |
| `aorg learn <spec.aorg> --trace <flight.jsonl> --labels <eval.jsonl> [--learn <Name>] [--bindings <file.toml>] [--out <candidate.toml>] [--apply] [--approved-by <Role>]` | Runs bounded counterfactual replay optimization strictly inside proven tunable `[min..max]` intervals against a frozen evaluator, enforcing `require_approval` before promotion. |
| `aorg redesign propose <spec.aorg> --space <space.json> --trace <flight.jsonl> [--labels <eval.jsonl>] [--bindings <toml>] [-o <proposal.json>]`<br>`aorg redesign show\|approve\|promote ...` | Proposes structural changes (routes, delegates, reviewers, escalations) permitted by a human-authored space, gated on conclusive replay improvement against a frozen objective, unchanged protected law, bounded verification and mutation testing; promotion requires a signed approval from a trusted key for the space's approval role. See [Structural Redesign](/structural-redesign). |
| `aorg shadow-report <shadow-diff.jsonl> [--json]` | Summarizes primary vs shadow turn divergence counts, rate, decision deltas, and outbox intent diffs from `.NET` or `Python` shadow logs. |
| `aorg certify (--builtin dotnet \| --adapter "<cmd>") [--suite <1-15\|id>] [--verbose] [--json]` | Runs [TCK 4.0](runtime-target-spec.md#10-automated-verification-harness-aorg-certify). Only a full pass is `CERTIFIED`. `--suite actor-features` (11), for example, is partial. In JSON use `certified` for a release gate, not `passed` (selected checks only). Exit 0: selection passed; 1: failed, interrupted or incompatible adapter; 2: usage error; 130: cancelled. `aorg certify --help` lists suite names. |
| `aorg certify --benchmark <target> [<target>] [--json] [--report-dir <root>]` | Measures [scripted workflow performance](runtime-target-spec.md#scripted-runtime-benchmarks) independently of certification. |
| `aorg certify --builtin orleans [--suite <1-10\|id>] [--json]` | Runs the [Orleans grain profile](runtime-target-spec.md#orleans-grain-certification) using `aorg-server` on `PATH`. A full profile pass is `ORLEANS PROFILE PASS`, not portable certification. |
| `aorg run <spec.aorg> [--bindings <file.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--auto-approve]` | Executes scenarios in the terminal using either a compiled `.NET` tool plugin (`--tools-assembly`) or recording stubs for `tool` and `extern` calls (`--mock-tools`). Note: `--mock-tools` stubs tools/externs only; specs containing LLM `judge` or `agent` blocks still call the provider in `--bindings`. |
| `aorg viz <spec.aorg> [--port 5179] [--bindings <file.toml>] [--tools-assembly <path.dll>] [--opt k=v] [--mock-tools] [--prove]` | Launches the interactive real-time SVG network visualizer, wired either to real tools via `--tools-assembly` or to dry-run tool stubs via `--mock-tools`. When verification fails, it opens in unverified dev mode with a **Counterexample** tab that animates the trace on the graph step by step, showing each step's guards and state diff and marking a liveness lasso's repeating steps. `--prove` also runs `aorg prove` and, when BFS passes, [animates its first reachable violation or counterexample to induction](/verification/unbounded-proofs#animating-induction-counterexamples) in the same player. *(Python equivalent: `python -m autoorg.visualizer <bundle.orgir.json> --bindings <file.toml>`.)* |
| `aorg lsp` | Starts the stdio JSON-RPC 2.0 Language Server used by `editors/vscode-aorg` for live static/SMT diagnostics, model-checking counterexample diagnostics on open/save, go-to-definition, hover cards, document outline, and completions. |
| `aorg upgrade [--check] [--version <tag>] [--prerelease \| --stable]` | Checks GitHub Releases and upgrades `aorg` in place (verifies `SHA256SUMS.txt` + pre-swap `--version` smoke test for standalone binaries, or delegates to `dotnet tool update -g AutoOrg.Cli` for global tools). |
| `aorg init <dir> --target maf\|langgraph` | Scaffolds a starter autonomous organization repo (`specs/org.aorg`, `bindings/aorg.dev.toml`, and `contracts.py` for LangGraph). |
| `aorg deploy aws [spec.aorg\|bundle.orgir.json] [--region R] [--profile P] [--allowed-cidr <cidr>] [--image URI] [--model-provider none\|bedrock\|foundry] [--tag key=value] [--dry-run] [--parameter Key=Value]` | Creates or updates the ECS Fargate stack from the embedded `infra/aws/ecs/aorg-ecs.yaml`. A `.aorg` path is built and uploaded to S3. `--dry-run` prints parameters and the change set without executing it. Secret values are printed as `***`. On create, `--allowed-cidr` is this machine's public IPv4 `/32` when four checks of the caller address agree; otherwise the command stops and you pass `--allowed-cidr`. That default is unreliable behind a proxy, VPN, or rotating NAT. `--tag` is repeatable and defaults to `project=auto-org`. The wait prints CloudFormation events. `POST /v1/ingress` is not covered by `admin_api_key`. |
| `aorg undeploy aws` / `aorg deploy aws --destroy` | Deletes that stack and force-deletes `<stack>/db`, `<stack>/admin-api-key`, `<stack>/cluster-secret`, `<stack>/azure-client-secret`, `<stack>/orleans-conn`, and `<stack>/redis-auth`. |
| `aorg deploy azure [spec.aorg\|bundle.orgir.json] [-g auto-org-rg] [-l westus] [--subscription ID] [--mode api\|appliance] [--proof-policy dev\|strict_formal] [--mock-tools] [--model-provider none\|foundry\|openrouter] [--foundry-resource-id ID] [--allowed-cidr <cidr>] [--dry-run]` | Creates or updates the Azure Container Apps + PostgreSQL 16 stack from the embedded `infra/azure/aca/azuredeploy.json` using `DefaultAzureCredential` (no `az` CLI required). Defaults to multi-org `api` mode when no spec/bundle is passed; a `.aorg` file is verified, sealed, and uploaded to private Azure Storage with a read-only SAS URL for `appliance` mode. `--dry-run` runs ARM What-If without mutating resources; secrets print as `***`. |
| `aorg undeploy azure` / `aorg deploy azure --destroy` | Deletes the Azure resource group created by `aorg deploy azure`. |
| `aorg deploy gcp [spec.aorg\|bundle.orgir.json] [--project P] [--region R] [--stack auto-org] [--platform cloudrun\|compute] [--orleans-provider none\|postgres\|redis] [--instance-count N] [--domain D] [--allowed-cidr <cidr>] [--label key=value] [--var key=value] [--dry-run]` | Creates or updates the Google Cloud stack by running the Terraform module embedded from `infra/gcp/terraform`, with state in the Cloud Storage bucket `<project>-aorg-tfstate`. Later runs start from the saved variables. A `.aorg` path is verified and deployed as a sealed bundle. `--dry-run` runs `terraform plan`. Secret values are printed as `***`. On create, `--allowed-cidr` is this machine's public IPv4 `/32` when four checks of the caller address agree; otherwise the command stops. `--label` defaults to `project=auto-org`. Needs Terraform and application default credentials. |
| `aorg undeploy gcp` / `aorg deploy gcp --destroy` | Runs `terraform destroy` for that stack and deletes its saved variables. |
| `aorg deploy kubernetes [spec.aorg\|bundle.orgir.json] [--release auto-org] [-n auto-org] [--context C] [--replicas N] [--state-store file\|postgres\|memory] [--orleans-provider none\|postgres\|redis] [--postgres bundled\|external] [--redis bundled\|external] [--ingress-host H] [--values F] [--set k=v] [--dry-run]` | Installs or upgrades the Helm chart embedded from `infra/kubernetes/helm/auto-org` with `helm upgrade --install --wait` on the current kubeconfig context, then checks `/healthz`, that admin reads need the admin API key, and for Orleans that `/ring` lists every replica. Later runs keep the previous values. `--dry-run` renders with Secrets hidden. Needs Helm 3.15 or later and kubectl. |
| `aorg undeploy kubernetes` / `aorg deploy kubernetes --destroy` | Uninstalls the release, deletes its persistent volume claims unless `--keep-volumes`, and deletes the namespace when `aorg deploy kubernetes` created it. |

`aorg deploy aws` uses the AWS SDK for .NET credential chain (`--profile`, `--region`, or the environment). `aorg deploy azure` uses `Azure.Identity.DefaultAzureCredential` (`az login`, Managed Identity, or service principal env vars). `aorg deploy gcp` uses Google application default credentials (`gcloud auth application-default login` or `GOOGLE_APPLICATION_CREDENTIALS`) and a local `terraform`. All three mask secret parameters as `***` and require an explicit client IPv4 CIDR (`--allowed-cidr`) because `admin_api_key` does not authenticate `POST /v1/ingress`. `aorg deploy kubernetes` uses your kubeconfig and keeps the service `ClusterIP` unless you add an Ingress or a LoadBalancer, which needs `--allowed-cidr`. Hosting details are in [Deploying to AWS](./deploy-aws.md), [Deploying to Azure](./deploy-azure.md), [Deploying to Google Cloud](./deploy-gcp.md), and [Deploying to Kubernetes](./deploy-kubernetes.md).

### Test a messaging binding offline

Use `aorg bindings test` to preview one named input or output without installing a provider, connecting to a broker, running actors, or publishing messages. Pass the `.aorg` source or a `.orgir.json` bundle accepted under the development proof policy. Remote imports must already be cached. The command reads the bindings file as written, without loading `.env` or expanding environment variables.

```bash
aorg bindings test meter.aorg --input readings --bindings bus.toml --fixture incoming.json
aorg bindings test meter.orgir.json --output events --bindings bus.toml --fixture outgoing.json
```

For example, given a `Meter` actor that accepts `Reading(id: Id, value: Int)` from `Client`, this `bus.toml` converts a nested sample to an integer on input and moves the device ID into a header on output. The placeholder provider is sufficient for offline testing.

```toml
[messaging.bus]
provider = "offline-example"

[inputs.readings]
connection = "bus"
message = "Reading"
target = "Meter"
sender = "Client"
correlation_id = "metadata.trace"
filter = { path = "headers.type", equals = "sample" }

[inputs.readings.map]
id = "headers.device"
value = { path = "body.data.n", convert = "int" }

[outputs.events]
connection = "bus"
message = "Reading"

[outputs.events.body]
sample = "payload.value"

[outputs.events.headers]
device = "payload.id"
```

For `--input`, supply a broker message. `id` and `body` are required. Use a JSON value for `body`, not base64. Optional `headers` and `metadata` map names to strings; `key` is an optional string.

```json
{
  "id": "event-1",
  "body": {"data": {"n": "42"}},
  "headers": {"device": "A", "type": "sample"},
  "metadata": {"trace": "t1"},
  "key": "A"
}
```

For `--output`, supply an organization envelope addressed to `External`. `msgType` must match the output binding and `payload` must match the message declaration. `rootEnvelopeId` is optional.

```json
{
  "envelopeId": "event-1",
  "correlationId": "t1",
  "sender": "Meter",
  "target": "External",
  "msgType": "Reading",
  "payload": {"id": "A", "value": 42}
}
```

The command prints JSON with `filtered: false` and either `envelope` (input) or `message` (output). A filter mismatch returns `filtered: true` and a null result, still with exit code 0. Invalid options, unknown bindings, malformed fixtures and mapping errors write a diagnostic to stderr and exit 1. Use synthetic data: the preview includes mapped values, including configured literals.

### Behavioral policy diffs

Both versions of an org can pass `aorg verify` while the new one allows something the old one forbade: a pull request can relax a threshold and rewrite the matching invariant in the same edit. `aorg diff <old.aorg> <new.aorg> --impact` keeps the old version's guarantees, taken from the old file, and checks them against the new org with the same model checker as `aorg verify`. The legacy classification is printed first and is unchanged.

The check uses the original scenario's limits and the combined numeric representatives for matching input fields on both sides. This avoids blaming the candidate for an older bug that only became visible at a new boundary. `--max-states N` caps each search, including scenarios with a higher `max_states` declaration.

```bash
aorg diff desk-main.aorg desk.aorg --impact
# Status: HOT_SWAP_SAFE (...)
# Behavioral impact: BEHAVIOR_CHANGED (confirmed=2, potential=2, unsupported=0, bounded=2)
#   CONFIRMED SupportGuarantees.RefundRequiresApproval [effect] (desk-main.aorg:161)
#       baseline: PaymentApi.issue_refund from RefundGateActor: (amount_usd > 100) implies approved_by(Manager, ...)
#       candidate now declares: PaymentApi.issue_refund from RefundGateActor: (amount_usd > 500) implies approved_by(Manager, ...)
#       Step 3: [Agent:SupportAgent] nondet emit DraftResolution(..., refund_usd=101) -> RefundGateActor (desk.aorg:67)
#       Step 4: [RefundGateActor[T1]] on DraftResolution from SupportAgent [effect violation RefundRequiresApproval ...] (desk.aorg:107)
#   POTENTIAL   [routing] Decision `RefundTier` row 2 changed: `usd <= 100 => "AutoPay"` -> `usd <= 500 => "AutoPay"`
```

Every result has one of four statuses, and anything that could not be compared is reported rather than passed:

| Status | Meaning |
| --- | --- |
| `confirmed` | The old version held the guarantee and the new one violates it. A counterexample trace links each step to its `.aorg` source line (`--trace` adds the guards and state changes of every step). |
| `potential` | A structural change that widens what can happen, without a confirming trace: a withdrawn or rewritten guarantee that still holds only because nothing exercises the difference, a claim that became vacuous, an agent that gained a tool, memory permission, message route or higher limit, a removed `policy` rule, a new sender accepted by an actor, an irreversible tool no longer declared irreversible, a removed or weakened approval (`assign`, `escalate`, approval declaration, role or prompt), a changed decision row, and narrowed bounds, removed inputs, lost coverage or newly unprotected irreversible operations. |
| `bounded` | The old guarantee still holds on the new org within the old verify block's finite bounds. This is bounded evidence, not an unbounded proof. |
| `unsupported` | The comparison could not be made: the guarantee no longer binds to the new spec (for example a renamed actor or field), the old version did not establish it either, the state budget ran out (raise `--max-states`), or the claim needs induction (`conservation` and `same key` claims; use `aorg prove`). |

Removed or edited `require` and `stash_until` guards in handlers with irreversible calls, lowered memory classifications, and new bounds that replace automatic proof domains also require review. Actor keys, `Id` fields, and tool or extern return values can be pinned even when `auto_domains` is enabled. A changed law hash without an identified impact is reported as `potential`, not as evidence of equivalence. A missed `within N steps` deadline or broken precedence can be confirmed by a counterexample; a monitor that cannot evaluate its property is instead unsupported, and other claims are still checked.

The verdict is `BEHAVIOR_CHANGED` when anything is confirmed, `REVIEW_REQUIRED` when anything is potential or unsupported, and `NO_BEHAVIOR_CHANGE_FOUND` otherwise. The command exits 0 unless `--fail-on confirmed` (fail on confirmed changes) or `--fail-on review` (fail on anything but `NO_BEHAVIOR_CHANGE_FOUND`) is passed. `--json` prints the structured report instead of text; `--json-out` and `--markdown` write it, the Markdown as a pull-request summary in which every name and expression from the specs is escaped. `--old-label` and `--new-label` set the file names shown in output.

To estimate operational impact too, supply a [recorded replay log](/observability#counterfactual-replay-in-mission-control-what-if):

```bash
aorg diff old.aorg new.aorg --impact --trace flight.jsonl --markdown impact.md
```

With a file, `--trace` replays both laws in isolation and adds changed, uncertain, incompatible and incomplete request counts, approval workload and priced versus unpriced calls. No effects are dispatched. The old spec is assumed to match the recording. By default each side uses its own declared tunables and tool prices; `--bindings <file.toml>` supplies shared tunable overrides and tool prices for both. Invalid recordings fail; a trace longer than 50,000 turns is flagged as partial. Replay differences or partial results require review, **not** a confirmed proof violation. Markdown shows aggregate estimates only; JSON also contains the detailed `replay` report, so treat it as sensitive.

In GitHub Actions, set `impact-base-ref` on `danielgerlag/auto-org/actions/verify-dashboard` (with `fetch-depth: 0` on checkout) to run `--impact` on every modified or renamed `.aorg` file under `paths` and append the results to the job summary:

```yaml
- uses: actions/checkout@v4
  with:
    fetch-depth: 0
- uses: danielgerlag/auto-org/actions/verify-dashboard@main
  with:
    paths: specs
    impact-base-ref: ${{ github.event.pull_request.base.sha }}
    impact-fail-on: never   # or confirmed / review
```

The base commit is checked out in a temporary worktree so relative imports resolve. New, deleted and uncomparable specs are flagged for review in the summary. The action writes `impact/summary.md` and one JSON report per compared spec to the dashboard directory, and exposes `impact-summary-file` and `impact-verdict` outputs.

### Assurance policies

`verify` and `build` enforce an org's [assurance declaration](/verification/certificates-and-trust#assurance-policies) without extra flags. `verify-bundle` checks it on the accepted signature or fresh re-verification, even with `--policy dev` or `--policy unsafe`. For an assured org, use `mutate` rather than `verify --mutate` for filtered diagnostics.

### SMT proof artifacts

With `aorg prove <spec.aorg>` or `aorg verify <spec.aorg> --backend induction`, use `--emit-smt <new-dir>` to export standalone SAT/UNSAT queries, or `--check-smt <dir>` to regenerate and replay them against the definition. Both require direct induction without lemma search.

Add `--sat-witness` for independently checked SAT premises over Booleans and uninterpreted string equality, `--alethe` for independently checked flat UNSAT refutations, or both. Use the same flags on export and check. Unsupported evidence fails rather than falling back to replay. See [Checking SMT artifacts](/verification/unbounded-proofs#checking-smt-artifacts) for tool requirements and scope restrictions.

---

## AI agent skills (`skills/`)

`auto-org` ships with two domain-agnostic agent skills for Copilot, Claude Code, Codex, and other Agent Skills clients:

1. **`skills/auto-org-author/SKILL.md`.**
   Teaches coding agents the `.aorg` grammar, the four-part organization split (`judge`, `agent`, `decision`, `actor`), `stash_until`, `propose` quarantine, durable reminders, starter `libs/`, and counterexample-driven repair.
2. **`skills/auto-org-implement/SKILL.md`.**
   Guides coding agents wiring declarative `aorg.<env>.toml` bindings (providers, MCP/HTTP/CLI tools, persistence, sandboxes, compaction, `[mcp_server]`) and Plane 3 leaf adapters (`I*Tool` / `Protocol` using `ctx.IdempotencyKey`, `extern` hooks, and capability-jailed custom agents) without duplicating `.aorg` actor logic.

Install both skills offline from your installed `aorg` binary (matching its exact grammar version) or via `npx skills`:

```bash
aorg skill install --target all          # project-local (.agents, .github, .claude)
aorg skill install --target all --global # user-level (~/.agents, ~/.copilot, ~/.claude, ~/.codex)
# or without installing aorg:
npx skills add danielgerlag/auto-org
```

---

## Deploying this documentation (VitePress and GitHub Actions)

In your GitHub repository settings:
1. Open **Settings > Pages**.
2. Under **Build and deployment > Source**, select **GitHub Actions**.
3. Pushes to `main` touching `docs/**` trigger `.github/workflows/deploy-docs.yml` to build and publish the VitePress site.
