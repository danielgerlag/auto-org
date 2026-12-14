resource "random_password" "db" {
  count   = local.need_sql ? 1 : 0
  length  = 32
  special = false
}

resource "google_sql_database_instance" "db" {
  count               = local.need_sql ? 1 : 0
  name                = "${var.name}-pg-${random_id.suffix.hex}"
  region              = var.region
  database_version    = "POSTGRES_16"
  deletion_protection = var.db_deletion_protection

  settings {
    edition           = "ENTERPRISE"
    tier              = var.db_tier
    availability_type = "ZONAL"
    disk_type         = "PD_SSD"
    disk_size         = 10
    user_labels       = local.labels

    ip_configuration {
      ipv4_enabled    = false
      private_network = google_compute_network.vpc.id
      ssl_mode        = "ENCRYPTED_ONLY"
    }

    backup_configuration {
      enabled = false
    }
  }

  depends_on = [google_service_networking_connection.services]
}

resource "google_sql_database" "aorg" {
  count    = local.need_sql ? 1 : 0
  name     = var.db_name
  instance = google_sql_database_instance.db[0].name
}

resource "google_sql_user" "aorg" {
  count    = local.need_sql ? 1 : 0
  name     = var.db_user
  instance = google_sql_database_instance.db[0].name
  password = random_password.db[0].result

  # The server's tables belong to this role, so PostgreSQL refuses to drop it while the database
  # exists. Deleting the instance removes it.
  deletion_policy = "ABANDON"
}

resource "google_redis_instance" "orleans" {
  count              = local.use_redis ? 1 : 0
  name               = "${var.name}-redis-${random_id.suffix.hex}"
  region             = var.region
  tier               = var.redis_tier
  memory_size_gb     = var.redis_memory_size_gb
  redis_version      = "REDIS_7_2"
  authorized_network = google_compute_network.vpc.id
  connect_mode       = "PRIVATE_SERVICE_ACCESS"
  auth_enabled       = true
  redis_configs = {
    maxmemory-policy = "noeviction"
  }

  depends_on = [google_service_networking_connection.services]
}
