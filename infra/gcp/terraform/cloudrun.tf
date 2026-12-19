# json_dir state in a bucket allows one writer. A normal Cloud Run rollout starts the new revision
# while the old one is still serving, so both would write the bucket. For state_store=gcs the service
# is replaced instead: the old service stops before the new one starts, at the cost of a short outage
# on every change to the service template.
resource "terraform_data" "single_writer" {
  input = local.is_run && var.state_store == "gcs" ? sha256(jsonencode({
    image       = local.image
    env         = local.server_env
    secrets     = local.server_secrets
    hash        = local.config_hash
    egress      = var.vpc_egress
    timeout     = var.lb_timeout_sec
    ingress     = var.load_balancer
    cpu         = var.cloudrun_cpu
    memory      = var.cloudrun_memory
    concurrency = var.cloudrun_concurrency
  })) : ""
}

resource "google_cloud_run_v2_service" "server" {
  count               = local.is_run ? 1 : 0
  name                = var.name
  location            = var.region
  deletion_protection = false
  ingress             = var.load_balancer ? "INGRESS_TRAFFIC_INTERNAL_LOAD_BALANCER" : "INGRESS_TRAFFIC_ALL"
  # With the load balancer, Cloud Armor is the allowlist and Cloud Run only admits traffic from it.
  invoker_iam_disabled = true

  template {
    service_account                  = google_service_account.runtime.email
    execution_environment            = "EXECUTION_ENVIRONMENT_GEN2"
    timeout                          = "${var.lb_timeout_sec}s"
    max_instance_request_concurrency = var.cloudrun_concurrency

    scaling {
      min_instance_count = var.state_store == "gcs" ? 1 : var.instance_count
      max_instance_count = var.state_store == "gcs" ? 1 : max(var.instance_count, var.max_instance_count)
    }

    vpc_access {
      network_interfaces {
        network    = google_compute_network.vpc.id
        subnetwork = google_compute_subnetwork.main.id
      }
      egress = var.vpc_egress == "all-traffic" ? "ALL_TRAFFIC" : "PRIVATE_RANGES_ONLY"
    }

    containers {
      name  = "aorg-server"
      image = local.image

      ports {
        container_port = 8080
      }

      resources {
        limits = {
          cpu    = var.cloudrun_cpu
          memory = var.cloudrun_memory
        }
        # Reminders and background delivery run between requests.
        cpu_idle          = false
        startup_cpu_boost = true
      }

      dynamic "env" {
        for_each = merge(local.server_env, { AORG_CONFIG_HASH = local.config_hash })
        content {
          name  = env.key
          value = env.value
        }
      }

      dynamic "env" {
        for_each = local.server_secrets
        content {
          name = env.key
          value_source {
            secret_key_ref {
              secret  = env.value
              version = "latest"
            }
          }
        }
      }

      volume_mounts {
        name       = "config"
        mount_path = "/config"
      }

      dynamic "volume_mounts" {
        for_each = var.state_store == "gcs" ? [1] : []
        content {
          name       = "state"
          mount_path = "/state"
        }
      }

      startup_probe {
        http_get {
          path = "/healthz"
          port = 8080
        }
        period_seconds    = 10
        timeout_seconds   = 5
        failure_threshold = 30
      }

      liveness_probe {
        http_get {
          path = "/healthz"
          port = 8080
        }
        period_seconds    = 30
        timeout_seconds   = 5
        failure_threshold = 3
      }
    }

    volumes {
      name = "config"
      gcs {
        bucket    = google_storage_bucket.config.name
        read_only = true
      }
    }

    dynamic "volumes" {
      for_each = var.state_store == "gcs" ? [1] : []
      content {
        name = "state"
        gcs {
          bucket        = google_storage_bucket.state[0].name
          read_only     = false
          mount_options = ["uid=1654", "gid=1654"]
        }
      }
    }
  }

  lifecycle {
    replace_triggered_by = [terraform_data.single_writer]
  }

  depends_on = [
    terraform_data.checks,
    google_secret_manager_secret_version.admin_api_key,
    google_secret_manager_secret_version.cluster_secret,
    google_secret_manager_secret_version.db_password,
    google_secret_manager_secret_version.azure_client_secret,
    google_secret_manager_secret_version.sandbox_api_key,
    google_secret_manager_secret_version.provider_key,
    google_secret_manager_secret_iam_member.runtime,
    google_storage_bucket_iam_member.config_reader,
    google_storage_bucket_iam_member.state_writer,
    google_storage_bucket_iam_member.files_writer,
    google_storage_bucket_object.bindings,
    google_storage_bucket_object.org,
    google_sql_user.aorg,
    google_sql_database.aorg,
    google_project_iam_member.runtime_vertex,
  ]
}
