resource "google_compute_global_address" "lb" {
  count      = var.load_balancer ? 1 : 0
  name       = "${var.name}-lb"
  depends_on = [google_project_service.apis]
}

# Equivalent of the AWS AllowedCidr security group rule: admit allowed_cidr, deny everything else.
resource "google_compute_security_policy" "allowlist" {
  count = var.load_balancer ? 1 : 0
  name  = "${var.name}-allowlist"

  rule {
    action      = "allow"
    priority    = 1000
    description = "allowed_cidr"
    match {
      versioned_expr = "SRC_IPS_V1"
      config {
        src_ip_ranges = [var.allowed_cidr]
      }
    }
  }

  rule {
    action      = "deny(403)"
    priority    = 2147483647
    description = "Default deny"
    match {
      versioned_expr = "SRC_IPS_V1"
      config {
        src_ip_ranges = ["*"]
      }
    }
  }

  depends_on = [google_project_service.apis]
}

resource "google_compute_region_network_endpoint_group" "run" {
  count                 = var.load_balancer && local.is_run ? 1 : 0
  name                  = "${var.name}-run-neg"
  region                = var.region
  network_endpoint_type = "SERVERLESS"

  cloud_run {
    # Reference the service name directly rather than google_cloud_run_v2_service.server[0].name
    # so create_before_destroy on the NEG/backend service does not propagate to the Cloud Run
    # service (which must destroy-before-create when state_store = "gcs" enforces a single writer).
    service = var.name
  }

  lifecycle {
    create_before_destroy = true
  }

  depends_on = [google_project_service.apis]
}

resource "google_compute_backend_service" "server" {
  count                 = var.load_balancer ? 1 : 0
  name                  = "${var.name}-backend-${var.platform}"
  load_balancing_scheme = "EXTERNAL_MANAGED"
  protocol              = "HTTP"
  security_policy       = google_compute_security_policy.allowlist[0].id
  # Serverless backends take the timeout from Cloud Run.
  timeout_sec   = local.is_vm ? var.lb_timeout_sec : null
  port_name     = local.is_vm ? "http" : null
  health_checks = local.is_vm ? [google_compute_health_check.server[0].id] : null

  dynamic "backend" {
    for_each = local.is_run ? [1] : []
    content {
      group = google_compute_region_network_endpoint_group.run[0].id
    }
  }

  dynamic "backend" {
    for_each = local.is_vm ? [1] : []
    content {
      group           = google_compute_region_instance_group_manager.server[0].instance_group
      balancing_mode  = "UTILIZATION"
      capacity_scaler = 1.0
    }
  }

  lifecycle {
    create_before_destroy = true
  }
}

resource "google_compute_url_map" "server" {
  count           = var.load_balancer ? 1 : 0
  name            = "${var.name}-urlmap"
  default_service = google_compute_backend_service.server[0].id
  # Wait for Cloud Run provisioning before cutting over the URL map on compute -> cloudrun
  # without propagating create_before_destroy to google_cloud_run_v2_service.server.
  depends_on = [google_cloud_run_v2_service.server]
}

resource "google_compute_url_map" "redirect" {
  count = local.use_https ? 1 : 0
  name  = "${var.name}-redirect"

  default_url_redirect {
    https_redirect         = true
    redirect_response_code = "MOVED_PERMANENTLY_DEFAULT"
    strip_query            = false
  }
}

resource "google_compute_target_http_proxy" "server" {
  count   = var.load_balancer ? 1 : 0
  name    = "${var.name}-http"
  url_map = local.use_https ? google_compute_url_map.redirect[0].id : google_compute_url_map.server[0].id
}

resource "google_compute_global_forwarding_rule" "http" {
  count                 = var.load_balancer ? 1 : 0
  name                  = "${var.name}-http"
  load_balancing_scheme = "EXTERNAL_MANAGED"
  ip_address            = google_compute_global_address.lb[0].id
  port_range            = "80"
  target                = google_compute_target_http_proxy.server[0].id
}

resource "google_compute_managed_ssl_certificate" "server" {
  count = local.use_https ? 1 : 0
  name  = "${var.name}-cert-${substr(sha1(var.domain), 0, 8)}"

  managed {
    domains = [var.domain]
  }

  lifecycle {
    create_before_destroy = true
  }
}

resource "google_compute_target_https_proxy" "server" {
  count            = local.use_https ? 1 : 0
  name             = "${var.name}-https"
  url_map          = google_compute_url_map.server[0].id
  ssl_certificates = [google_compute_managed_ssl_certificate.server[0].id]
}

resource "google_compute_global_forwarding_rule" "https" {
  count                 = local.use_https ? 1 : 0
  name                  = "${var.name}-https"
  load_balancing_scheme = "EXTERNAL_MANAGED"
  ip_address            = google_compute_global_address.lb[0].id
  port_range            = "443"
  target                = google_compute_target_https_proxy.server[0].id
}
