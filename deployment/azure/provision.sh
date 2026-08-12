#!/usr/bin/env bash
# Provisions the Azure resources this app needs: an Azure OpenAI resource with a chat
# (gpt-4o) and embedding (text-embedding-3-small) deployment, plus an Azure AI Search
# (Free F1) resource. Writes the resulting endpoints/keys into deployment/local/.env, ready
# for deployment/local/setup-secrets.sh to pick up.
#
# Idempotent: re-running looks up and reuses any existing OpenAI account / Search service already
# in the resource group (by kind, not just by name), so a retry after a mid-script failure resumes
# the partially-provisioned resources instead of creating new ones alongside them. Deployment/
# service creation calls are themselves safe to repeat too.
#
# COSTS MONEY: Azure OpenAI is pay-per-token (near-zero for a demo's worth of testing); Azure AI
# Search Free (F1) tier is $0. Run deployment/azure/teardown.sh to delete everything when done.
#
# Override any default by exporting the env var before running, e.g.:
#   LOCATION=eastus2 ./provision.sh
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
ENV_FILE="$REPO_ROOT/deployment/local/.env"

RESOURCE_GROUP="${RESOURCE_GROUP:-rg-hr-assistant}"
LOCATION="${LOCATION:-swedencentral}"          # gpt-4o + text-embedding-3-small confirmed GA here

echo "== Resource group: $RESOURCE_GROUP ($LOCATION) =="
az group create --name "$RESOURCE_GROUP" --location "$LOCATION" -o none

# Reuse an existing OpenAI account / Search service already in this resource group, if one
# exists, instead of minting a fresh name every run. SUFFIX below defaults to a timestamp, so
# without this lookup, retrying after a mid-script failure (e.g. a rejected chat-deployment
# quota) would create a brand-new orphaned account each time instead of resuming the one that
# partially succeeded — exactly what happened building this script the first time.
EXISTING_OPENAI_ACCOUNT="$(az cognitiveservices account list --resource-group "$RESOURCE_GROUP" --query "[?kind=='OpenAI'] | [0].name" -o tsv 2>/dev/null || true)"
EXISTING_SEARCH_SERVICE="$(az search service list --resource-group "$RESOURCE_GROUP" --query "[0].name" -o tsv 2>/dev/null || true)"

SUFFIX="${SUFFIX:-$(date +%s | tail -c 6)}"    # short random-ish suffix, only used for genuinely new resources
OPENAI_ACCOUNT_NAME="${OPENAI_ACCOUNT_NAME:-${EXISTING_OPENAI_ACCOUNT:-hr-assistant-oai-$SUFFIX}}"
SEARCH_SERVICE_NAME="${SEARCH_SERVICE_NAME:-${EXISTING_SEARCH_SERVICE:-hr-assistant-search-$SUFFIX}}"

CHAT_DEPLOYMENT_NAME="${CHAT_DEPLOYMENT_NAME:-gpt-4o}"
CHAT_MODEL_NAME="gpt-4o"
CHAT_MODEL_VERSION="2024-11-20"
CHAT_SKU="${CHAT_SKU:-Standard}"               # this subscription's default quota for
                                                # gpt-5.4-mini/GlobalStandard was 0, and
                                                # gpt-4o-mini is fully deprecated as of this
                                                # writing; gpt-4o/Standard has real quota out of
                                                # the box on a fresh subscription — override
                                                # CHAT_MODEL_NAME/VERSION/SKU above once a
                                                # GlobalStandard quota increase is approved
CHAT_CAPACITY="${CHAT_CAPACITY:-10}"           # thousands of tokens/minute

EMBEDDING_DEPLOYMENT_NAME="${EMBEDDING_DEPLOYMENT_NAME:-text-embedding-3-small}"
EMBEDDING_MODEL_NAME="text-embedding-3-small"
EMBEDDING_MODEL_VERSION="1"
EMBEDDING_CAPACITY="${EMBEDDING_CAPACITY:-30}"

echo "== Azure OpenAI account: $OPENAI_ACCOUNT_NAME =="
if az cognitiveservices account show --name "$OPENAI_ACCOUNT_NAME" --resource-group "$RESOURCE_GROUP" -o none 2>/dev/null; then
  echo "  already exists, reusing."
else
  az cognitiveservices account create \
    --name "$OPENAI_ACCOUNT_NAME" \
    --resource-group "$RESOURCE_GROUP" \
    --location "$LOCATION" \
    --kind OpenAI \
    --sku S0 \
    --custom-domain "$OPENAI_ACCOUNT_NAME" \
    --yes \
    -o none
fi

echo "== Chat deployment: $CHAT_DEPLOYMENT_NAME ($CHAT_MODEL_NAME v$CHAT_MODEL_VERSION) =="
az cognitiveservices account deployment create \
  --name "$OPENAI_ACCOUNT_NAME" \
  --resource-group "$RESOURCE_GROUP" \
  --deployment-name "$CHAT_DEPLOYMENT_NAME" \
  --model-name "$CHAT_MODEL_NAME" \
  --model-version "$CHAT_MODEL_VERSION" \
  --model-format OpenAI \
  --sku-name "$CHAT_SKU" \
  --sku-capacity "$CHAT_CAPACITY" \
  -o none

echo "== Embedding deployment: $EMBEDDING_DEPLOYMENT_NAME ($EMBEDDING_MODEL_NAME v$EMBEDDING_MODEL_VERSION) =="
az cognitiveservices account deployment create \
  --name "$OPENAI_ACCOUNT_NAME" \
  --resource-group "$RESOURCE_GROUP" \
  --deployment-name "$EMBEDDING_DEPLOYMENT_NAME" \
  --model-name "$EMBEDDING_MODEL_NAME" \
  --model-version "$EMBEDDING_MODEL_VERSION" \
  --model-format OpenAI \
  --sku-name GlobalStandard \
  --sku-capacity "$EMBEDDING_CAPACITY" \
  -o none

echo "== Azure AI Search (Free F1): $SEARCH_SERVICE_NAME =="
if az search service show --name "$SEARCH_SERVICE_NAME" --resource-group "$RESOURCE_GROUP" -o none 2>/dev/null; then
  echo "  already exists, reusing."
else
  az search service create \
    --name "$SEARCH_SERVICE_NAME" \
    --resource-group "$RESOURCE_GROUP" \
    --location "$LOCATION" \
    --sku free \
    --partition-count 1 \
    --replica-count 1 \
    -o none
fi

echo "== Collecting endpoints and keys =="
OPENAI_ENDPOINT="$(az cognitiveservices account show --name "$OPENAI_ACCOUNT_NAME" --resource-group "$RESOURCE_GROUP" --query properties.endpoint -o tsv)"
OPENAI_KEY="$(az cognitiveservices account keys list --name "$OPENAI_ACCOUNT_NAME" --resource-group "$RESOURCE_GROUP" --query key1 -o tsv)"
SEARCH_KEY="$(az search admin-key show --service-name "$SEARCH_SERVICE_NAME" --resource-group "$RESOURCE_GROUP" --query primaryKey -o tsv)"
SEARCH_ENDPOINT="https://$SEARCH_SERVICE_NAME.search.windows.net/"

mkdir -p "$(dirname "$ENV_FILE")"
cat > "$ENV_FILE" <<EOF
# Generated by deployment/azure/provision.sh on $(date -u +"%Y-%m-%dT%H:%M:%SZ")
# Resource group: $RESOURCE_GROUP ($LOCATION)
AZURE_OPENAI_ENDPOINT=$OPENAI_ENDPOINT
AZURE_OPENAI_API_KEY=$OPENAI_KEY
AZURE_OPENAI_CHAT_DEPLOYMENT=$CHAT_DEPLOYMENT_NAME
AZURE_OPENAI_EMBEDDING_DEPLOYMENT=$EMBEDDING_DEPLOYMENT_NAME

AZURE_SEARCH_ENDPOINT=$SEARCH_ENDPOINT
AZURE_SEARCH_API_KEY=$SEARCH_KEY
AZURE_SEARCH_INDEX_NAME=hr-policies
EOF

echo
echo "Wrote $ENV_FILE"
echo "Resource group '$RESOURCE_GROUP' in '$LOCATION':"
echo "  Azure OpenAI:    $OPENAI_ACCOUNT_NAME ($OPENAI_ENDPOINT)"
echo "  Azure AI Search: $SEARCH_SERVICE_NAME ($SEARCH_ENDPOINT)"
echo
echo "Next:     deployment/local/setup-secrets.sh"
echo "Teardown: RESOURCE_GROUP=$RESOURCE_GROUP deployment/azure/teardown.sh"
