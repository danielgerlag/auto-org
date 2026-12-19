locals {
  labels = merge({ project = var.project_label }, var.labels)

  is_run      = var.platform == "cloudrun"
  is_vm       = var.platform == "compute"
  cloudrun_memory_mib = endswith(var.cloudrun_memory, "Gi") ? tonumber(trimsuffix(var.cloudrun_memory, "Gi")) * 1024 : tonumber(trimsuffix(var.cloudrun_memory, "Mi"))
  cloudrun_memory_bounds = {
    "1" = { min = 512, max = 4096 }
    "2" = { min = 512, max = 8192 }
    "4" = { min = 2048, max = 16384 }
    "6" = { min = 4096, max = 24576 }
    "8" = { min = 4096, max = 32768 }
  }
  org_source  = var.org_file != "" ? var.org_file : var.org_url
  server_mode = var.server_mode != "" ? var.server_mode : (local.org_source == "" ? "api" : "appliance")
  api_mode    = local.server_mode == "api"
  use_orleans = var.orleans_provider != "none"
  use_redis   = var.orleans_provider == "redis"
  need_sql    = var.state_store == "postgres" || var.orleans_provider == "postgres" || local.api_mode
  use_nat     = local.is_vm || var.vpc_egress == "all-traffic"
  use_https    = var.load_balancer && var.domain != ""
  foundry          = var.model_provider == "foundry"
  vertex           = var.model_provider == "vertex"
  azure_secret     = local.foundry && nonsensitive(var.azure_client_secret != "")
  has_files_bucket = var.files_bucket_name != ""
  use_sandboxes    = var.sandbox_backend != "none"
  sandbox_secret   = local.use_sandboxes && nonsensitive(var.sandbox_api_key != "")

  # Model provider API keys: environment variable name => Secret Manager secret suffix, for keys that are set.
  provider_keys = {
    for env, suffix in { VERTEX_API_KEY = "vertex-api-key", AWS_BEARER_TOKEN_BEDROCK = "bedrock-api-key" } :
    env => suffix if nonsensitive((env == "VERTEX_API_KEY" ? var.vertex_api_key : var.bedrock_api_key) != "")
  }

  ghcr  = startswith(var.image, "ghcr.io/")
  image = local.ghcr ? "${var.region}-docker.pkg.dev/${var.project_id}/${google_artifact_registry_repository.ghcr[0].repository_id}/${trimprefix(var.image, "ghcr.io/")}" : var.image

  org_bundle  = endswith(lower(split("?", local.org_source)[0]), ".orgir.json")
  org_content = var.org_file != "" ? file(var.org_file) : try(data.http.org[0].response_body, "")
  # Use the CLI-supplied canonical IR hash when present (independent of certificate issuedAt),
  # otherwise hash raw org_content directly so direct Terraform runs never trust unverified
  # certificate metadata or lose JSON numeric types.
  org_hash   = local.api_mode ? "" : (var.org_hash != "" ? var.org_hash : sha256(local.org_content))
  org_object = local.org_bundle ? "org-${local.org_hash}.orgir.json" : "org-${local.org_hash}.aorg"

  model_id = var.model_id != "" ? var.model_id : (local.vertex ? "gemini-3.5-flash" : "gpt-5.4-mini")
  tiers = [
    "fast-llm", "sales-llm", "legal-llm", "default-llm", "support-llm", "org-llm", "chat-llm", "ops-llm",
    "builder-llm", "reviewer-llm", "coding-frontier", "adversarial-alt-family", "writer-llm", "director-llm",
    "qa-llm", "triage-llm", "village-llm", "standard",
  ]

  bindings = templatefile("${path.module}/templates/aorg.toml.tftpl", {
    state_store               = var.state_store
    model_provider            = var.model_provider
    model_id                  = local.model_id
    tiers                     = local.tiers
    files_bucket_name         = var.files_bucket_name
    sandbox_backend           = var.sandbox_backend
    sandbox_api_url           = var.sandbox_api_url
    sandbox_has_api_key       = local.sandbox_secret
    sandbox_workspace_archive = var.sandbox_workspace_archive
    sandbox_k8s_namespace     = var.sandbox_k8s_namespace
    sandbox_k8s_template      = var.sandbox_k8s_template
  })

  # Cloud SQL PostgreSQL default max_connections scales with RAM:
  # db-f1-micro (0.6 GB) allows 25 (~18-20 usable), db-g1-small (1.7 GB) allows 50 (~40-45 usable),
  # and db-custom-1-3840 (3.75 GB) allows 100 (~90 usable). Auto-sizing keeps a single instance
  # (and a 2x rolling deploy on db-g1-small+) below usable max_connections so the server sheds
  # load cleanly with 503 instead of exhausting Cloud SQL connection slots.
  default_db_max_pool_size = (
    var.db_tier == "db-f1-micro" ? 12 :
    var.db_tier == "db-g1-small" ? 20 :
    24
  )
  db_max_pool_size = var.db_max_pool_size > 0 ? var.db_max_pool_size : local.default_db_max_pool_size

  # Environment shared by both platforms. Secret values are added per platform.
  server_env = merge(
    {
      AORG_HOST       = "0.0.0.0"
      AORG_MODE       = local.server_mode
      AORG_BINDINGS   = "/config/aorg.toml"
      AORG_ROLE_TASKS  = "deferred"
      AORG_CLUSTER    = local.use_orleans ? "orleans" : "none"
      AORG_UI         = local.use_orleans ? "false" : "true"
      AORG_ADMIN_PORT = var.enable_admin_port ? "8081" : ""
    },
    local.api_mode ? {} : (local.org_bundle ? {
      AORG_BUNDLE = "/config/${local.org_object}"
      } : {
      AORG_SPEC = "/config/${local.org_object}"
    }),
    var.proof_policy != "" ? { AORG_PROOF_POLICY = var.proof_policy } : {},
    var.mock_tools ? { AORG_MOCK_TOOLS = "true" } : {},
    local.need_sql ? {
      PG_HOST               = google_sql_database_instance.db[0].private_ip_address
      PG_DATABASE           = var.db_name
      PG_USER               = var.db_user
      AORG_PG_MAX_POOL_SIZE = tostring(local.db_max_pool_size)
    } : {},
    local.use_orleans ? { ORLEANS_PROVIDER = var.orleans_provider } : {},
    local.foundry ? {
      FOUNDRY_ENDPOINT = var.foundry_endpoint
      AZURE_TENANT_ID  = var.azure_tenant_id
      AZURE_CLIENT_ID  = var.azure_client_id
    } : {},
    local.vertex ? {
      GOOGLE_CLOUD_PROJECT  = var.project_id
      GOOGLE_CLOUD_LOCATION = var.vertex_location
    } : {},
  )

  # Environment variable name => Secret Manager secret id.
  server_secrets = merge(
    {
      ADMIN_API_KEY       = google_secret_manager_secret.admin_api_key.secret_id
      AORG_CLUSTER_SECRET = google_secret_manager_secret.cluster_secret.secret_id
    },
    local.need_sql ? { PG_PASSWORD = google_secret_manager_secret.db_password[0].secret_id } : {},
    local.use_orleans ? { ORLEANS_STORAGE_CONN = google_secret_manager_secret.orleans_conn[0].secret_id } : {},
    local.azure_secret ? { AZURE_CLIENT_SECRET = google_secret_manager_secret.azure_client_secret[0].secret_id } : {},
    local.sandbox_secret ? { SANDBOX_API_KEY = google_secret_manager_secret.sandbox_api_key[0].secret_id } : {},
    { for env, secret in google_secret_manager_secret.provider_key : env => secret.secret_id },
  )
}

resource "terraform_data" "checks" {
  input = var.platform

  lifecycle {
    precondition {
      condition     = local.api_mode || local.org_source != ""
      error_message = "server_mode=appliance requires org_file or org_url."
    }
    precondition {
      condition     = !local.use_orleans || local.is_vm
      error_message = "orleans_provider needs platform=compute. Cloud Run instances do not accept connections from each other, so silos cannot form a mesh."
    }
    precondition {
      condition     = !local.api_mode || !local.use_orleans
      error_message = "server_mode=api does not support Orleans clustering. Use orleans_provider=none; the control plane scales across instances through PostgreSQL."
    }
    precondition {
      condition     = var.state_store != "gcs" || local.is_run
      error_message = "state_store=gcs needs platform=cloudrun."
    }
    precondition {
      condition     = var.state_store != "gcs" || !local.api_mode
      error_message = "server_mode=api keeps the org registry in PostgreSQL. Use state_store=postgres."
    }
    precondition {
      condition     = var.state_store != "gcs" || !local.use_orleans
      error_message = "state_store=gcs is a single-writer file store and cannot back an Orleans mesh."
    }
    precondition {
      condition     = var.load_balancer || (local.is_run && var.allowed_cidr == "0.0.0.0/0")
      error_message = "load_balancer=false exposes the run.app URL to every address. It needs platform=cloudrun and allowed_cidr=0.0.0.0/0."
    }
    precondition {
      condition     = var.domain == "" || var.load_balancer
      error_message = "domain needs load_balancer=true."
    }
    precondition {
      condition     = !(local.is_run && var.cpu_architecture == "ARM64")
      error_message = "Cloud Run runs x86_64 only. Use platform=compute for ARM64."
    }
    precondition {
      condition     = !local.is_run || (local.cloudrun_memory_mib >= local.cloudrun_memory_bounds[var.cloudrun_cpu].min && local.cloudrun_memory_mib <= local.cloudrun_memory_bounds[var.cloudrun_cpu].max)
      error_message = "cloudrun_memory (${var.cloudrun_memory}) is out of range for cloudrun_cpu=${var.cloudrun_cpu} on Cloud Run Gen2 (allowed: ${local.cloudrun_memory_bounds[var.cloudrun_cpu].min}Mi to ${local.cloudrun_memory_bounds[var.cloudrun_cpu].max / 1024}Gi)."
    }
    precondition {
      condition     = var.sandbox_workspace_archive != "filestore" || local.has_files_bucket
      error_message = "sandbox_workspace_archive=filestore requires files_bucket_name."
    }
  }
}

resource "random_id" "suffix" {
  byte_length = 3
}

resource "google_project_service" "apis" {
  for_each = toset(concat(
    [
      "compute.googleapis.com",
      "secretmanager.googleapis.com",
      "storage.googleapis.com",
      "artifactregistry.googleapis.com",
      "iam.googleapis.com",
    ],
    local.is_run ? ["run.googleapis.com"] : ["logging.googleapis.com"],
    local.need_sql ? ["sqladmin.googleapis.com", "servicenetworking.googleapis.com"] : [],
    local.use_redis ? ["redis.googleapis.com", "servicenetworking.googleapis.com"] : [],
    local.vertex ? ["aiplatform.googleapis.com"] : [],
  ))
  service            = each.value
  disable_on_destroy = false
}

data "http" "org" {
  count = var.org_file == "" && !local.api_mode ? 1 : 0
  url   = var.org_url

  lifecycle {
    postcondition {
      condition     = self.status_code == 200 && length(self.response_body) > 0
      error_message = "org_url did not return a file."
    }
  }
}

# Cloud Run pulls only from Artifact Registry, Container Registry, and Docker Hub.
# A remote repository proxies ghcr.io so the published image works unchanged.
resource "google_artifact_registry_repository" "ghcr" {
  count         = local.ghcr ? 1 : 0
  location      = var.region
  repository_id = "${var.name}-ghcr"
  description   = "Pull-through cache for ghcr.io."
  format        = "DOCKER"
  mode          = "REMOTE_REPOSITORY"

  remote_repository_config {
    description = "ghcr.io"
    docker_repository {
      custom_repository {
        uri = "https://ghcr.io"
      }
    }
  }

  depends_on = [google_project_service.apis]
}

resource "google_service_account" "runtime" {
  account_id   = "${var.name}-run"
  display_name = "aorg-server runtime (${var.name})"
  depends_on   = [google_project_service.apis]
}

resource "google_project_iam_member" "runtime_vertex" {
  count      = local.vertex ? 1 : 0
  project    = var.project_id
  role       = "roles/aiplatform.user"
  member     = "serviceAccount:${google_service_account.runtime.email}"
  depends_on = [google_project_service.apis]
}
