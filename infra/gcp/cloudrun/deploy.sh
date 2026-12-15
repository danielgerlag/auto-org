#!/usr/bin/env bash
# One-command Cloud Run deploy of aorg-server: one service, the admin API key in Secret Manager,
# the org and bindings in a Cloud Storage bucket mounted at /config, and json_dir actor state in a
# second bucket mounted at /state. The service runs exactly one instance because json_dir allows a
# single writer. For Cloud SQL, private networking, a load balancer, or several instances, use
# infra/gcp/terraform or "aorg deploy gcp".
#
#   PROJECT=my-project infra/gcp/cloudrun/deploy.sh [org.aorg|bundle.orgir.json]
#
# PROJECT   Project id. Default: the gcloud core/project setting.
# REGION    Default us-central1.
# SERVICE   Cloud Run service name and resource prefix. Default aorg.
# IMAGE     Default ghcr.io/danielgerlag/aorg-server:latest, pulled through an Artifact Registry
#           remote repository because Cloud Run cannot pull from ghcr.io.
# PUBLIC    0 (default) requires a Google identity token on every request; reach the service with
#           gcloud run services proxy. 1 lets any client call the run.app URL.
# LABEL     Value of the project label on the resources. Default auto-org.
#
# With no org argument the service runs the Level 01 expense checker.
# Creates billable resources. infra/gcp/cloudrun/teardown.sh deletes them.
set -euo pipefail

PROJECT="${PROJECT:-$(gcloud config get-value core/project 2>/dev/null || true)}"
REGION="${REGION:-us-central1}"
SERVICE="${SERVICE:-aorg}"
IMAGE="${IMAGE:-ghcr.io/danielgerlag/aorg-server:latest}"
PUBLIC="${PUBLIC:-0}"
LABEL="${LABEL:-auto-org}"
ORG="${1:-}"
SAMPLE_URL="https://raw.githubusercontent.com/danielgerlag/auto-org/main/examples/learning-curve/01-hello-actor.aorg"

if [[ -z "$PROJECT" ]]; then
  echo "Set PROJECT or run: gcloud config set project <id>" >&2
  exit 1
fi
if [[ ! "$SERVICE" =~ ^[a-z][a-z0-9-]{0,18}[a-z0-9]$ ]]; then
  echo "SERVICE must be 2 to 20 lowercase letters, digits, or hyphens, starting with a letter." >&2
  exit 1
fi

g() { gcloud --project "$PROJECT" --quiet "$@"; }
labels="project=${LABEL}"
repo="${SERVICE}-ghcr"
secret="${SERVICE}-admin-api-key"
sa="${SERVICE}-run@${PROJECT}.iam.gserviceaccount.com"
config_bucket="${PROJECT}-${SERVICE}-config"
state_bucket="${PROJECT}-${SERVICE}-state"
work="$(mktemp -d)"
trap 'rm -rf "$work"' EXIT

echo "Enabling APIs"
g services enable run.googleapis.com secretmanager.googleapis.com artifactregistry.googleapis.com storage.googleapis.com iam.googleapis.com

if [[ "$IMAGE" == ghcr.io/* ]]; then
  if ! g artifacts repositories describe "$repo" --location "$REGION" >/dev/null 2>&1; then
    echo "Creating Artifact Registry remote repository $repo for ghcr.io"
    g artifacts repositories create "$repo" --location "$REGION" --repository-format docker \
      --mode remote-repository --remote-docker-repo https://ghcr.io \
      --remote-repo-config-desc "ghcr.io" --labels "$labels"
  fi
  image="${REGION}-docker.pkg.dev/${PROJECT}/${repo}/${IMAGE#ghcr.io/}"
else
  image="$IMAGE"
fi

if ! g secrets describe "$secret" >/dev/null 2>&1; then
  echo "Creating secret $secret"
  # The key is generated here and piped to Secret Manager. It is not printed.
  (LC_ALL=C tr -dc 'A-Za-z0-9' </dev/urandom | head -c 40 || true) |
    g secrets create "$secret" --replication-policy automatic --labels "$labels" --data-file=-
fi

if ! g iam service-accounts describe "$sa" >/dev/null 2>&1; then
  echo "Creating service account $sa"
  g iam service-accounts create "${SERVICE}-run" --display-name "aorg-server runtime (${SERVICE})"
  # A new account can take a few seconds to become visible to IAM policy bindings.
  sleep 10
fi
g secrets add-iam-policy-binding "$secret" --member "serviceAccount:$sa" --role roles/secretmanager.secretAccessor >/dev/null

for bucket in "$config_bucket" "$state_bucket"; do
  if ! g storage buckets describe "gs://$bucket" >/dev/null 2>&1; then
    echo "Creating bucket gs://$bucket"
    g storage buckets create "gs://$bucket" --location "$REGION" --uniform-bucket-level-access \
      --public-access-prevention
    g storage buckets update "gs://$bucket" --update-labels "$labels" >/dev/null
  fi
done
g storage buckets add-iam-policy-binding "gs://$config_bucket" --member "serviceAccount:$sa" --role roles/storage.objectViewer >/dev/null
g storage buckets add-iam-policy-binding "gs://$state_bucket" --member "serviceAccount:$sa" --role roles/storage.objectAdmin >/dev/null

if [[ -z "$ORG" ]]; then
  curl -fsSL "$SAMPLE_URL" -o "$work/org.aorg"
  org_file="org.aorg"
elif [[ "$ORG" == *.orgir.json ]]; then
  cp "$ORG" "$work/org.orgir.json"
  org_file="org.orgir.json"
elif [[ "$ORG" == *.aorg ]]; then
  cp "$ORG" "$work/org.aorg"
  org_file="org.aorg"
else
  echo "The org must be a .aorg file or a .orgir.json bundle." >&2
  exit 1
fi
cat > "$work/aorg.toml" <<'EOF'
[actors]
backend = "json_dir"
path = "/state/actors"

[server]
admin_api_key = "${ADMIN_API_KEY}"
approval_mode = "deferred"

[ingress]
sync_wait_sec = 25
EOF
g storage rm "gs://$config_bucket/**" >/dev/null 2>&1 || true
g storage cp "$work/aorg.toml" "$work/$org_file" "gs://$config_bucket/" >/dev/null
config_hash="$(cat "$work/aorg.toml" "$work/$org_file" | sha256sum | cut -c1-16)"

env_vars="AORG_HOST=0.0.0.0,AORG_MODE=appliance,AORG_BINDINGS=/config/aorg.toml,AORG_APPROVALS=deferred,AORG_CLUSTER=none,AORG_UI=true,AORG_CONFIG_HASH=${config_hash}"
if [[ "$org_file" == org.orgir.json ]]; then
  env_vars="${env_vars},AORG_BUNDLE=/config/org.orgir.json,AORG_PROOF_POLICY=dev"
else
  env_vars="${env_vars},AORG_SPEC=/config/org.aorg"
fi
if [[ "$PUBLIC" == 1 ]]; then
  access=(--no-invoker-iam-check)
else
  access=(--invoker-iam-check)
fi

# json_dir state allows one writer, and a normal rollout runs the new revision next to the old one.
# Remove the running service first so the old revision has stopped before the new one starts.
if g run services describe "$SERVICE" --region "$REGION" >/dev/null 2>&1; then
  echo "Stopping the running service $SERVICE before the update (json_dir allows one writer)"
  g run services delete "$SERVICE" --region "$REGION" >/dev/null
fi

echo "Deploying Cloud Run service $SERVICE"
g run deploy "$SERVICE" --region "$REGION" --image "$image" --service-account "$sa" \
  --execution-environment gen2 --cpu 1 --memory 1Gi --no-cpu-throttling --cpu-boost \
  --min-instances 1 --max-instances 1 --port 8080 --timeout 3600 \
  --set-env-vars "$env_vars" --set-secrets "ADMIN_API_KEY=${secret}:latest" \
  --clear-volumes --clear-volume-mounts \
  --add-volume "name=config,type=cloud-storage,bucket=${config_bucket},readonly=true" \
  --add-volume-mount "volume=config,mount-path=/config" \
  --add-volume "name=state,type=cloud-storage,bucket=${state_bucket},mount-options=uid=1654;gid=1654" \
  --add-volume-mount "volume=state,mount-path=/state" \
  --startup-probe "httpGet.path=/healthz,httpGet.port=8080,periodSeconds=10,timeoutSeconds=5,failureThreshold=30" \
  --labels "$labels" "${access[@]}"

url="$(g run services describe "$SERVICE" --region "$REGION" --format 'value(status.url)')"
echo
echo "App URL: $url"
echo "Admin API key: gcloud secrets versions access latest --secret $secret --project $PROJECT"
if [[ "$PUBLIC" != 1 ]]; then
  echo "The service requires a Google identity token. Open it locally with:"
  echo "  gcloud run services proxy $SERVICE --region $REGION --project $PROJECT --port 8080"
fi
