variable "project_id" {
  type        = string
  description = "Google Cloud project that holds every resource."
}

variable "region" {
  type        = string
  default     = "us-central1"
  description = "Region for Cloud Run, the VMs, Cloud SQL, Memorystore, and the subnet."
}

variable "name" {
  type        = string
  default     = "auto-org"
  description = "Prefix for resource names. Lowercase letters, digits, and hyphens."

  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{0,18}[a-z0-9]$", var.name))
    error_message = "name must be 2 to 20 characters: a lowercase letter first, then lowercase letters, digits, or hyphens, and no trailing hyphen."
  }
}

variable "project_label" {
  type        = string
  default     = "auto-org"
  description = "Value of the project label on every resource that takes labels."
}

variable "labels" {
  type        = map(string)
  default     = {}
  description = "Extra labels merged over project=<project_label>."
}

variable "platform" {
  type        = string
  default     = "cloudrun"
  description = "cloudrun runs one Cloud Run service. compute runs a regional managed instance group of Container-Optimized OS VMs, which Orleans clustering needs."

  validation {
    condition     = contains(["cloudrun", "compute"], var.platform)
    error_message = "platform must be cloudrun or compute."
  }
}

variable "image" {
  type        = string
  default     = "ghcr.io/danielgerlag/aorg-server:latest"
  description = "aorg-server image. A ghcr.io image is pulled through an Artifact Registry remote repository, because Cloud Run cannot pull from ghcr.io."
}

variable "server_mode" {
  type        = string
  default     = ""
  description = "Optional mode override: appliance or api. Empty defaults to api when org_file and org_url are empty, or appliance when an org is supplied."

  validation {
    condition     = contains(["", "appliance", "api"], var.server_mode)
    error_message = "server_mode must be empty, appliance, or api."
  }
}

variable "state_store" {
  type        = string
  default     = "postgres"
  description = "postgres keeps actors in Cloud SQL. gcs keeps json_dir state in a Cloud Storage bucket mounted into one Cloud Run instance."

  validation {
    condition     = contains(["postgres", "gcs"], var.state_store)
    error_message = "state_store must be postgres or gcs."
  }
}

variable "org_file" {
  type        = string
  default     = ""
  description = "Optional local .aorg file or .orgir.json bundle to run in appliance mode."
}

variable "org_url" {
  type        = string
  default     = ""
  description = "Optional HTTPS URL of a .aorg file or .orgir.json bundle, read at apply time when org_file is empty. Leave both empty to run api mode."
}

variable "org_hash" {
  type        = string
  default     = ""
  description = "Optional canonical content hash for org_file, set by aorg deploy gcp so unchanged .aorg rebuilds keep the same object name and config hash. Empty hashes org_content directly."

  validation {
    condition     = var.org_hash == "" || can(regex("^[0-9a-f]{64}$", var.org_hash))
    error_message = "org_hash must be empty or a 64-character lowercase hex SHA-256 digest."
  }
}

variable "proof_policy" {
  type        = string
  default     = ""
  description = "Optional AORG_PROOF_POLICY override (dev or strict_formal). Empty uses server defaults."

  validation {
    condition     = contains(["", "dev", "strict_formal"], var.proof_policy)
    error_message = "proof_policy must be empty, dev, or strict_formal."
  }
}

variable "model_provider" {
  type        = string
  default     = "none"
  description = "none, foundry, or vertex. foundry writes [foundry] bindings and injects FOUNDRY_ENDPOINT and Azure client credentials. vertex writes [vertex] bindings, enables Vertex AI, grants the runtime service account roles/aiplatform.user, and sets GOOGLE_CLOUD_PROJECT and GOOGLE_CLOUD_LOCATION."

  validation {
    condition     = contains(["none", "foundry", "vertex"], var.model_provider)
    error_message = "model_provider must be none, foundry, or vertex."
  }
}

variable "model_id" {
  type        = string
  default     = ""
  description = "Model id written for every tier name the shipped examples use. Empty uses gpt-5.4-mini for foundry and gemini-3.5-flash for vertex."
}

variable "vertex_location" {
  type        = string
  default     = "global"
  description = "Vertex AI location written to [vertex] and GOOGLE_CLOUD_LOCATION when model_provider is vertex (default global, or a region such as us-central1)."
}

variable "mock_tools" {
  type        = bool
  default     = false
  description = "Set true to enable AORG_MOCK_TOOLS=true for testing specs that declare tools without live bindings."
}

variable "foundry_endpoint" {
  type        = string
  default     = ""
  description = "Foundry resource endpoint when model_provider is foundry."
}

variable "azure_tenant_id" {
  type        = string
  default     = ""
  description = "AZURE_TENANT_ID for DefaultAzureCredential when model_provider is foundry."
}

variable "azure_client_id" {
  type        = string
  default     = ""
  description = "AZURE_CLIENT_ID for DefaultAzureCredential when model_provider is foundry."
}

variable "azure_client_secret" {
  type        = string
  default     = ""
  sensitive   = true
  description = "AZURE_CLIENT_SECRET, stored in Secret Manager as <name>-azure-client-secret. Empty skips that secret."
}

variable "vertex_api_key" {
  type        = string
  default     = ""
  sensitive   = true
  description = "Vertex AI API key (express mode), stored in Secret Manager as <name>-vertex-api-key and set as VERTEX_API_KEY. Empty skips it, and Vertex AI uses the runtime service account."
}

variable "bedrock_api_key" {
  type        = string
  default     = ""
  sensitive   = true
  description = "Amazon Bedrock API key, stored in Secret Manager as <name>-bedrock-api-key and set as AWS_BEARER_TOKEN_BEDROCK. Empty skips it."
}

variable "instance_count" {
  type        = number
  default     = 1
  description = "Cloud Run minimum instances, or the VM count on compute."

  validation {
    condition     = var.instance_count >= 1 && var.instance_count <= 20
    error_message = "instance_count must be between 1 and 20."
  }
}

variable "max_instance_count" {
  type        = number
  default     = 1
  description = "Cloud Run maximum instances. Ignored on compute. Keep 1 for non-clustered appliance mode; state_store=gcs always uses 1."
}

variable "cloudrun_cpu" {
  type        = string
  default     = "1"
  description = "Cloud Run container vCPU limit (cloudrun only). Always-allocated CPU supports 1, 2, 4, 6, or 8."

  validation {
    condition     = contains(["1", "2", "4", "6", "8"], var.cloudrun_cpu)
    error_message = "cloudrun_cpu must be 1, 2, 4, 6, or 8."
  }
}

variable "cloudrun_memory" {
  type        = string
  default     = "1Gi"
  description = "Cloud Run container memory limit (cloudrun only), such as 512Mi, 1Gi, 2Gi, 4Gi, or 8Gi."

  validation {
    condition     = can(regex("^[1-9][0-9]*(Mi|Gi)$", var.cloudrun_memory))
    error_message = "cloudrun_memory must be a positive Kubernetes quantity such as 512Mi, 1Gi, or 4Gi."
  }
}

variable "cloudrun_concurrency" {
  type        = number
  default     = 250
  description = "Cloud Run max_instance_request_concurrency (cloudrun only), from 1 to 1000."

  validation {
    condition     = var.cloudrun_concurrency >= 1 && var.cloudrun_concurrency <= 1000 && floor(var.cloudrun_concurrency) == var.cloudrun_concurrency
    error_message = "cloudrun_concurrency must be an integer between 1 and 1000."
  }
}

variable "orleans_provider" {
  type        = string
  default     = "none"
  description = "none, postgres, or redis. postgres and redis run the VMs as one Orleans silo mesh (AORG_CLUSTER=orleans) and need platform=compute."

  validation {
    condition     = contains(["none", "postgres", "redis"], var.orleans_provider)
    error_message = "orleans_provider must be none, postgres, or redis."
  }
}

variable "redis_memory_size_gb" {
  type        = number
  default     = 1
  description = "Memorystore for Redis capacity when orleans_provider is redis."
}

variable "redis_tier" {
  type        = string
  default     = "BASIC"
  description = "Memorystore tier. BASIC is one node. STANDARD_HA adds a replica with automatic failover."

  validation {
    condition     = contains(["BASIC", "STANDARD_HA"], var.redis_tier)
    error_message = "redis_tier must be BASIC or STANDARD_HA."
  }
}

variable "allowed_cidr" {
  type        = string
  description = "IPv4 CIDR that Cloud Armor admits at the load balancer. Required. With load_balancer=false it must be 0.0.0.0/0."

  validation {
    condition     = can(cidrhost(var.allowed_cidr, 0)) && can(regex("^[0-9.]+/[0-9]+$", var.allowed_cidr))
    error_message = "allowed_cidr must be an IPv4 CIDR such as 203.0.113.4/32."
  }
}

variable "load_balancer" {
  type        = bool
  default     = true
  description = "Put a global external Application Load Balancer with a Cloud Armor allowlist in front. false exposes the Cloud Run run.app URL directly and needs allowed_cidr=0.0.0.0/0."
}

variable "domain" {
  type        = string
  default     = ""
  description = "DNS name for a Google-managed certificate and an HTTPS listener on 443. Point an A record at the load_balancer_ip output. Empty serves HTTP on 80."
}

variable "lb_timeout_sec" {
  type        = number
  default     = 3600
  description = "Request timeout for Cloud Run and the VM backend service. 3600 keeps a quiet /api/stream open."
}

variable "vpc_egress" {
  type        = string
  default     = "private-ranges-only"
  description = "Cloud Run Direct VPC egress. private-ranges-only sends only private addresses into the VPC. all-traffic sends everything through the VPC and adds Cloud NAT. compute always uses Cloud NAT."

  validation {
    condition     = contains(["private-ranges-only", "all-traffic"], var.vpc_egress)
    error_message = "vpc_egress must be private-ranges-only or all-traffic."
  }
}

variable "subnet_cidr" {
  type        = string
  default     = "10.42.0.0/20"
  description = "Primary range of the subnet that Cloud Run egress and the VMs use."
}

variable "db_tier" {
  type        = string
  default     = "db-g1-small"
  description = "Cloud SQL machine tier (Enterprise edition). Size with db_max_pool_size and instance_count; db-f1-micro (25 max_connections) is for light trials only."
}

variable "db_max_pool_size" {
  type        = number
  default     = 0
  description = "Max PostgreSQL pool size per instance (AORG_PG_MAX_POOL_SIZE). 0 sizes the pool to db_tier (12 for db-f1-micro, 20 for db-g1-small, 24 for larger tiers)."

  validation {
    condition     = floor(var.db_max_pool_size) == var.db_max_pool_size && (var.db_max_pool_size == 0 || (var.db_max_pool_size >= 4 && var.db_max_pool_size <= 200))
    error_message = "db_max_pool_size must be 0 (auto) or an integer between 4 and 200."
  }
}

variable "db_name" {
  type        = string
  default     = "aorg"
  description = "PostgreSQL database name, injected as PG_DATABASE."
}

variable "db_user" {
  type        = string
  default     = "aorgadmin"
  description = "PostgreSQL user, injected as PG_USER. The generated password has no punctuation."
}

variable "db_deletion_protection" {
  type        = bool
  default     = false
  description = "Cloud SQL deletion protection. false deletes the database on destroy."
}

variable "cpu_architecture" {
  type        = string
  default     = "X86_64"
  description = "compute only. ARM64 uses Container-Optimized OS for arm64 on Tau T2A by default. Cloud Run runs x86_64 only."

  validation {
    condition     = contains(["X86_64", "ARM64"], var.cpu_architecture)
    error_message = "cpu_architecture must be X86_64 or ARM64."
  }
}

variable "machine_type" {
  type        = string
  default     = ""
  description = "compute only. Empty uses e2-small, or t2a-standard-1 for ARM64."
}

variable "zones" {
  type        = list(string)
  default     = []
  description = "compute only. Zones for the managed instance group. Empty lets the group use the region's zones. Tau T2A exists in only some zones."
}

variable "enable_admin_port" {
  type        = bool
  default     = false
  description = "Set AORG_ADMIN_PORT=8081. The load balancer stays on 8080."
}

variable "files_bucket_name" {
  type        = string
  default     = ""
  description = "Optional Cloud Storage bucket for [files] (backend = \"gcs\"), such as cross-node sandbox workspace archives. Grants the runtime service account roles/storage.objectAdmin on the bucket."

  validation {
    condition     = var.files_bucket_name == "" || can(regex("^[a-z0-9][a-z0-9._-]{1,61}[a-z0-9]$", var.files_bucket_name))
    error_message = "files_bucket_name must be empty or a valid Cloud Storage bucket name (3 to 63 lowercase letters, digits, dots, underscores, or hyphens)."
  }
}

variable "sandbox_backend" {
  type        = string
  default     = "none"
  description = "Optional agent sandbox backend (none, e2b, daytona, k8s_agent_sandbox, or local_dir). When set, generates [threads] and [sandboxes] in aorg.toml."

  validation {
    condition     = contains(["none", "e2b", "daytona", "k8s_agent_sandbox", "local_dir"], var.sandbox_backend)
    error_message = "sandbox_backend must be none, e2b, daytona, k8s_agent_sandbox, or local_dir."
  }
}

variable "sandbox_api_url" {
  type        = string
  default     = ""
  description = "Optional sandbox API endpoint (api_url for e2b/daytona, api_endpoint for k8s_agent_sandbox)."

  validation {
    condition     = var.sandbox_api_url == "" || can(regex("^https?://[^\\s'\"\\\\]+$", var.sandbox_api_url))
    error_message = "sandbox_api_url must be empty or an http(s):// URL without whitespace or quotes."
  }
}

variable "sandbox_api_key" {
  type        = string
  default     = ""
  sensitive   = true
  description = "Optional sandbox API key or Kubernetes bearer token. Stored in Secret Manager as <name>-sandbox-api-key and injected as SANDBOX_API_KEY."
}

variable "sandbox_workspace_archive" {
  type        = string
  default     = "none"
  description = "Workspace archive mode for [sandboxes] (none or filestore). Setting filestore requires files_bucket_name so archives persist in Cloud Storage."

  validation {
    condition     = contains(["none", "filestore"], var.sandbox_workspace_archive)
    error_message = "sandbox_workspace_archive must be none or filestore."
  }
}

variable "sandbox_k8s_namespace" {
  type        = string
  default     = ""
  description = "Optional Kubernetes namespace for k8s_agent_sandbox."

  validation {
    condition     = can(regex("^[a-z0-9-]*$", var.sandbox_k8s_namespace))
    error_message = "sandbox_k8s_namespace must contain only lowercase letters, digits, and hyphens."
  }
}

variable "sandbox_k8s_template" {
  type        = string
  default     = ""
  description = "Optional SandboxTemplate name for k8s_agent_sandbox."

  validation {
    condition     = can(regex("^[a-z0-9.-]*$", var.sandbox_k8s_template))
    error_message = "sandbox_k8s_template must contain only lowercase letters, digits, dots, and hyphens."
  }
}
