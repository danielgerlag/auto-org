resource "google_compute_network" "vpc" {
  name                    = "${var.name}-vpc"
  auto_create_subnetworks = false
  depends_on              = [google_project_service.apis]
}

resource "google_compute_subnetwork" "main" {
  name                     = "${var.name}-subnet"
  region                   = var.region
  network                  = google_compute_network.vpc.id
  ip_cidr_range            = var.subnet_cidr
  private_ip_google_access = true
}

# Private services access: Cloud SQL and Memorystore get addresses from this range, with no public IP.
resource "google_compute_global_address" "services" {
  count         = local.need_sql || local.use_redis ? 1 : 0
  name          = "${var.name}-services"
  purpose       = "VPC_PEERING"
  address_type  = "INTERNAL"
  prefix_length = 20
  network       = google_compute_network.vpc.id
}

resource "google_service_networking_connection" "services" {
  count                   = local.need_sql || local.use_redis ? 1 : 0
  network                 = google_compute_network.vpc.id
  service                 = "servicenetworking.googleapis.com"
  reserved_peering_ranges = [google_compute_global_address.services[0].name]
  # Cloud SQL holds the peering for a while after the instance is deleted. ABANDON lets
  # destroy finish; deleting the network removes the peering.
  deletion_policy = "ABANDON"
}

resource "google_compute_router" "nat" {
  count   = local.use_nat ? 1 : 0
  name    = "${var.name}-router"
  region  = var.region
  network = google_compute_network.vpc.id
}

resource "google_compute_router_nat" "nat" {
  count                              = local.use_nat ? 1 : 0
  name                               = "${var.name}-nat"
  router                             = google_compute_router.nat[0].name
  region                             = var.region
  nat_ip_allocate_option             = "AUTO_ONLY"
  source_subnetwork_ip_ranges_to_nat = "ALL_SUBNETWORKS_ALL_IP_RANGES"
}

resource "google_compute_firewall" "health_checks" {
  count         = local.is_vm ? 1 : 0
  name          = "${var.name}-allow-health-checks"
  network       = google_compute_network.vpc.id
  direction     = "INGRESS"
  source_ranges = ["35.191.0.0/16", "130.211.0.0/22"]
  target_tags   = ["${var.name}-server"]

  allow {
    protocol = "tcp"
    ports    = ["8080"]
  }
}

resource "google_compute_firewall" "mesh" {
  count       = local.is_vm ? 1 : 0
  name        = "${var.name}-allow-mesh"
  network     = google_compute_network.vpc.id
  direction   = "INGRESS"
  source_tags = ["${var.name}-server"]
  target_tags = ["${var.name}-server"]

  allow {
    protocol = "tcp"
    ports    = ["8080", "8081", "11111", "30000"]
  }
}
