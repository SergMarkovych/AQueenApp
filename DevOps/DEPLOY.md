# AQueenApp — Owner Deployment Guide

Prerequisites: Azure CLI >= 2.60, Bicep CLI (installed by `az bicep install`), access to the target subscription.
Deploy CommsApp first — AQueenApp's `CommsClient:BaseAddress` points to CommsApp's hostname.

---

## 1. Authenticate

```
az login
az account set --subscription <subscription-id>
az account show --query id -o tsv   # confirm you are on the right subscription
```

Replace `<subscription-id>` with the GUID from the Azure portal (Subscriptions blade).

---

## 2. Create the resource group (once per environment)

```
az group create --name aqueen-prod-rg --location eastus
```

For dev:
```
az group create --name aqueen-dev-rg --location eastus
```

---

## 3. Update CommsApp base address in parameters

Before deploying, edit `DevOps/Bicep/parameters.prod.json` and set `commsClientBaseAddress`
to the actual CommsApp hostname (from CommsApp's Bicep output `appServiceHostName`):

```json
"commsClientBaseAddress": { "value": "https://comms-prod-app.azurewebsites.net" }
```

---

## 4. Create the ADO service connection

In Azure DevOps:
- Project Settings > Service connections > New service connection > Azure Resource Manager > Service principal (automatic).
- Scope: Subscription, select your subscription, resource group = `aqueen-prod-rg`.
- Name: e.g. `aqueen-prod-azure`.
- Grant "Contributor" + "User Access Administrator" on the resource group
  (User Access Administrator is required because the Bicep template creates an RBAC role assignment for Key Vault).

If granting User Access Administrator via portal:
```
az role assignment create \
  --assignee <service-principal-object-id> \
  --role "User Access Administrator" \
  --scope /subscriptions/<subscription-id>/resourceGroups/aqueen-prod-rg
```

---

## 5. Validate and preview the Bicep

```
az bicep build --file DevOps/Bicep/main.bicep

az deployment group what-if \
  --resource-group aqueen-prod-rg \
  --template-file DevOps/Bicep/main.bicep \
  --parameters @DevOps/Bicep/parameters.prod.json
```

Review the what-if output — confirm no unintended deletions.

---

## 6. Deploy infra

```
az deployment group create \
  --resource-group aqueen-prod-rg \
  --template-file DevOps/Bicep/main.bicep \
  --parameters @DevOps/Bicep/parameters.prod.json \
  --name aqueen-prod-deploy-$(date +%Y%m%d%H%M%S)
```

Note the outputs — especially `keyVaultUri` and `appServiceHostName`.

The template sets the `AllowedHosts` app setting to `<appServiceName>.azurewebsites.net` plus
loopback. `appsettings.json` allows only loopback Host headers (AB#866, DNS-rebinding guard),
so without this setting every request, health checks included, gets 400. If you bind a custom
domain, add it to `allowedHosts` in `main.bicep` (semicolon-separated, no port).

---

## 7. Set Key Vault secret values (REQUIRED before the app starts)

```
az keyvault secret set \
  --vault-name aqueen-prod-kv \
  --name CommsClient--ApiKey \
  --value "<comms-api-key-matching-Comms--ApiKey-in-CommsApp>"
```

This must be the same value set as `Comms--ApiKey` in CommsApp's Key Vault —
AQueenApp presents it as a bearer credential when calling CommsApp.

Secret name mapping to app settings:
| Key Vault secret name  | App setting           |
|------------------------|-----------------------|
| CommsClient--ApiKey    | CommsClient__ApiKey   |

If a cloud model-gateway API key is introduced later, uncomment the `ModelGateway--ApiKey`
secret slot in `main.bicep` and add the KV reference app setting.

---

## 8. Verify the Azure Files mount

After first deploy, SSH into the App Service console (Kudu > SSH) and confirm:

```
ls /mnt/aqueen-data
```

The directory should be present (empty until the app first opens the database).

---

## 9. Deploy the app via pipeline

In ADO, run the release pipeline with:
- `environment` = `prod`
- `azureServiceConnection` = `aqueen-prod-azure` (name from step 4)
- `subscriptionId` = `<subscription-id>`

Or deploy manually:

```
az webapp deploy \
  --resource-group aqueen-prod-rg \
  --name aqueen-prod-app \
  --src-path AQueenApp.zip \
  --type zip
```

---

## 10. WAL mode — already implemented (no owner action)

The Azure Files SMB mount works reliably with SQLite only in WAL (Write-Ahead Log) mode.
**This is already done in code** — `AQueenApp/Program.cs` runs `PRAGMA journal_mode=WAL;`
on `AQueenContext` at startup (provider-guarded via `Database.IsSqlite()`, so the InMemory
test path is unaffected). No owner action needed.

The WAL side-car files (`aqueen.db-shm`, `aqueen.db-wal`) land on the Azure Files share
co-located with the main `.db` file — that is correct.

---

## 11. Model gateway note

`appsettings.json` currently points to local llamacpp/ollama endpoints. In production these
must be reachable from the App Service. Options:
- Replace with Azure OpenAI or another hosted endpoint and update `LlamaCppSettings:BaseUrl`
  or `OllamaSettings:BaseUrl` as an additional app setting in the Bicep (or override via
  `az webapp config appsettings set`).
- If a cloud gateway API key is needed, uncomment the `ModelGateway--ApiKey` secret slot
  in `main.bicep` and the corresponding app setting KV reference.

---

## 12. Storage account name uniqueness

Storage account names must be globally unique across all Azure subscriptions.
If `aqueenprodstore` is taken, pick a different name and update `parameters.prod.json`
`storageAccountName` before deploying.

---

## Resources provisioned by this template

| Resource type               | Name (prod)        | Purpose                              |
|-----------------------------|--------------------|--------------------------------------|
| App Service Plan (Linux B1) | aqueen-prod-plan   | Hosts the app                        |
| App Service (Linux)         | aqueen-prod-app    | Runs AQueenApp                       |
| Application Insights        | aqueen-prod-appi   | Telemetry                            |
| Storage Account (LRS)       | aqueenprodstore    | Azure Files backing store            |
| File Share                  | aqueen-data        | Mounted at /mnt/aqueen-data          |
| Key Vault (standard)        | aqueen-prod-kv     | Secret store                         |
| Role assignment             | KV Secrets User    | App identity reads KV secrets        |
