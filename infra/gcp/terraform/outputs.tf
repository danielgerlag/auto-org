output "app_url" {
  description = "URL clients use. The load balancer address, the https:// domain, or the run.app URL."
  value = (var.load_balancer
    ? (local.use_https ? "https://${var.domain}" : "http://${google_compute_global_address.lb[0].address}")
  : google_cloud_run_v2_service.server[0].uri)
}

output "mission_url" {
  description = "Mission Control UI URL."
  value = "${var.load_balancer
    ? (local.use_https ? "https://${var.domain}" : "http://${google_compute_global_address.lb[0].address}")
  : google_cloud_run_v2_service.server[0].uri}/mission"
}

output "run_url" {
  description = "Cloud Run service URL. With load_balancer=true it admits only load balancer traffic."
  value       = local.is_run ? google_cloud_run_v2_service.server[0].uri : null
}

output "load_balancer_ip" {
  description = "Global address of the load balancer. Point the domain's A record here."
  value       = var.load_balancer ? google_compute_global_address.lb[0].address : null
}

output "allowed_cidr" {
  description = "CIDR that Cloud Armor admits."
  value       = var.allowed_cidr
}

output "admin_api_key_secret" {
  description = "Secret Manager secret that holds admin_api_key."
  value       = google_secret_manager_secret.admin_api_key.secret_id
}

output "platform" {
  value = var.platform
}

output "image" {
  description = "Image the service or VMs run."
  value       = local.image
}

output "config_bucket" {
  value = google_storage_bucket.config.name
}

output "state_bucket" {
  value = var.state_store == "gcs" ? google_storage_bucket.state[0].name : null
}

output "db_instance" {
  value = local.need_sql ? google_sql_database_instance.db[0].name : null
}

output "redis_instance" {
  value = local.use_redis ? google_redis_instance.orleans[0].name : null
}

output "instance_group" {
  value = local.is_vm ? google_compute_region_instance_group_manager.server[0].name : null
}

output "certificate" {
  description = "Managed certificate name. Provisioning finishes after DNS points at load_balancer_ip."
  value       = local.use_https ? google_compute_managed_ssl_certificate.server[0].name : null
}
