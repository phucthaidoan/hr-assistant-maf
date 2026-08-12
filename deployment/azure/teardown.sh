#!/usr/bin/env bash
# Deletes the entire resource group created by provision.sh — the fast, total way to stop
# paying for anything this project created. Prompts for confirmation unless -y/--yes is passed.
set -euo pipefail

RESOURCE_GROUP="${RESOURCE_GROUP:-rg-hr-assistant}"
ASSUME_YES=false

for arg in "$@"; do
  case "$arg" in
    -y|--yes) ASSUME_YES=true ;;
  esac
done

if ! az group show --name "$RESOURCE_GROUP" -o none 2>/dev/null; then
  echo "Resource group '$RESOURCE_GROUP' doesn't exist (already deleted?). Nothing to do."
  exit 0
fi

echo "This will permanently delete resource group '$RESOURCE_GROUP' and everything in it:"
az resource list --resource-group "$RESOURCE_GROUP" --query "[].{Name:name, Type:type}" -o table

if [[ "$ASSUME_YES" != true ]]; then
  read -r -p "Type the resource group name to confirm deletion: " confirm
  if [[ "$confirm" != "$RESOURCE_GROUP" ]]; then
    echo "Name didn't match. Aborting, nothing deleted."
    exit 1
  fi
fi

echo "Deleting '$RESOURCE_GROUP'..."
az group delete --name "$RESOURCE_GROUP" --yes --no-wait
echo "Deletion started (--no-wait). Check progress with: az group show --name $RESOURCE_GROUP"
