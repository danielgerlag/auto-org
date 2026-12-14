#!/usr/bin/env bash
# Delete what infra/gcp/cloudrun/deploy.sh created: the Cloud Run service, the admin API key secret,
# the config and state buckets (with their objects), the runtime service account, and the
# Artifact Registry remote repository. Set KEEP_REPOSITORY=1 to keep the repository.
#
#   PROJECT=my-project infra/gcp/cloudrun/teardown.sh
set -euo pipefail

PROJECT="${PROJECT:-$(gcloud config get-value core/project 2>/dev/null || true)}"
REGION="${REGION:-us-central1}"
SERVICE="${SERVICE:-aorg}"
if [[ -z "$PROJECT" ]]; then
  echo "Set PROJECT or run: gcloud config set project <id>" >&2
  exit 1
fi
g() { gcloud --project "$PROJECT" --quiet "$@"; }

g run services delete "$SERVICE" --region "$REGION" >/dev/null 2>&1 || true
g secrets delete "${SERVICE}-admin-api-key" >/dev/null 2>&1 || true
for bucket in "${PROJECT}-${SERVICE}-config" "${PROJECT}-${SERVICE}-state"; do
  g storage rm --recursive "gs://$bucket" >/dev/null 2>&1 || true
done
g iam service-accounts delete "${SERVICE}-run@${PROJECT}.iam.gserviceaccount.com" >/dev/null 2>&1 || true
if [[ "${KEEP_REPOSITORY:-0}" != 1 ]]; then
  g artifacts repositories delete "${SERVICE}-ghcr" --location "$REGION" >/dev/null 2>&1 || true
fi
echo "Deleted Cloud Run service ${SERVICE} and its secret, buckets, and service account."
