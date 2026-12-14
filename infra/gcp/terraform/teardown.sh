#!/usr/bin/env bash
# Destroy the Terraform stack in this directory (current workspace), then list anything in the
# project that still carries the stack's project label. Pass the same -var or -var-file arguments
# that created the stack. PROJECT (default: the gcloud core/project setting), LABEL (default
# auto-org), and REGION (default us-central1) select what the check lists.
#
#   PROJECT=my-project infra/gcp/terraform/teardown.sh -var-file=prod.tfvars
#
# Cloud Run releases the subnet addresses it used for Direct VPC egress one to two hours after the
# service is deleted, and the subnet cannot be deleted before then. When destroy fails, the script
# waits RETRY_WAIT seconds (default 600) and tries again, up to DESTROY_ATTEMPTS times (default 12).
#
# The project, its enabled APIs, and the Terraform state backend are left in place.
set -euo pipefail

DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
attempts="${DESTROY_ATTEMPTS:-12}"
for ((i = 1; ; i++)); do
  if terraform -chdir="$DIR" destroy -auto-approve -input=false "$@"; then
    break
  fi
  if ((i >= attempts)); then
    echo "terraform destroy failed after $i attempts" >&2
    exit 1
  fi
  echo "terraform destroy failed (attempt $i of $attempts); retrying in ${RETRY_WAIT:-600}s" >&2
  sleep "${RETRY_WAIT:-600}"
done

project="${PROJECT:-$(gcloud config get-value core/project 2>/dev/null || true)}"
label="${LABEL:-auto-org}"
if [[ -z "$project" ]] || ! command -v gcloud >/dev/null 2>&1; then
  exit 0
fi
echo "Resources in $project still labeled project=$label:"
g() { gcloud --project "$project" --quiet "$@" 2>/dev/null || true; }
filter="labels.project=$label"
{
  g run services list --filter "metadata.labels.project=$label" --format 'value(metadata.name)' | sed 's/^/  run service: /'
  g sql instances list --filter "settings.userLabels.project=$label" --format 'value(name)' | sed 's/^/  sql instance: /'
  g redis instances list --region "${REGION:-us-central1}" --filter "$filter" --format 'value(name)' | sed 's/^/  redis instance: /'
  g compute instances list --filter "$filter" --format 'value(name)' | sed 's/^/  vm: /'
  g compute addresses list --filter "$filter" --format 'value(name)' | sed 's/^/  address: /'
  g compute forwarding-rules list --filter "$filter" --format 'value(name)' | sed 's/^/  forwarding rule: /'
  g storage buckets list --filter "$filter" --format 'value(name)' | sed 's/^/  bucket: /'
  g secrets list --filter "$filter" --format 'value(name)' | sed 's/^/  secret: /'
  g artifacts repositories list --filter "$filter" --format 'value(name)' | sed 's/^/  repository: /'
} | grep . || echo "  none"
