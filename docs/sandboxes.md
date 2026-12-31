---
title: Portable Agent Sandboxes
description: Thread-keyed, cross-OS agent workspaces that migrate across cluster nodes, preserve installed software, enforce zero-secret egress credential injection, and expose live inspection in Mission Control.
---

# Portable Agent Sandboxes

When an `auto-org` agent runs across multiple turns, restarts, or migrates between nodes (Orleans grain migration, Kubernetes rescheduling, or `.NET MAF` ↔ `Python LangGraph` handoffs), `[threads]` persists the **conversation**, while **`[sandboxes]`** persists the **execution environment and `/workspace` filesystem**.

Keeping sandboxes as declarative bindings in `bindings/aorg.<env>.toml` means `.aorg` specs stay storage- and infrastructure-agnostic and formally verifiable.

---

## Architecture: Decouple the Brain from the Hands

Every sandbox is keyed by the exact same canonical `(agent_name, thread_key)` pair used by `[threads]`. Its durable handle (`SandboxLeaseRef`) is stored in `[threads]` (`autoorg_threads` on PostgreSQL, Azure Table, Cosmos, or `json_dir`) alongside optional compressed workspace snapshots in `[files]`.

When Node B picks up a thread previously executed on Node A:
1. Node B loads `SandboxLeaseRef` from `[threads]`.
2. For cluster/remote backends (`k8s_agent_sandbox`, `aca_sandbox`, `daytona`, `e2b`), Node B reattaches directly to the existing sandbox claim or wakes its snapshot.
3. For node-local backends (`docker`, `local_dir`) with `workspace_archive = "filestore"`, Node B pulls the latest `/workspace` archive from `[files]` (Google Cloud Storage, Amazon S3, Azure Blob, or shared disk), hydrates `/workspace`, increments `migrationCount`, and resumes with zero lost files or installed packages.

---

## Backend Comparison (macOS, Linux, Windows)

| Backend | Isolation | Cross-OS Parity | Multi-Node Portability | Best For |
| :--- | :--- | :--- | :--- | :--- |
| `local_dir` | Path-jailed directory + symlink/traversal blocks + secret scrubbing | macOS, Linux, Windows (`sandbox_exec` is local-dev only; requires host `/bin/sh` or `cmd.exe`) | Shared NFS/SMB mount or `workspace_archive = "filestore"` | Fast local dev without Docker, CI unit tests, Copilot SDK local workspace (file tools work without a shell; `sandbox_exec` is not supported in the chiseled `aorg-server` image) |
| `docker` (also `oci`) | Linux OCI container (`--cap-drop=ALL`, `no-new-privileges`, CPU/mem/PID caps, `--network=none` or proxy) | Direct Docker Engine API over `/var/run/docker.sock`, Windows named pipe, or `DOCKER_HOST` (no `docker` CLI needed) | Named volume + `workspace_archive = "filestore"` + overlay image snapshots | Local dev with real package installs, self-hosted single-node or multi-node, and chiseled `aorg-server` with `/var/run/docker.sock` mounted |
| `k8s_agent_sandbox` | Kubernetes SIG Apps `SandboxClaim` / `SandboxWarmPool` (gVisor / Kata Containers) | Direct Kubernetes API (in-cluster ServiceAccount, `kubeconfig`, or `api_endpoint`; Pod exec via WebSocket `v4.channel.k8s.io`, no `kubectl` needed) | Native cluster scheduling & stable pod DNS | Self-hosted EKS, AKS, GKE, k3s, Orleans silo clusters, and chiseled `aorg-server` in Kubernetes |
| `aca_sandbox` | Azure Container Apps Dynamic Sessions / SandboxGroups (Hyper-V microVM) | Linux microVM | Native session identifier & snapshots | Managed Azure deployments with hypervisor isolation |
| `daytona` / `e2b` | Managed cloud microVM / container sandboxes | Linux microVM | Native `sandbox_id` reconnect & snapshots | Zero-ops SaaS coding/build sandboxes & DeepAgents parity |

### Minimal / Chiseled Container Images (`ghcr.io/danielgerlag/aorg-server`)

The published `aorg-server` image stays minimal/chiseled (no `/bin/sh`, no `docker` CLI, no `kubectl`). Both `.NET` and `Python` runtimes use the official Docker and Kubernetes SDKs as optional dependencies, keeping `AutoOrg.Runtime` and `autoorg-core` free of third-party dependencies:

- **`.NET` optional packages** (bundled automatically in `aorg-server` and `aorg` CLI; custom hosts reference and register them at startup):
  - `AutoOrg.Sandbox.Docker` (`Docker.DotNet` SDK) — call `DockerSandboxProviders.Register()`.
  - `AutoOrg.Sandbox.E2B` (E2B platform and envd APIs) — call `E2BSandboxProviders.Register()` from `AutoOrg.Sandbox.E2B`.
  - `AutoOrg.Sandbox.Kubernetes` (`KubernetesClient` SDK) — call `KubernetesSandboxProviders.Register()`.
- **`Python` optional extras:** `pip install 'autoorg-core[docker]'`, `'autoorg-core[kubernetes]'`, or `'autoorg-core[sandboxes]'` (also exposed on `autoorg-langgraph`).
- **`docker`:** Talks directly to the Docker Engine API over local sockets/pipes (`/var/run/docker.sock`, Windows named pipe `npipe://./pipe/docker_engine`) or **remote Docker hosts** (`tcp://`, `http://`, `https://` with TLS/mTLS, plus `ssh://` in Python). Mount `-v /var/run/docker.sock:/var/run/docker.sock` or configure `[sandboxes].docker_host` (or `DOCKER_HOST`) — no `docker` CLI is required.
- **`k8s_agent_sandbox`:** Calls the Kubernetes API directly via the pod's mounted ServiceAccount, a `kubeconfig` file (`[sandboxes].kubeconfig` / `KUBECONFIG` / `~/.kube/config`, including exec credential plugins and mTLS), `[sandboxes].kube_api_server`, or an HTTP router (`[sandboxes].api_endpoint`), executing commands over Kubernetes Pod Exec WebSockets — no `kubectl` is required.
- **`local_dir`:** File tools (`sandbox_list_files`, `sandbox_read_file`, `sandbox_write_file`, `sandbox_edit_file`, `sandbox_delete_file`, `sandbox_publish_file`) work without a shell, but **`sandbox_exec` is local-development only** and returns an explicit `ProviderError` when `/bin/sh` is unavailable (such as inside the chiseled `aorg-server` image). Use `docker`, `k8s_agent_sandbox`, `aca_sandbox`, `daytona`, or `e2b` for containerized command execution.

---

## Declarative Configuration (`bindings/aorg.<env>.toml`)

```toml
[threads]
backend = "postgres"
connection_string = "${POSTGRES_CONN}"

[files]
backend = "s3"                    # or "gcs" | "azure_blob" | "local" | "in_memory"
bucket = "${FILES_BUCKET}"
region = "${AWS_REGION}"
# prefix = "sandboxes"            # optional key prefix

[sandboxes]
backend = "docker"                # "local_dir" | "docker" | "k8s_agent_sandbox" | "aca_sandbox" | "daytona" | "e2b"
root_dir = "../data/sandboxes"    # local_dir only (local disk or NFS/SMB mount)
# docker_host = "unix:///var/run/docker.sock" # optional override: unix://, npipe://, tcp://, http://, https:// (or ssh:// in Python); defaults to DOCKER_HOST or platform socket/pipe
# docker_tls_verify = true                    # enable TLS + server cert verification (defaults to DOCKER_TLS_VERIFY; default true for https://)
# docker_cert_path = "./certs/docker"         # directory containing ca.pem, cert.pem, key.pem (defaults to DOCKER_CERT_PATH or ~/.docker)
# docker_ca_cert = "./certs/ca.pem"           # optional explicit CA PEM path (supports one-way TLS without client cert)
# docker_client_cert = "./certs/cert.pem"     # optional explicit client cert PEM path (pair with docker_client_key)
# docker_client_key = "./certs/key.pem"       # optional explicit client private key PEM path
# docker_network = "aorg-sandboxes"           # optional pre-existing Docker network on local or remote daemon
# proxy_host = "10.0.1.10"                    # routable host IP/DNS for remote Docker / k8s / cloud sandboxes reaching the runtime egress proxy / identity broker
# proxy_port = 18080                          # optional fixed port for the egress proxy (0 = ephemeral); starts eagerly on all replicas when set
# proxy_signing_secret = "${AORG_CLUSTER_SECRET}" # optional HMAC-SHA256 secret for stateless cross-replica proxy lease tokens (defaults to AORG_CLUSTER_SECRET)
# proxy_tls = true                            # encrypt sandbox -> proxy traffic with native TLS (https://aorg:<token>@... and https://.../_aorg_gateway/...)
# proxy_tls_intercept = "credentials"         # "off" (default) | "credentials" | "all": CA-backed TLS-terminating CONNECT for transparent HTTPS credential injection & SNI/Host validation
# proxy_ca_cert = "./certs/proxy-ca.pem"      # optional shared host-only CA cert PEM (pair with proxy_ca_key); defaults to an ephemeral in-memory ECDSA CA
# proxy_ca_key = "./certs/proxy-ca-key.pem"   # optional shared host-only CA private key PEM (never copied into sandboxes)
# proxy_tls_sans = "proxy.internal,10.0.1.10" # optional extra SANs for the proxy listener TLS certificate
# proxy_public_url = "https://proxy.example.com" # optional public HTTP/HTTPS base URL for the built-in egress proxy & credential gateway (preserves per-thread lease tokens)
# identity_port = 18081                       # optional fixed port for the cloud identity broker (0 = ephemeral)
# external_proxy_url = "http://proxy:3128"    # optional standalone external proxy URL (or public URL override when paired with proxy_host/proxy_port)
# egress_enforced = true                      # confirm external firewall/network policy when routing remote proxy_only traffic to proxy_host
# kubeconfig = "/path/to/kubeconfig"          # optional k8s_agent_sandbox override (defaults to in-cluster ServiceAccount, KUBECONFIG, or ~/.kube/config; no kubectl needed)
# template = "aorg-agent-sandbox"             # k8s_agent_sandbox default SandboxTemplate / SandboxWarmPool name (matches Helm sandboxes.templateName)
# warm_pool = "aorg-agent-sandbox"            # optional k8s_agent_sandbox SandboxWarmPool override (defaults to template; per-profile override: k8s_warm_pool)
idle_ttl_minutes = 30
snapshot_on_idle = true
workspace_archive = "filestore"   # "none" | "filestore" (archives /workspace into [files] for cross-node hydration)

[sandboxes.profiles.python-builder]
image = "python:3.12-slim"
devcontainer = ".devcontainer/builder/devcontainer.json" # optional: reads image + postCreateCommand
setup_script = "./scripts/warm-env.sh"                   # optional: baked once into cached aorg-sbx-profile:<hash>
workdir = "/workspace"
persist_user_toolchains = true                           # redirects uv/pip/npm/cargo/go prefixes inside /workspace/.aorg-tools
cpu = 2.0
memory_mb = 2048
disk_mb = 10240
egress = "proxy_only"                                    # "deny_all" | "proxy_only" | "allow_all"
allowed_hosts = ["pypi.org", "files.pythonhosted.org", "api.github.com"]

[sandboxes.profiles.python-builder.env]
APP_ENV = "staging"
PYTHONUTF8 = "1"

[[sandboxes.profiles.python-builder.seed_files]]
src = "./templates"   # must exist, or the sandbox is not created
dest = "/workspace/templates"
readonly = true

[[sandboxes.profiles.python-builder.credentials]]
name = "github"
hosts = ["api.github.com", "github.com"]
header = "Authorization"
scheme = "Bearer"
secret_env = "GITHUB_TOKEN"       # resolved on HOST only; scrubbed from sandbox process env!

[sandboxes.profiles.python-builder.cloud_identity]
aws_role_arn = "arn:aws:iam::123456789012:role/aorg-builder-readonly"
aws_region = "us-east-1"
azure_managed_identity_client_id = "${AZURE_AGENT_MI_CLIENT_ID}"
gcp_service_account = "aorg-builder@proj.iam.gserviceaccount.com"
token_ttl_sec = 600

[agents.BugFixerAgent]
sandbox_profile = "python-builder"
```

### Azure Container Apps Dynamic Sessions (`backend = "aca_sandbox"`)

```toml
[sandboxes]
backend = "aca_sandbox"
pool_management_endpoint = "${AZURE_ACA_SANDBOX_ENDPOINT}" # e.g. https://<region>.dynamicsessions.io/subscriptions/<sub>/resourceGroups/<rg>/sessionPools/<pool>
pool_type = "shell"                                        # "shell" (default, 2025-02-02-preview POST /executions) | "python" / "pythonlts" (2024-02-02-preview POST /code/execute)
# api_version = "2025-02-02-preview"                       # optional override (defaults to 2025-02-02-preview for shell, 2024-02-02-preview for python)
# managed_identity_client_id = "${AZURE_CLIENT_ID}"        # optional user-assigned Managed Identity client ID
# api_key = "${AZURE_ACA_SANDBOX_KEY}"                     # optional static key override (tests/proxies); omit to use Entra ID tokens
egress_enforced = true                                     # required when profile egress != "allow_all" (configure sessionNetworkConfiguration on the pool)
```

- **Authentication:** Acquires and caches Entra ID Bearer tokens scoped to `https://dynamicsessions.io/.default` (overridable via `auth_scope`), refreshing proactively before expiry and retrying once on `401 Unauthorized`. `aorg-server` and `aorg` CLI use `Azure.Identity.DefaultAzureCredential` (via `FoundryModelDriver.Register()`), and Python uses `azure.identity.DefaultAzureCredential` when installed; both runtimes also include a built-in zero-dependency fallback chain (`IDENTITY_ENDPOINT`/`IDENTITY_HEADER`, Service Principal env vars, IMDS, and `az account get-access-token`). Grant the app's Managed Identity the **Azure ContainerApps Session Executor** role on the session pool.
- **Endpoints & Working Directory:** `pool_type = "shell"` defaults to `api_version = "2025-02-02-preview"`, executes via `POST /executions` (`{"shellCommand": "..."}`), and uses `2025-*` file routes (`POST /files`, `GET /files/{name}/content`, `DELETE /files/{name}` with `&path=<dir>`). `pool_type = "python"` / `"pythonlts"` defaults to `api_version = "2024-02-02-preview"` (`POST /code/execute`, `POST /files/upload`, `GET /files/content/{rel}`). The default session working directory is `/mnt/data` (used automatically when a profile leaves `workdir` at the generic `/workspace` default).

---

## Preinstalled & Runtime-Installed Software

1. **Preinstalled software (cached profile images):**
   - Set `image`, `devcontainer` (`image` + `postCreateCommand`), and/or `setup_script`.
   - `DockerSandboxProvider` computes `profileHash = sha256(image + devcontainer + setup_script + seed_files)`, runs the setup once in an ephemeral builder container, and commits a cached local image `aorg-sbx-profile:<hash[:12]>`. Subsequent turns boot instantly with no reinstall delay.
2. **Runtime-installed software that follows the agent:**
   - **Workspace-scoped toolchains (`persist_user_toolchains = true`):** Sets `UV_PROJECT_ENVIRONMENT`, `PIP_TARGET`, `PYTHONPATH`, `NPM_CONFIG_PREFIX`, `CARGO_HOME`, and `GOPATH` under `/workspace/.aorg-tools` and prepends their `bin` directories to `PATH`. Any Python, Node, Rust, or Go package installed by the agent during a turn is automatically included in `/workspace` and migrates to Node B via `[files]`.
   - **OS-level packages (`snapshot_on_idle = true`):** Snapshots the container overlayfs layer (or remote provider snapshot) and records `snapshotId` in `SandboxLeaseRef`.

---

## Zero-Secret Security Model

Agents executing shell commands **never receive real API keys or long-lived cloud credentials in their environment**:

1. **Secret scrubbing & output redaction:** Any variable named in `credentials[].secret_env` is explicitly stripped from sandbox process environments (after all profile, toolchain, and hook env merges). As defense-in-depth, configured credential secret values (and their `Basic:` base64 encodings) are also redacted (`[REDACTED]`) from `sandbox_exec` stdout/stderr if an upstream echoes injected headers back in its response body.
2. **Host-side Egress Credential Proxy & HTTPS Gateway (`egress = "proxy_only"`):**
   - Each sandbox receives an ephemeral, per-lease `Proxy-Authorization` token in `HTTP_PROXY` / `HTTPS_PROXY` (plus `NO_PROXY=127.0.0.1,localhost,host.docker.internal`).
   - **Multi-replica Kubernetes ClusterIP Service support:** When `[sandboxes].proxy_port` is configured (matching the Helm chart's `<release>-sandbox-proxy` Service), `AgentSandboxManager` starts `SandboxEgressProxy` eagerly on every replica at startup. When `AORG_CLUSTER_SECRET` (automatically injected by the Helm chart) or `[sandboxes].proxy_signing_secret` is set, lease tokens are stateless HMAC-SHA256 signed tokens (`aorg_pxs1.<payload>.<sig>`, containing only policy metadata and `secret_env` names — never secret values) so any replica behind the ClusterIP Service validates and enforces the lease without local in-memory state.
   - **Kubernetes `SandboxTemplate` DNS & `NetworkPolicy`:** When using `kubernetes-sigs/agent-sandbox` with `auto-org`'s egress `NetworkPolicy`, set `spec.networkPolicyManagement: Unmanaged` on `SandboxTemplate` (so `agent-sandbox-controller` does not auto-create a permissive `<template>-network-policy`) and `spec.podTemplate.spec.dnsPolicy: ClusterFirst` (so sandbox pods resolve in-cluster Services via cluster DNS instead of public DNS). Both are configured automatically by the `auto-org` Helm chart when `sandboxes.enabled=true`.
   - Unlisted domains receive `403 Forbidden` and emit a `SANDBOX_EGRESS_DENIED` audit event surfaced in Mission Control.
   - For plaintext HTTP requests matching `credentials[].hosts`, the proxy injects the configured header (`Authorization: Bearer ...`) directly on the wire.
   - For **HTTPS** targets, you can either:
     - Enable **`proxy_tls_intercept = "credentials"`** (or `"all"`) to run a host-owned CA (ephemeral in-memory ECDSA CA by default, or shared `proxy_ca_cert` + `proxy_ca_key`). The host keeps the CA private key strictly off the sandbox, provisions the public CA combined with system roots to `/tmp/.aorg-proxy-ca-bundle.pem` (exporting `SSL_CERT_FILE`, `CURL_CA_BUNDLE`, `REQUESTS_CA_BUNDLE`, `GIT_SSL_CAINFO`, and `NODE_EXTRA_CA_CERTS`), mints short-lived per-host leaf certs on the fly, rejects TLS SNI and `Host` header mismatches, and transparently injects zero-secret credentials into standard HTTPS clients (`git clone https://github.com/...`, `curl https://api.github.com/...`, SDKs).
     - Enable **`proxy_tls = true`** to encrypt the sandbox → proxy hop itself (`HTTPS_PROXY=https://aorg:<token>@...` and `AORG_CRED_GATEWAY_<RULE>=https://...`) so per-thread lease tokens and credential gateway payloads never traverse the network in plaintext.
     - Or use the explicit **HTTPS Credential Gateway** (`AORG_CRED_GATEWAY_<RULE>` and `AORG_CRED_GATEWAY_TOKEN` with header `X-Aorg-Proxy-Token: $AORG_CRED_GATEWAY_TOKEN`), where the host verifies the target host against `rule.hosts`, opens upstream TLS, injects the secret header, and disables redirects so credentials never leak to a third host. Use `scheme = "Bearer"` for REST APIs or `scheme = "Basic:<username>"` (e.g. `scheme = "Basic:x-access-token"`) for HTTP Basic upstreams such as Git Smart HTTP (`git clone`).
3. **Fail-closed network isolation:**
   - `docker` creates an explicit `--internal` bridge network for `proxy_only` sandboxes (failing closed if unavailable). On native Linux with a local Docker daemon, the host proxy and identity broker are reached through that bridge's gateway; macOS/Windows VM-based Docker/Podman may still strip the route to `host.docker.internal`, so use `egress = "allow_all"` with `[[credentials]]` during local dev—the host proxy still runs, scrubs `secret_env`, and injects credentials via `$AORG_CRED_GATEWAY_*`. For remote Docker hosts using `egress = "proxy_only"`, attach a `--internal` `docker_network` (or a firewall-enforced `docker_network` with `egress_enforced = true`), supply `external_proxy_url`, or set `proxy_host` + `egress_enforced = true`. On local Docker daemons (`unix://`, `npipe://`), host `readonly = true` seed files are mounted as kernel `:ro` bind mounts so `sandbox_exec` cannot overwrite or delete them; on **remote Docker hosts** (`tcp://`, `http://`, `https://`, `ssh://`), readonly seed directories are populated into a daemon-side named volume and mounted `:ro` (preserving kernel-enforced immutability and local↔remote workspace archive parity; single-file readonly seeds fail closed because Docker named volumes require directory mount targets).*
   - `local_dir` cannot enforce OS-level egress firewalls on arbitrary child shells; under `egress = "deny_all"` or `"proxy_only"`, `sandbox_exec` fails closed unless you explicitly opt in with `trust_local_exec = true` in `[sandboxes]` (for local dev/CI only).
   - Cloud backends:
     - `e2b` enforces `deny_all` natively via E2B `network.denyOut = ["0.0.0.0/0"]` and `proxy_only` via `network = { allowOut: ["<proxy-ip>/32", ...], denyOut: ["0.0.0.0/0"] }` when a routable `proxy_host`, `proxy_public_url`, or `external_proxy_url` is configured (no `egress_enforced = true` required).
     - `daytona` enforces `deny_all` natively via `networkBlockAll = true` and `proxy_only` via `outboundProxyUrl` + `networkAllowList` (resolved proxy IPv4 `/32` CIDRs) when a routable proxy endpoint is configured; if the Daytona organization tier forbids sandbox-level network overrides (Tier 1/2), sandbox creation fails closed with an actionable error. For remote backends (`daytona`, `e2b`, `aca_sandbox`, `k8s_agent_sandbox`), `readonly = true` seed files are strictly enforced by the sandbox file tools (`sandbox_write_file`, `sandbox_edit_file`, `sandbox_delete_file`); `chmod a-w` is additionally applied on remote sandboxes as best-effort protection against accidental overwrites, not kernel-enforced immutability against `sandbox_exec` running as the file owner.
     - `k8s_agent_sandbox` and `aca_sandbox` fail closed under `deny_all` / `proxy_only` unless `egress_enforced = true` (or `external_proxy_url` for `proxy_only`) confirms cluster/network policy enforcement.
     - Use `proxy_public_url` (supports `http://` and `https://`) to expose `aorg-server`'s built-in egress proxy and credential gateway behind a public address or TLS reverse proxy while preserving per-thread `aorg:<token>@` lease authentication. Standalone `external_proxy_url` (without `proxy_host`/`proxy_port`/`proxy_public_url`, or with explicit `user:pass@` credentials) targets an external proxy verbatim without emitting unreachable `127.0.0.1` credential gateway variables into cloud sandboxes.
4. **Short-Lived Cloud Workload Identity Broker (`cloud_identity`):**
   - Exposes standard cloud SDK hooks (`AWS_CONTAINER_CREDENTIALS_FULL_URI` + `AWS_CONTAINER_AUTHORIZATION_TOKEN`, Azure `IDENTITY_ENDPOINT` + `IDENTITY_HEADER`, GCP `AORG_GCP_IDENTITY_ENDPOINT`) authenticated by an ephemeral per-sandbox bearer token.
   - Fails closed with HTTP `503` unless a real upstream STS/IMDS/IAM token endpoint (`AORG_AWS_STS_ENDPOINT`, `AORG_AZURE_IMDS_ENDPOINT`, `AORG_GCP_IAM_ENDPOINT`) or custom minter is configured — never fabricates credentials in production.
   - Tokens are minted with `token_ttl_sec` (default 600s) and **immediately revoked** when the sandbox is destroyed or an operator clicks **Revoke Identity Leases** in Mission Control.
5. **Multi-org isolation & A→B→A workspace consistency:**
   - Sandbox IDs, local directories, lease keys, and `[files]` archive scopes include the organization name (`orgScope`), isolating sandboxes across orgs sharing `[threads]`/`[files]`.
   - Each workspace tracks its archive generation (`.aorg-meta/archive-gen.txt` / `.aorg-archive-gen`) so A → B → A node migrations replace stale local workspaces cleanly while preserving internal relative symlinks and executable permission bits.
6. **Keep irreversible mutations outside the sandbox:** Grant the sandbox least-privilege read/build/test credentials, and keep `irreversible tool` actions (PR merges, production deploys, transfers) inside verified deterministic `.aorg` actors.

---

## Runtime & Harness Integration

- **.NET MAF & Orleans (`OrgFabricEngine`):** Automatically acquires the bound `(agent, thread_key)` sandbox at the start of each agent turn, registers capability-jailed `sandbox_*` `AIFunction` tools (`sandbox_exec`, `sandbox_list_files`, `sandbox_read_file`, `sandbox_write_file`, `sandbox_edit_file`, `sandbox_delete_file`, `sandbox_publish_file`), and snapshots `/workspace` on turn completion when `workspace_archive = "filestore"`.
- **GitHub Copilot SDK (`CopilotSdkAgentHost`):**
  - With `local_dir`: pins `SessionConfig.WorkingDirectory` to the thread's path-jailed directory.
  - With remote/container backends (`docker`, `k8s_agent_sandbox`, `aca_sandbox`): denies host shell/git/filesystem built-ins (`EnableHostGitOperations = false`) so every shell and file action executes exclusively inside the portable sandbox through the bound `sandbox_*` tools.
- **Python LangGraph & DeepAgents (`AutoOrgLangGraphEngine`):**
  - Standard LangGraph agents receive the exact same `sandbox_*` tools.
  - `provider = "deepagents"` automatically attaches `AutoOrgSandboxBackend` (implementing DeepAgents' `SandboxBackendProtocol`) instead of the ephemeral in-memory `StateBackend`, while preserving `_AutoOrgDeepAgentGuard` (`turns` / `tokens` / `.aorg` capability jail).

---

## Mission Control: Managing Sandboxes

When `[sandboxes]` is configured, `aorg-server` (`appliance`, `orleans`, `api` control plane) and `aorg viz` advertise `"sandboxes"` in `/mission/discovery` and enable **Explore → Sandboxes** in Mission Control (`/mission/`):

- **Inventory & Metrics:** View active, snapshotted, migrated, and terminated leases across agents, plus blocked egress counts.
- **Workspace File Browser:** Safely browse `/workspace` directories, preview files (`text/plain` + `X-Content-Type-Options: nosniff` + `Content-Security-Policy: sandbox`), and download artifacts even when a sandbox is idle/archived in `[files]`.
- **Exec & Egress Audit Trail:** Live SSE feed of shell commands, allowed/denied outbound hosts, injected credential rule names (never secret values), and cloud token mints.
- **Admin-Gated Lifecycle Controls:** Snapshot now, immediately revoke active proxy/cloud identity tokens, or stop & purge workspaces behind Mission Control's `#authorize` admin auth gate.

---

## Scoping, Isolation & Lifecycle

### Isolation vs. Sharing Across Agents & Actors

- **Declarative agent bindings (`[agents.<Name>].sandbox_profile`):** Isolated per agent by default.
  - Threaded agents such as `agent Builder[issue_id]` reuse one sandbox across turns for `(agent_name, thread_key)`.
  - Stateless agents (no `[thread_field]`) get a fresh sandbox per activation keyed by `(agent_name, inboundEnvelopeId)` so concurrent messages never race.
- **Declarative shared workspaces (`sandbox_workspace`):** Set `sandbox_workspace = "<name>"` on `[agents.<Name>]` and/or `[tools.<Name>]` to share one portable `/workspace` across multiple agents and deterministic actors (keyed by `correlation_id` or `entity` key). All agents and tools sharing a `sandbox_workspace` must resolve to the same `sandbox_profile`. Its users take turns: an agent holds the workspace for its whole turn, and a tool for one call. Only `[threads] backend = "postgres"` enforces that across replicas. With another store, it is enforced inside one process. Prefer a workspace name that isn't an agent's name: such a workspace shares the lock of that agent's conversation, and the runtime refuses to start, or to upgrade live, when these locks could form a circle. An agent with a thread key forms one with a tool that has `sandbox_scope = "correlation"` in the same workspace, because one turn's correlation id can be another turn's thread key. `sandbox_scope = "entity"` avoids that. An upgrade is also refused when only the old and the new agents together could, because turns of both can run at the same time. Workspace names can't contain `:` or start with `__`.
- **Cross-agent file handoff without sharing a container:** Publish artifacts with `sandbox_publish_file` into `[files]` and pass `OrgFile` references downstream.

---

## Sandboxed `stdio` MCP & CLI Tools (Agents & Actors)

By default, `[tools.<Name>]` with `backend = "mcp"` (`transport = "stdio"`) or `backend = "cli"` execute on the runtime host (keeping privileged secrets off agent sandboxes). To run untrusted `npx`/`uvx` MCP servers, execute `stdio` MCP/CLI tools from the minimal chiseled `aorg-server` image, or let actors and agents share a sandbox `/workspace`, configure sandbox execution per tool:

```toml
# Dedicated warm tool sandbox — works for BOTH actors and agents
[tools.Playwright]
backend = "mcp"
transport = "stdio"
command = "npx"
args = ["-y", "@playwright/mcp@latest"]
sandbox_profile = "node-mcp"
sandbox_scope = "shared"            # "shared" (default) | "correlation" | "entity" | "caller"

# Shared workspace across agent(s) AND actor(s)
[agents.BugFixerAgent]
sandbox_profile = "python-builder"
sandbox_workspace = "repo"

[tools.RepoMcp]
backend = "mcp"
transport = "stdio"
command = "python3"
args = ["/workspace/tools/repo_mcp.py"]
sandbox_workspace = "repo"          # inherits profile from [agents.BugFixerAgent] & joins its /workspace; defaults sandbox_scope to "entity"
sandbox_scope = "entity"            # matches actor key to agent thread key (falls back to correlation_id)

# Agent-only caller-scoped tool (runs inside whichever agent called it)
[tools.LocalHelper]
backend = "cli"
command = "python3"
subcommand.check = "/workspace/check.py {path}"
sandbox_scope = "caller"            # rejected at startup if bound by an actor or sandbox-less agent
```

- **Backend support:**
  - `backend = "mcp"` (`transport = "stdio"`): keeps a persistent bidirectional JSON-RPC 2.0 stream inside **`docker`**, **`k8s_agent_sandbox`** (direct Kubernetes API), and **`local_dir`** sandboxes (scrubbing `credentials[].secret_env` and auto-reconnecting if an idle sandbox is stopped or migrated). Backends without persistent bidirectional stdio (`aca_sandbox`, `daytona`, `e2b`, or `k8s_agent_sandbox` HTTP `api_endpoint`) fail closed with an actionable error—use `transport = "http"` for those.
  - `backend = "cli"`: runs one-shot via `ExecAsync` and works on **all** sandbox backends.
- **Startup validation (`ValidateAgainstSpec`):** Rejects `sandbox_scope = "caller"` when any actor calls the tool or a bound agent has no `sandbox_profile`, rejects conflicting `sandbox_profile`s on the same `sandbox_workspace`, rejects a tool that joins the sandbox of an agent without a thread key by the agent's name, and rejects `sandbox_workspace` names and combinations whose locks could collide or deadlock.

### Suspension & Cleanup

1. **Automatic idle suspend (`idle_ttl_minutes`):** `AgentSandboxManager` runs a background reaper every 5–60s (skipping active turns). Once a sandbox's `LastActiveUtc` exceeds `idle_ttl_minutes`, it optionally snapshots (`snapshot_on_idle = true` / `workspace_archive = "filestore"`), runs `docker stop`, and **revokes its egress proxy and cloud identity tokens**. A later turn wakes/rehydrates it automatically.
2. **Explicit workflow cleanup:** For bounded workflows (such as an issue-to-PR run), call `sandboxes.DestroyAsync(agentName, key, purgeWorkspace: true)` once the workflow reaches a terminal state to remove the container, volume, and lease immediately.
3. **Operator controls:** Use Mission Control (**Explore → Sandboxes**) to **Snapshot**, **Revoke**, or **Destroy / Purge** any sandbox on demand.

Destroying a sandbox without a purge keeps its lease, marked `terminated`. Code still holding the old sandbox handle can't bring a destroyed Daytona or E2B sandbox back; acquire it again instead. If the backend refuses to delete the sandbox, the call fails and the lease stays as it was, so you can retry. If another replica is running a turn in the sandbox, the call waits for that turn to finish.

The Docker reaper also scans at startup. Expired containers without a lease, or whose profile no longer exists, are stopped without deleting their workspaces. After migration it removes the old container, but only deletes its volume when the current lease points to a workspace archive. Multi-node Docker recovery assumes a Docker daemon and stable node ID per node, plus a shared thread store with distributed locking (such as Postgres) to serialize acquisition and recovery.

---

## Worked Example: `GitHubSoftwareFactory`

`examples/GitHubSoftwareFactory` includes a ready-to-run Docker sandbox + zero-secret egress proxy configuration (`bindings/aorg.sandbox.toml`) that demonstrates:

- **One shared per-issue Docker sandbox (`GitWorkspace/GH-<n>`):** `BugFixerAgent`, `FeatureBuilderAgent`, `TestRunner`, and `ReviewerAgent` all work against the same container workspace via `GitHubTools.cs`, while `.aorg` attenuation keeps `ReviewerAgent` read-only.
- **Zero-secret `git clone` over the HTTPS Credential Gateway:** Host `GITHUB_TOKEN` (from `gh auth token`) is scrubbed from the container and injected on the wire via `scheme = "Basic:x-access-token"` (`$AORG_CRED_GATEWAY_GITHUB`).
- **Host-side irreversible PR gate:** `GitHubApi` stays outside the container on the host (`policy { deny agent(*) -> tool(GitHubApi) }`), re-verifying `SHA256(diff) == diff_hash` before applying the patch and opening the PR.

```bash
export GITHUB_TOKEN="$(gh auth token)"
dotnet build examples/GitHubSoftwareFactory/maf/GitHubSoftwareFactory.csproj
aorg viz examples/GitHubSoftwareFactory/github-factory.aorg \
  --bindings examples/GitHubSoftwareFactory/bindings/aorg.sandbox.toml \
  --tools-assembly examples/GitHubSoftwareFactory/maf/bin/Debug/net10.0/GitHubSoftwareFactory.dll \
  --opt repo=danielgerlag/auto-org-factory-demo --port 5186
```

Open `http://127.0.0.1:5186/mission`, dispatch an issue number (e.g. `6` or `#6`), and inspect the live container, `/workspace/repo` files, and `credential=github` egress audit events under **Explore → Sandboxes**.

---

## Sandbox conformance checks (`aorg certify --suite 14`)

Suite 6 (checks `6.5`–`6.6`) and **Suite 14 (`sandboxes`, checks `14.0`–`14.7`)** of the [Runtime Target TCK](/runtime-target-spec) verify sandbox bindings, thread isolation, cross-OS path-jail enforcement, readonly seed files, toolchain env redirection, Node A → Node B migration, zero-secret egress proxy, and cleanup:

```bash
aorg certify --builtin dotnet --suite 14
aorg certify --adapter "python -m autoorg.tck_adapter" --suite 14
```
