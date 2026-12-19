# The org and the bindings file. Cloud Run mounts this bucket at /config.
# The VMs download the same objects at boot.
resource "google_storage_bucket" "config" {
  name                        = "${var.name}-config-${random_id.suffix.hex}"
  location                    = var.region
  uniform_bucket_level_access = true
  public_access_prevention    = "enforced"
  force_destroy               = true
  depends_on                  = [google_project_service.apis]
}

resource "google_storage_bucket_object" "bindings" {
  bucket       = google_storage_bucket.config.name
  name         = "aorg.toml"
  content      = local.bindings
  content_type = "text/plain"
}

resource "google_storage_bucket_object" "org" {
  count        = local.api_mode ? 0 : 1
  bucket       = google_storage_bucket.config.name
  name         = local.org_object
  content      = local.org_content
  content_type = local.org_bundle ? "application/json" : "text/plain"

  lifecycle {
    create_before_destroy = true
    ignore_changes        = [content]
  }
}

resource "google_storage_bucket_iam_member" "config_reader" {
  bucket = google_storage_bucket.config.name
  role   = "roles/storage.objectViewer"
  member = "serviceAccount:${google_service_account.runtime.email}"
}

resource "google_storage_bucket" "state" {
  count                       = var.state_store == "gcs" ? 1 : 0
  name                        = "${var.name}-state-${random_id.suffix.hex}"
  location                    = var.region
  uniform_bucket_level_access = true
  public_access_prevention    = "enforced"
  force_destroy               = true
  depends_on                  = [google_project_service.apis]
}

resource "google_storage_bucket_iam_member" "state_writer" {
  count  = var.state_store == "gcs" ? 1 : 0
  bucket = google_storage_bucket.state[0].name
  role   = "roles/storage.objectAdmin"
  member = "serviceAccount:${google_service_account.runtime.email}"
}

resource "google_storage_bucket_iam_member" "files_writer" {
  count  = local.has_files_bucket ? 1 : 0
  bucket = var.files_bucket_name
  role   = "roles/storage.objectAdmin"
  member = "serviceAccount:${google_service_account.runtime.email}"
}
