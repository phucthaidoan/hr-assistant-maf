# Local cleanup

Reclaim disk space from build/dependency artifacts. All of these are gitignored and fully
regenerable — nothing here is destructive to source code or git history.

## Build & dependency artifacts (safe, routine — do this any time)

```bash
# .NET: build output, all 3 projects
rm -rf HrAssistant.Api/bin HrAssistant.Api/obj \
       HrAssistant.Api.Tests/bin HrAssistant.Api.Tests/obj \
       HrAssistant.Ingestion/bin HrAssistant.Ingestion/obj

# Angular: installed packages, CLI cache, build output
rm -rf hr-assistant-ui/node_modules hr-assistant-ui/.angular hr-assistant-ui/dist
```

Restore when you need them again:

```bash
dotnet restore                 # or just `dotnet build` / `dotnet test`, which restores first
cd hr-assistant-ui && npm install
```

On Windows, close any running `dotnet run`/`ng serve` processes first (locked files block
deletion) — `taskkill //F //IM dotnet.exe //T` and `taskkill //F //IM node.exe //T` in git-bash.

## Stale local secrets

`deployment/local/.env` (gitignored, never committed) holds whatever Azure OpenAI/Search
credentials `provision.sh` last generated. Once you've run `deployment/azure/teardown.sh`,
those credentials point at resources that no longer exist — the file is inert but stale. Delete
it if it bothers you (`rm deployment/local/.env`); `provision.sh` recreates it fresh on the next
run either way. `setup-secrets.sh` will just error clearly if it's missing when you need it.

## Azure resources

Not a local concern — see [`deployment/azure/teardown.sh`](../azure/teardown.sh). Deletes the
whole resource group in one command; run it whenever you're done testing/demoing to stop paying
for Azure OpenAI token usage.

## One-off backup bundles

If you ever ran a git-history-rewriting operation and made a safety-net backup first (e.g.
`git bundle create ../repo-backup.bundle --all` before a hard reset), that bundle lives outside
the repo on purpose — it's not something this doc manages. Decide per-situation whether you
still need it before deleting it.
