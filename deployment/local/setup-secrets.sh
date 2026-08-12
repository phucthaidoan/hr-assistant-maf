#!/usr/bin/env bash
# Reads deployment/local/.env and pushes it into `dotnet user-secrets` for both
# HrAssistant.Api and HrAssistant.Ingestion. Safe to re-run any time (key rotation, new
# machine, after deployment/azure/provision.sh regenerates .env, etc.) — user-secrets set
# is idempotent, it just overwrites.
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd "$SCRIPT_DIR/../.." && pwd)"
ENV_FILE="$SCRIPT_DIR/.env"

if [[ ! -f "$ENV_FILE" ]]; then
  echo "No .env file at $ENV_FILE." >&2
  echo "Either run deployment/azure/provision.sh (creates Azure resources and writes it for you)," >&2
  echo "or copy .env.example to .env and fill in values from existing Azure resources." >&2
  exit 1
fi

set -a
# shellcheck disable=SC1090
source "$ENV_FILE"
set +a

required=(AZURE_OPENAI_ENDPOINT AZURE_OPENAI_API_KEY AZURE_SEARCH_ENDPOINT AZURE_SEARCH_API_KEY)
missing=()
for var in "${required[@]}"; do
  if [[ -z "${!var:-}" ]]; then
    missing+=("$var")
  fi
done
if [[ ${#missing[@]} -gt 0 ]]; then
  echo "Missing values in $ENV_FILE: ${missing[*]}" >&2
  exit 1
fi

set_secret() {
  local project_dir="$1" key="$2" value="$3"
  (cd "$project_dir" && dotnet user-secrets set "$key" "$value" >/dev/null)
  echo "  $key set"
}

for project in HrAssistant.Api HrAssistant.Ingestion; do
  echo "Configuring $project..."
  dir="$REPO_ROOT/$project"
  set_secret "$dir" "AzureOpenAI:Endpoint" "$AZURE_OPENAI_ENDPOINT"
  set_secret "$dir" "AzureOpenAI:ApiKey" "$AZURE_OPENAI_API_KEY"
  set_secret "$dir" "AzureOpenAI:EmbeddingDeployment" "${AZURE_OPENAI_EMBEDDING_DEPLOYMENT:-text-embedding-3-small}"
  set_secret "$dir" "AzureSearch:Endpoint" "$AZURE_SEARCH_ENDPOINT"
  set_secret "$dir" "AzureSearch:ApiKey" "$AZURE_SEARCH_API_KEY"
  set_secret "$dir" "AzureSearch:IndexName" "${AZURE_SEARCH_INDEX_NAME:-hr-policies}"
done

# Chat deployment is only used by the API.
set_secret "$REPO_ROOT/HrAssistant.Api" "AzureOpenAI:ChatDeployment" "${AZURE_OPENAI_CHAT_DEPLOYMENT:-gpt-4o}"

echo "Done. Both projects now read these via 'dotnet user-secrets list' in their own directory."
