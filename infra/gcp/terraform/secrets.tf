resource "random_password" "admin_api_key" {
  length  = 40
  special = false
}

resource "random_password" "cluster_secret" {
  length  = 40
  special = false
}

resource "google_secret_manager_secret" "admin_api_key" {
  secret_id = "${var.name}-admin-api-key"
  replication {
    auto {}
  }
  depends_on = [google_project_service.apis]
}

resource "google_secret_manager_secret_version" "admin_api_key" {
  secret      = google_secret_manager_secret.admin_api_key.id
  secret_data = random_password.admin_api_key.result
}

resource "google_secret_manager_secret" "cluster_secret" {
  secret_id = "${var.name}-cluster-secret"
  replication {
    auto {}
  }
  depends_on = [google_project_service.apis]
}

resource "google_secret_manager_secret_version" "cluster_secret" {
  secret      = google_secret_manager_secret.cluster_secret.id
  secret_data = random_password.cluster_secret.result
}

resource "google_secret_manager_secret" "db_password" {
  count     = local.need_sql ? 1 : 0
  secret_id = "${var.name}-db-password"
  replication {
    auto {}
  }
  depends_on = [google_project_service.apis]
}

resource "google_secret_manager_secret_version" "db_password" {
  count       = local.need_sql ? 1 : 0
  secret      = google_secret_manager_secret.db_password[0].id
  secret_data = random_password.db[0].result
}

resource "google_secret_manager_secret" "orleans_conn" {
  count     = local.use_orleans ? 1 : 0
  secret_id = "${var.name}-orleans-conn"
  replication {
    auto {}
  }
  depends_on = [google_project_service.apis]
}

resource "google_secret_manager_secret_version" "orleans_conn" {
  count  = local.use_orleans ? 1 : 0
  secret = google_secret_manager_secret.orleans_conn[0].id
  secret_data = (local.use_redis
    ? "${google_redis_instance.orleans[0].host}:${google_redis_instance.orleans[0].port},password=${google_redis_instance.orleans[0].auth_string},ssl=false,abortConnect=false"
  : "Host=${google_sql_database_instance.db[0].private_ip_address};Port=5432;Database=${var.db_name};Username=${var.db_user};Password=${random_password.db[0].result};SSL Mode=Require;Maximum Pool Size=${local.db_max_pool_size};Timeout=5")
}

resource "google_secret_manager_secret" "azure_client_secret" {
  count     = local.azure_secret ? 1 : 0
  secret_id = "${var.name}-azure-client-secret"
  replication {
    auto {}
  }
  depends_on = [google_project_service.apis]
}

resource "google_secret_manager_secret_version" "azure_client_secret" {
  count       = local.azure_secret ? 1 : 0
  secret      = google_secret_manager_secret.azure_client_secret[0].id
  secret_data = var.azure_client_secret
}

resource "google_secret_manager_secret" "sandbox_api_key" {
  count     = local.sandbox_secret ? 1 : 0
  secret_id = "${var.name}-sandbox-api-key"
  replication {
    auto {}
  }
  depends_on = [google_project_service.apis]
}

resource "google_secret_manager_secret_version" "sandbox_api_key" {
  count       = local.sandbox_secret ? 1 : 0
  secret      = google_secret_manager_secret.sandbox_api_key[0].id
  secret_data = var.sandbox_api_key
}

resource "google_secret_manager_secret" "provider_key" {
  for_each  = local.provider_keys
  secret_id = "${var.name}-${each.value}"
  replication {
    auto {}
  }
  depends_on = [google_project_service.apis]
}

resource "google_secret_manager_secret_version" "provider_key" {
  for_each    = local.provider_keys
  secret      = google_secret_manager_secret.provider_key[each.key].id
  secret_data = each.key == "VERTEX_API_KEY" ? var.vertex_api_key : var.bedrock_api_key
}

resource "google_secret_manager_secret_iam_member" "runtime" {
  for_each  = local.server_secrets
  secret_id = each.value
  role      = "roles/secretmanager.secretAccessor"
  member    = "serviceAccount:${google_service_account.runtime.email}"

  depends_on = [
    google_secret_manager_secret.admin_api_key,
    google_secret_manager_secret.cluster_secret,
    google_secret_manager_secret.db_password,
    google_secret_manager_secret.orleans_conn,
    google_secret_manager_secret.azure_client_secret,
    google_secret_manager_secret.sandbox_api_key,
    google_secret_manager_secret.provider_key,
  ]
}
