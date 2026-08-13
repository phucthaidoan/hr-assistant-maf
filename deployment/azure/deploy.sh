#!/usr/bin/env bash
# Deploys HrAssistant.Api to Azure App Service (Linux, .NET 10 native runtime) and
# hr-assistant-ui to Azure Static Web Apps, in the same resource group provision.sh used
# (so teardown.sh still deletes everything with one command). Wires them together: the
# Angular prod build gets the real API URL baked in, and the API's CORS is updated to allow
# the deployed Static Web App's origin.
#
# Static Web Apps is only available in 5 regions (Central US, East US 2, West US 2, West
# Europe, East Asia) - swedencentral (where provision.sh put everything else) isn't one of
# them, so the Static Web App goes in eastus2 by default. Region availability for new
# customers also varies by subscription (westeurope was rejected as "not accepting new
# customers" on the subscription this was built against) - override SWA_LOCATION if eastus2
# doesn't work for you either.
#
# COSTS MONEY beyond what provision.sh already created: an App Service Plan (F1/Free tier by
# default, $0, but see the README note on F1's limitations). Static Web Apps Free tier is $0.
#
# Requires: deployment/local/.env (from provision.sh), dotnet SDK, node/npx.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
ENV_FILE="$REPO_ROOT/deployment/local/.env"

if [[ ! -f "$ENV_FILE" ]]; then
  echo "No .env at $ENV_FILE — run deployment/azure/provision.sh first." >&2
  exit 1
fi
set -a
# shellcheck disable=SC1090
source "$ENV_FILE"
set +a

RESOURCE_GROUP="${RESOURCE_GROUP:-rg-hr-assistant}"
LOCATION="${LOCATION:-swedencentral}"
SWA_LOCATION="${SWA_LOCATION:-eastus2}"

# Reuse an existing Plan/Web App/Static Web App already in this resource group, if one exists,
# instead of minting a fresh SUFFIX-named trio every run. Mirrors the same reuse lookup
# provision.sh does for the OpenAI account / Search service, for the same reason: a bare
# timestamp SUFFIX is different on every invocation, so re-running this script without it would
# silently orphan a whole Plan+WebApp+SWA set instead of updating the one already deployed.
EXISTING_WEBAPP="$(az webapp list --resource-group "$RESOURCE_GROUP" --query "[?starts_with(name, 'hr-assistant-api-')] | [0].name" -o tsv 2>/dev/null || true)"
EXISTING_PLAN="$(az appservice plan list --resource-group "$RESOURCE_GROUP" --query "[?starts_with(name, 'hr-assistant-plan-')] | [0].name" -o tsv 2>/dev/null || true)"
EXISTING_SWA="$(az staticwebapp list --resource-group "$RESOURCE_GROUP" --query "[?starts_with(name, 'hr-assistant-ui-')] | [0].name" -o tsv 2>/dev/null || true)"

SUFFIX="${SUFFIX:-$(date +%s | tail -c 6)}"    # short random-ish suffix, only used for genuinely new resources
PLAN_NAME="${PLAN_NAME:-${EXISTING_PLAN:-hr-assistant-plan-$SUFFIX}}"
PLAN_SKU="${PLAN_SKU:-F1}"
WEBAPP_NAME="${WEBAPP_NAME:-${EXISTING_WEBAPP:-hr-assistant-api-$SUFFIX}}"
SWA_NAME="${SWA_NAME:-${EXISTING_SWA:-hr-assistant-ui-$SUFFIX}}"

API_DIR="$REPO_ROOT/HrAssistant.Api"
UI_DIR="$REPO_ROOT/hr-assistant-ui"
PUBLISH_DIR="$REPO_ROOT/deployment/azure/.publish"
ZIP_PATH="$REPO_ROOT/deployment/azure/.publish.zip"
ENV_PROD_FILE="$UI_DIR/src/environments/environment.prod.ts"

upsert_env() {
  local key="$1" value="$2"
  if grep -q "^${key}=" "$ENV_FILE" 2>/dev/null; then
    # In-place edit compatible with both GNU and BSD sed.
    sed -i.bak "s#^${key}=.*#${key}=${value}#" "$ENV_FILE" && rm -f "$ENV_FILE.bak"
  else
    echo "${key}=${value}" >> "$ENV_FILE"
  fi
}

echo "== App Service plan: $PLAN_NAME ($PLAN_SKU, Linux, $LOCATION) =="
if az appservice plan show --name "$PLAN_NAME" --resource-group "$RESOURCE_GROUP" -o none 2>/dev/null; then
  echo "  already exists, reusing."
else
  az appservice plan create \
    --name "$PLAN_NAME" \
    --resource-group "$RESOURCE_GROUP" \
    --location "$LOCATION" \
    --is-linux \
    --sku "$PLAN_SKU" \
    -o none
fi

echo "== Web App: $WEBAPP_NAME (DOTNETCORE|10.0) =="
if az webapp show --name "$WEBAPP_NAME" --resource-group "$RESOURCE_GROUP" -o none 2>/dev/null; then
  echo "  already exists, reusing."
else
  az webapp create \
    --name "$WEBAPP_NAME" \
    --resource-group "$RESOURCE_GROUP" \
    --plan "$PLAN_NAME" \
    --runtime "DOTNETCORE|10.0" \
    -o none
fi

WEBAPP_URL="https://$WEBAPP_NAME.azurewebsites.net"

echo "== Configuring Web App settings (Azure OpenAI / Azure AI Search) =="
# MSYS_NO_PATHCONV: without it, git-bash auto-converts the SourceDocuments__Path value below
# (a literal Linux App Service path, "/home/site/wwwroot/...") into a Windows path (e.g.
# "C:/Program Files/Git/home/site/wwwroot/...") before it reaches `az` - scoped to just this
# command so it doesn't also break the dotnet/npm calls elsewhere in this script, which *do*
# need normal Windows-path conversion for their own arguments.
MSYS_NO_PATHCONV=1 az webapp config appsettings set \
  --name "$WEBAPP_NAME" \
  --resource-group "$RESOURCE_GROUP" \
  --settings \
    "AzureOpenAI__Endpoint=$AZURE_OPENAI_ENDPOINT" \
    "AzureOpenAI__ApiKey=$AZURE_OPENAI_API_KEY" \
    "AzureOpenAI__ChatDeployment=${AZURE_OPENAI_CHAT_DEPLOYMENT:-gpt-4o}" \
    "AzureOpenAI__EmbeddingDeployment=${AZURE_OPENAI_EMBEDDING_DEPLOYMENT:-text-embedding-3-small}" \
    "AzureSearch__Endpoint=$AZURE_SEARCH_ENDPOINT" \
    "AzureSearch__ApiKey=$AZURE_SEARCH_API_KEY" \
    "AzureSearch__IndexName=${AZURE_SEARCH_INDEX_NAME:-hr-policies}" \
    "SourceDocuments__Path=/home/site/wwwroot/sample-docs" \
    "SCM_DO_BUILD_DURING_DEPLOYMENT=false" \
  -o none

echo "== Publishing + zip-deploying HrAssistant.Api =="
rm -rf "$PUBLISH_DIR" "$ZIP_PATH"
dotnet publish "$API_DIR" -c Release -o "$PUBLISH_DIR"
# Deploying to Linux; the win-* runtime assets in the publish output are dead weight (and one of
# them, a nested runtimes\win\... path, is what breaks the zip below) - drop them.
rm -rf "$PUBLISH_DIR"/runtimes/win* "$PUBLISH_DIR"/runtimes/osx* 2>/dev/null || true
# dotnet publish only packages the API project itself, not sibling repo folders - bundle the
# sample docs into the package so GET /source-docs/<file> (citation links) actually resolves on
# the deployed filesystem, and point SourceDocuments:Path at where they land (App Service Linux's
# content root is always /home/site/wwwroot).
cp -r "$REPO_ROOT/docs/sample-hr-policies" "$PUBLISH_DIR/sample-docs"
# git-bash has no `zip` on Windows, and PowerShell's Compress-Archive/ZipFile.CreateFromDirectory
# (running on .NET Framework) writes backslash-separated entry names on Windows, which Linux App
# Service's extractor chokes on for any nested folder. dotnet run (.NET Core's ZipFile
# implementation, not PowerShell's) always uses forward slashes - see zip-for-deploy.cs.
dotnet run "$SCRIPT_DIR/zip-for-deploy.cs" "$PUBLISH_DIR" "$ZIP_PATH"
az webapp deploy \
  --name "$WEBAPP_NAME" \
  --resource-group "$RESOURCE_GROUP" \
  --src-path "$ZIP_PATH" \
  --type zip \
  -o none
rm -rf "$PUBLISH_DIR" "$ZIP_PATH"

echo "== Building hr-assistant-ui for production against $WEBAPP_URL =="
cp "$ENV_PROD_FILE" "$ENV_PROD_FILE.orig"
sed -i "s#REPLACE_WITH_DEPLOYED_API_ORIGIN#$WEBAPP_URL#" "$ENV_PROD_FILE"
(cd "$UI_DIR" && npm run build)
mv "$ENV_PROD_FILE.orig" "$ENV_PROD_FILE"  # restore the placeholder so git stays clean

echo "== Static Web App: $SWA_NAME ($SWA_LOCATION) =="
if az staticwebapp show --name "$SWA_NAME" --resource-group "$RESOURCE_GROUP" -o none 2>/dev/null; then
  echo "  already exists, reusing."
else
  az staticwebapp create \
    --name "$SWA_NAME" \
    --resource-group "$RESOURCE_GROUP" \
    --location "$SWA_LOCATION" \
    --sku Free \
    -o none
fi

SWA_HOSTNAME="$(az staticwebapp show --name "$SWA_NAME" --resource-group "$RESOURCE_GROUP" --query defaultHostname -o tsv)"
SWA_URL="https://$SWA_HOSTNAME"
SWA_DEPLOY_TOKEN="$(az staticwebapp secrets list --name "$SWA_NAME" --resource-group "$RESOURCE_GROUP" --query properties.apiKey -o tsv)"

echo "== Deploying built Angular app to Static Web Apps =="
npx --yes @azure/static-web-apps-cli deploy "$UI_DIR/dist/hr-assistant-ui/browser" \
  --deployment-token "$SWA_DEPLOY_TOKEN" \
  --env production

echo "== Updating API CORS to allow $SWA_URL =="
az webapp config appsettings set \
  --name "$WEBAPP_NAME" \
  --resource-group "$RESOURCE_GROUP" \
  --settings "Cors__AllowedOrigins=$SWA_URL,http://localhost:4200" \
  -o none

upsert_env "AZURE_APP_SERVICE_URL" "$WEBAPP_URL"
upsert_env "AZURE_STATIC_WEBAPP_URL" "$SWA_URL"

echo
echo "Deployed:"
echo "  API: $WEBAPP_URL/api/ask"
echo "  UI:  $SWA_URL"
echo
echo "Give the API ~30-60s to finish starting (F1 tier cold start), then smoke-test:"
echo "  curl -X POST $WEBAPP_URL/api/ask -H \"Content-Type: application/json\" -d '{\"question\":\"How much PTO do I accrue per month?\",\"userId\":\"demo-user\",\"department\":\"HR\"}'"
echo
echo "Note: the hr-policies index needs to be populated for the deployed API to answer anything"
echo "meaningfully — it reads the same Azure AI Search index HrAssistant.Ingestion already wrote to."
