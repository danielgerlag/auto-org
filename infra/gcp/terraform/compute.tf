locals {
  arm          = var.cpu_architecture == "ARM64"
  machine_type = var.machine_type != "" ? var.machine_type : (local.arm ? "t2a-standard-1" : "e2-small")
  # Secret versions are part of the hash so that rotating a secret rolls the VMs and the Cloud Run revision.
  secret_versions = join(",", concat(
    [
      google_secret_manager_secret_version.admin_api_key.name,
      google_secret_manager_secret_version.cluster_secret.name,
    ],
    google_secret_manager_secret_version.db_password[*].name,
    google_secret_manager_secret_version.orleans_conn[*].name,
    google_secret_manager_secret_version.azure_client_secret[*].name,
    google_secret_manager_secret_version.sandbox_api_key[*].name,
    [for version in google_secret_manager_secret_version.provider_key : version.name],
  ))
  config_hash = sha256(join("\n", [local.bindings, local.org_hash, local.secret_versions]))

  vm_env     = join("\n", [for k, v in merge(local.server_env, { AORG_CONFIG_HASH = local.config_hash }) : "${k}=${v}"])
  vm_secrets = join("\n", [for k, v in local.server_secrets : "${k}=${v}"])
}

data "google_compute_image" "cos" {
  count   = local.is_vm ? 1 : 0
  family  = local.arm ? "cos-arm64-stable" : "cos-stable"
  project = "cos-cloud"
}

resource "google_project_iam_member" "runtime_logs" {
  for_each = local.is_vm ? toset(["roles/logging.logWriter", "roles/monitoring.metricWriter"]) : toset([])
  project  = var.project_id
  role     = each.value
  member   = "serviceAccount:${google_service_account.runtime.email}"
}

resource "google_artifact_registry_repository_iam_member" "runtime_pull" {
  count      = local.is_vm && local.ghcr ? 1 : 0
  location   = var.region
  repository = google_artifact_registry_repository.ghcr[0].name
  role       = "roles/artifactregistry.reader"
  member     = "serviceAccount:${google_service_account.runtime.email}"
}

resource "google_compute_instance_template" "server" {
  count        = local.is_vm ? 1 : 0
  name_prefix  = "${var.name}-"
  machine_type = local.machine_type
  tags         = ["${var.name}-server"]

  disk {
    source_image = data.google_compute_image.cos[0].self_link
    boot         = true
    auto_delete  = true
    disk_size_gb = 20
    disk_type    = "pd-balanced"
  }

  # No access_config: the VMs have no public address. Egress goes through Cloud NAT.
  network_interface {
    subnetwork = google_compute_subnetwork.main.id
  }

  service_account {
    email  = google_service_account.runtime.email
    scopes = ["cloud-platform"]
  }

  shielded_instance_config {
    enable_secure_boot          = !local.arm
    enable_vtpm                 = true
    enable_integrity_monitoring = true
  }

  metadata = {
    user-data              = file("${path.module}/templates/cloud-init.yaml")
    aorg-start             = file("${path.module}/templates/start.sh")
    aorg-orleans-schema    = var.orleans_provider == "postgres" ? file("${path.module}/templates/orleans-postgres-schema.sh") : ""
    aorg-project           = var.project_id
    aorg-bucket            = google_storage_bucket.config.name
    aorg-image             = local.image
    aorg-org-object        = local.api_mode ? "" : local.org_object
    aorg-env               = local.vm_env
    aorg-secrets           = local.vm_secrets
    google-logging-enabled = "true"
    enable-oslogin         = "TRUE"
  }

  lifecycle {
    create_before_destroy = true
  }

  depends_on = [
    terraform_data.checks,
    google_secret_manager_secret_version.admin_api_key,
    google_secret_manager_secret_version.cluster_secret,
    google_secret_manager_secret_version.db_password,
    google_secret_manager_secret_version.orleans_conn,
    google_secret_manager_secret_version.azure_client_secret,
    google_secret_manager_secret_version.sandbox_api_key,
    google_secret_manager_secret_version.provider_key,
    google_secret_manager_secret_iam_member.runtime,
    google_storage_bucket_iam_member.config_reader,
    google_storage_bucket_iam_member.files_writer,
    google_storage_bucket_object.bindings,
    google_storage_bucket_object.org,
    google_sql_user.aorg,
    google_sql_database.aorg,
    google_compute_router_nat.nat,
    google_project_iam_member.runtime_logs,
    google_project_iam_member.runtime_vertex,
    google_artifact_registry_repository_iam_member.runtime_pull,
  ]
}

resource "google_compute_health_check" "server" {
  count               = local.is_vm ? 1 : 0
  name                = "${var.name}-healthz"
  check_interval_sec  = 10
  timeout_sec         = 5
  healthy_threshold   = 2
  unhealthy_threshold = 3

  http_health_check {
    port         = 8080
    request_path = "/healthz"
  }

  lifecycle {
    create_before_destroy = true
  }
}

resource "google_compute_region_instance_group_manager" "server" {
  count              = local.is_vm ? 1 : 0
  name               = length(var.zones) > 0 ? "${var.name}-mig-${substr(sha1(jsonencode(sort(var.zones))), 0, 8)}" : "${var.name}-mig"
  region             = var.region
  base_instance_name = var.name
  target_size        = var.instance_count
  wait_for_instances = false

  distribution_policy_zones = length(var.zones) > 0 ? var.zones : null

  version {
    instance_template = google_compute_instance_template.server[0].id
  }

  named_port {
    name = "http"
    port = 8080
  }

  auto_healing_policies {
    health_check      = google_compute_health_check.server[0].id
    initial_delay_sec = 300
  }

  update_policy {
    type                  = "PROACTIVE"
    minimal_action        = "REPLACE"
    max_surge_fixed       = 4
    max_unavailable_fixed = 0
  }

  lifecycle {
    create_before_destroy = true
  }
}
