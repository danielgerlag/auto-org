#!/usr/bin/env bash
set -euo pipefail

# Provisions AKS (3 real VMs) + ACR + Azure Postgres Flexible Server + Azure Storage (Orleans),
# builds linux/amd64 images in ACR, deploys all 3 clusters (.NET Rendezvous, .NET Orleans, Python Rendezvous),
# and prints the public LoadBalancer URLs + Postgres details for verify_azure_cluster.py.

RG="${AZ_SCALE_RG:-rg-autoorg-scale-wus3}"
LOC="${AZ_SCALE_LOC:-westus3}"
SUFFIX="${AZ_SCALE_SUFFIX:-$(python3 -c 'import secrets; print(secrets.token_hex(3))')}"
ACR_NAME="acrautoorg${SUFFIX}"
AKS_NAME="aks-autoorg-scale"
PG_NAME="pg-autoorg-${SUFFIX}"
ST_NAME="stautoorg${SUFFIX}"
PG_USER="autoorgadmin"
PG_PASS="AoScale!$(python3 -c 'import secrets; print(secrets.token_hex(8))')"
IMAGE_TAG="${IMAGE_TAG:-v1}"
STATE_FILE="infra/scale-test/azure/.azure-env.local"

echo "=== 1. Creating Resource Group $RG in $LOC ==="
az group create -n "$RG" -l "$LOC" --tags purpose=autoorg-scale-test -o none

echo "=== 2. Provisioning ACR ($ACR_NAME), Storage ($ST_NAME), Postgres ($PG_NAME), and AKS ($AKS_NAME) in parallel ==="
if ! az acr show -g "$RG" -n "$ACR_NAME" >/dev/null 2>&1; then
  az acr create -g "$RG" -n "$ACR_NAME" --sku Basic -o none &
  PID_ACR=$!
else
  PID_ACR=""
fi

if ! az storage account show -g "$RG" -n "$ST_NAME" >/dev/null 2>&1; then
  az storage account create -g "$RG" -n "$ST_NAME" -l "$LOC" --sku Standard_LRS --kind StorageV2 -o none &
  PID_ST=$!
else
  PID_ST=""
fi

if ! az postgres flexible-server show -g "$RG" -n "$PG_NAME" >/dev/null 2>&1; then
  az postgres flexible-server create \
    -g "$RG" -n "$PG_NAME" -l "$LOC" \
    --admin-user "$PG_USER" --admin-password "$PG_PASS" \
    --sku-name Standard_D2s_v3 --tier GeneralPurpose --version 16 \
    --storage-size 32 --public-access 0.0.0.0 --yes -o none &
  PID_PG=$!
else
  az postgres flexible-server update -g "$RG" -n "$PG_NAME" --admin-password "$PG_PASS" -o none &
  PID_PG=$!
fi

if ! az aks show -g "$RG" -n "$AKS_NAME" >/dev/null 2>&1; then
  az aks create \
    -g "$RG" -n "$AKS_NAME" -l "$LOC" \
    --node-count 3 --node-vm-size Standard_D2ads_v5 \
    --enable-managed-identity --enable-aad --enable-azure-rbac \
    --no-ssh-key -o none &
  PID_AKS=$!
else
  PID_AKS=""
fi

[[ -n "$PID_ACR" ]] && wait $PID_ACR
echo "  [ok] ACR ready: $ACR_NAME"
[[ -n "$PID_ST" ]] && wait $PID_ST
echo "  [ok] Storage Account ready: $ST_NAME"
[[ -n "$PID_PG" ]] && wait $PID_PG
echo "  [ok] Postgres Flexible Server ready: $PG_NAME"
[[ -n "$PID_AKS" ]] && wait $PID_AKS
echo "  [ok] AKS 3-node cluster ready: $AKS_NAME"

echo "=== 3. Attaching ACR, granting AKS Entra RBAC, creating Postgres DBs & firewall rules ==="
if [[ "${SKIP_ATTACH_ACR:-0}" != "1" ]]; then
  az aks update -g "$RG" -n "$AKS_NAME" --attach-acr "$ACR_NAME" -o none
fi
az aks get-credentials -g "$RG" -n "$AKS_NAME" --overwrite-existing
if command -v kubelogin >/dev/null 2>&1; then
  kubelogin convert-kubeconfig -l azurecli
fi
if ! kubectl auth can-i create deployments -n default >/dev/null 2>&1; then
  AKS_ID=$(az aks show -g "$RG" -n "$AKS_NAME" --query id -o tsv)
  ME_OID=$(az account get-access-token --query accessToken -o tsv | python3 -c 'import sys,base64,json; p=sys.stdin.read().strip().split(".")[1]; p+="="*(-len(p)%4); print(json.loads(base64.urlsafe_b64decode(p))["oid"])')
  az role assignment create --assignee-object-id "$ME_OID" --assignee-principal-type User --role "b1ff04bb-8a4e-4dc4-8eb5-8693973ce19b" --scope "$AKS_ID" -o none || true
fi

for db in autoorg_dotnet autoorg_orleans autoorg_python; do
  az postgres flexible-server db create -g "$RG" -s "$PG_NAME" -n "$db" -o none || true
done

MY_IP=$(curl -sf https://api.ipify.org || true)
if [[ -n "$MY_IP" ]]; then
  az postgres flexible-server firewall-rule create \
    -g "$RG" -s "$PG_NAME" --name allow-runner-ip \
    --start-ip-address "$MY_IP" --end-ip-address "$MY_IP" -o none || true
fi

echo "=== 4. Building 3 linux/amd64 images in ACR ==="
STAGE=$(mktemp -d)
trap 'rm -rf "$STAGE"' EXIT

mkdir -p "$STAGE/dotnet/publish" "$STAGE/orleans/publish" "$STAGE/python/autoorg-core" "$STAGE/python/autoorg-langgraph"
dotnet publish infra/scale-test/dotnet-host/ScaleDotNetHost.csproj -c Release -r linux-x64 --no-self-contained -o "$STAGE/dotnet/publish" --nologo -v q
cp infra/scale-test/order-mesh.orgir.json infra/scale-test/aorg.k8s.toml infra/scale-test/dotnet-host/Dockerfile "$STAGE/dotnet/"

dotnet publish infra/scale-test/orleans-host/ScaleOrleansHost.csproj -c Release -r linux-x64 --no-self-contained -o "$STAGE/orleans/publish" --nologo -v q
cp infra/scale-test/order-mesh.orgir.json infra/scale-test/orleans-host/Dockerfile "$STAGE/orleans/"

cp -R src/python/autoorg-core/autoorg_core src/python/autoorg-core/pyproject.toml src/python/autoorg-core/README.md "$STAGE/python/autoorg-core/"
cp -R src/mission-control "$STAGE/python/autoorg-core/autoorg_core/mission"
cp -R src/langgraph/autoorg src/langgraph/pyproject.toml "$STAGE/python/autoorg-langgraph/"
cp infra/scale-test/order-mesh.orgir.json infra/scale-test/aorg.k8s.toml infra/scale-test/python-host/server.py "$STAGE/python/"
cp infra/scale-test/python-host/Dockerfile.acr "$STAGE/python/Dockerfile"

az acr build -r "$ACR_NAME" -t "autoorg-scale-dotnet:${IMAGE_TAG}" "$STAGE/dotnet" --no-logs &
PID_B1=$!
az acr build -r "$ACR_NAME" -t "autoorg-scale-orleans:${IMAGE_TAG}" "$STAGE/orleans" --no-logs &
PID_B2=$!
az acr build -r "$ACR_NAME" -t "autoorg-scale-python:${IMAGE_TAG}" "$STAGE/python" --no-logs &
PID_B3=$!
wait $PID_B1 && echo "  [ok] Built autoorg-scale-dotnet:${IMAGE_TAG}"
wait $PID_B2 && echo "  [ok] Built autoorg-scale-orleans:${IMAGE_TAG}"
wait $PID_B3 && echo "  [ok] Built autoorg-scale-python:${IMAGE_TAG}"

echo "=== 5. Configuring Orleans Storage auth (Shared Key or AKS Kubelet Managed Identity) ==="
PG_HOST="${PG_NAME}.postgres.database.azure.com"
DOTNET_PG_CONN="Host=${PG_HOST};Port=5432;Database=autoorg_dotnet;Username=${PG_USER};Password=${PG_PASS};SSL Mode=Require;Trust Server Certificate=true"
ORLEANS_PG_CONN="Host=${PG_HOST};Port=5432;Database=autoorg_orleans;Username=${PG_USER};Password=${PG_PASS};SSL Mode=Require;Trust Server Certificate=true"
PYTHON_PG_CONN="postgresql://${PG_USER}:${PG_PASS}@${PG_HOST}:5432/autoorg_python?sslmode=require"

ST_CONN=""
ST_URI="https://${ST_NAME}.table.core.windows.net/"
ALLOW_KEY=$(az storage account show -g "$RG" -n "$ST_NAME" --query allowSharedKeyAccess -o tsv || echo "false")
if [[ "$ALLOW_KEY" != "false" ]]; then
  ST_CONN=$(az storage account show-connection-string -g "$RG" -n "$ST_NAME" --query connectionString -o tsv 2>/dev/null || true)
fi

if [[ -z "$ST_CONN" ]]; then
  echo "  [info] Shared key disabled by policy — granting AKS kubelet identity Storage Table Data Contributor on $ST_NAME"
  KUBELET_OID=$(az aks show -g "$RG" -n "$AKS_NAME" --query identityProfile.kubeletidentity.objectId -o tsv)
  ST_ID=$(az storage account show -g "$RG" -n "$ST_NAME" --query id -o tsv)
  az role assignment create --assignee-object-id "$KUBELET_OID" --assignee-principal-type ServicePrincipal --role "Storage Table Data Contributor" --scope "$ST_ID" -o none
  echo "  [info] Waiting 20s for Azure RBAC propagation..."
  sleep 20
fi

echo "=== 6. Deploying to AKS ==="
kubectl create namespace autoorg-scale --dry-run=client -o yaml | kubectl apply -f -
kubectl -n autoorg-scale create secret generic autoorg-secrets \
  --from-literal=DOTNET_POSTGRES_CONN="$DOTNET_PG_CONN" \
  --from-literal=ORLEANS_POSTGRES_CONN="$ORLEANS_PG_CONN" \
  --from-literal=PYTHON_POSTGRES_CONN="$PYTHON_PG_CONN" \
  --from-literal=ORLEANS_STORAGE_CONN="$ST_CONN" \
  --from-literal=ORLEANS_TABLE_URI="$ST_URI" \
  --dry-run=client -o yaml | kubectl apply -f -

ACR_LOGIN_SERVER="${ACR_NAME}.azurecr.io"
export ACR_LOGIN_SERVER IMAGE_TAG
sed -e "s|\${ACR_LOGIN_SERVER}|${ACR_LOGIN_SERVER}|g" -e "s|\${IMAGE_TAG}|${IMAGE_TAG}|g" \
  infra/scale-test/azure/k8s-azure.yaml | kubectl apply -f -

kubectl -n autoorg-scale rollout status deployment/autoorg-dotnet --timeout=240s
kubectl -n autoorg-scale rollout status deployment/autoorg-orleans --timeout=240s
kubectl -n autoorg-scale rollout status deployment/autoorg-python --timeout=240s

echo "=== 7. Waiting for Azure Standard LoadBalancer Public IPs ==="
wait_lb() {
  local svc="$1"
  for _ in $(seq 1 60); do
    local ip
    ip=$(kubectl -n autoorg-scale get svc "$svc" -o jsonpath='{.status.loadBalancer.ingress[0].ip}')
    if [[ -n "$ip" ]]; then echo "$ip"; return 0; fi
    sleep 3
  done
  echo "Timed out waiting for LB IP on $svc" >&2; return 1
}

DOTNET_IP=$(wait_lb autoorg-dotnet-lb)
ORLEANS_IP=$(wait_lb autoorg-orleans-lb)
PYTHON_IP=$(wait_lb autoorg-python-lb)

cat > "$STATE_FILE" <<EOF
RG=$RG
LOC=$LOC
ACR_NAME=$ACR_NAME
AKS_NAME=$AKS_NAME
PG_NAME=$PG_NAME
ST_NAME=$ST_NAME
PG_HOST=$PG_HOST
PG_USER=$PG_USER
PG_PASS=$PG_PASS
DOTNET_URL=http://${DOTNET_IP}
ORLEANS_URL=http://${ORLEANS_IP}
PYTHON_URL=http://${PYTHON_IP}
EOF
chmod 600 "$STATE_FILE"

kubectl -n autoorg-scale get pods,svc -o wide
echo "=== Deployment complete! Env saved to $STATE_FILE ==="
echo "  DOTNET_URL  = http://${DOTNET_IP}"
echo "  ORLEANS_URL = http://${ORLEANS_IP}"
echo "  PYTHON_URL  = http://${PYTHON_IP}"
