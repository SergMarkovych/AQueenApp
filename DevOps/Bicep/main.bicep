// Bicep template for AQueenApp — Storage, Key Vault, Managed Identity, Azure Files mount.
// Linux App Service chosen over Windows: WAL-mode SQLite over SMB is safe on Linux
// (POSIX advisory locks) but unreliable on Windows App Service (NTFS-over-SMB semantics).
// Owner must enable WAL mode in app code (see DEPLOY.md) — no app-code change is in this file.

@description('Name of the App Service hosting AQueenApp.')
param appServiceName string = 'aqueen-app'

@description('Azure region.')
param location string = resourceGroup().location

@description('Name of the App Service Plan.')
param appServicePlanName string = 'aqueen-plan'

@description('SKU name for the App Service Plan (e.g. B1, B2, P1v3).')
param appServicePlanSku string = 'B1'

@description('Application Insights resource name.')
param appInsightsName string = 'aqueen-appi'

@description('Storage Account name (3-24 lowercase alphanumeric, globally unique).')
param storageAccountName string = 'aqueenstore'

@description('Azure Files share name for the SQLite database file.')
param fileShareName string = 'aqueen-data'

@description('Key Vault name (3-24 alphanumeric and hyphens, globally unique).')
param keyVaultName string = 'aqueen-kv'

@description('Path inside the container where the Azure Files share is mounted.')
param dbMountPath string = '/mnt/aqueen-data'

@description('SQLite database filename on the mounted share.')
param dbFileName string = 'aqueen.db'

@description('Base URL of the Comms service (e.g. https://comms-prod-app.azurewebsites.net).')
param commsClientBaseAddress string = 'https://<comms-app-hostname>'

// ---------------------------------------------------------------------------
// App Service Plan — Linux (reserved: true required for Linux)
// ---------------------------------------------------------------------------
resource appServicePlan 'Microsoft.Web/serverfarms@2023-01-01' = {
  name: appServicePlanName
  location: location
  sku: {
    name: appServicePlanSku
  }
  kind: 'linux'
  properties: {
    reserved: true
  }
}

// ---------------------------------------------------------------------------
// Application Insights
// ---------------------------------------------------------------------------
resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: appInsightsName
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
  }
}

// ---------------------------------------------------------------------------
// Storage Account + File Share
// ---------------------------------------------------------------------------
resource storageAccount 'Microsoft.Storage/storageAccounts@2023-01-01' = {
  name: storageAccountName
  location: location
  sku: {
    name: 'Standard_LRS'
  }
  kind: 'StorageV2'
  properties: {
    supportsHttpsTrafficOnly: true
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
  }
}

resource fileService 'Microsoft.Storage/storageAccounts/fileServices@2023-01-01' = {
  parent: storageAccount
  name: 'default'
}

resource fileShare 'Microsoft.Storage/storageAccounts/fileServices/shares@2023-01-01' = {
  parent: fileService
  name: fileShareName
  properties: {
    shareQuota: 5
    enabledProtocols: 'SMB'
  }
}

// The site's own default hostname, plus loopback for in-container probes (Kudu SSH curl).
var allowedHosts = '${appServiceName}.azurewebsites.net;localhost;127.0.0.1;[::1]'

// ---------------------------------------------------------------------------
// App Service — Linux, system-assigned managed identity
// ---------------------------------------------------------------------------
resource appService 'Microsoft.Web/sites@2023-01-01' = {
  name: appServiceName
  location: location
  kind: 'app,linux'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: appServicePlan.id
    httpsOnly: true
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|10.0'
      appSettings: [
        {
          name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
          value: appInsights.properties.ConnectionString
        }
        {
          name: 'ASPNETCORE_ENVIRONMENT'
          value: 'Production'
        }
        // Host-header allowlist (AB#866). appsettings.json allows only loopback, which would
        // answer 400 to every request here. Built from the name, not defaultHostName (a
        // self-reference). Append a custom domain here if one is bound.
        {
          name: 'AllowedHosts'
          value: allowedHosts
        }
        // SQLite Data Source points to the Azure Files mount path.
        // WAL mode must be enabled in app code (pragma journal_mode=WAL on first open).
        {
          name: 'ConnectionStrings__Default'
          value: 'Data Source=${dbMountPath}/${dbFileName};Mode=ReadWriteCreate'
        }
        // CommsClient — BaseAddress is non-secret; ApiKey comes from Key Vault.
        {
          name: 'CommsClient__BaseAddress'
          value: commsClientBaseAddress
        }
        // Secrets injected as Key Vault references — owner must set secret values post-provision.
        {
          name: 'CommsClient__ApiKey'
          value: '@Microsoft.KeyVault(SecretUri=https://${keyVaultName}${environment().suffixes.keyvaultDns}/secrets/CommsClient--ApiKey/)'
        }
        // Model gateway key — add more here if a specific gateway (OpenAI, Azure OpenAI, etc.) is wired.
        // Current appsettings.json shows llamacpp/ollama (local) — no API key required.
        // Add the KV reference below if/when a cloud model-gateway key is introduced:
        // {
        //   name: 'ModelGateway__ApiKey'
        //   value: '@Microsoft.KeyVault(SecretUri=https://${keyVaultName}${environment().suffixes.keyvaultDns}/secrets/ModelGateway--ApiKey/)'
        // }
      ]
    }
  }
}

// Azure Files mount — wired via azureStorageAccounts config resource.
resource appServiceStorageConfig 'Microsoft.Web/sites/config@2023-01-01' = {
  parent: appService
  name: 'azurestorageaccounts'
  properties: {
    aqueendata: {
      type: 'AzureFiles'
      shareName: fileShareName
      mountPath: dbMountPath
      accountName: storageAccount.name
      accessKey: storageAccount.listKeys().keys[0].value
    }
  }
}

// ---------------------------------------------------------------------------
// Key Vault
// ---------------------------------------------------------------------------
resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: keyVaultName
  location: location
  properties: {
    sku: {
      family: 'A'
      name: 'standard'
    }
    tenantId: subscription().tenantId
    enableRbacAuthorization: true
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    enabledForDeployment: false
    enabledForTemplateDeployment: false
    enabledForDiskEncryption: false
  }
}

// Secret slots — values intentionally placeholder. Owner sets them post-provision.
resource secretCommsApiKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'CommsClient--ApiKey'
  properties: {
    value: 'REPLACE_AFTER_PROVISION'
    contentType: 'text/plain'
  }
}

// Slot reserved for a cloud model-gateway API key if introduced later.
// resource secretModelGatewayKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
//   parent: keyVault
//   name: 'ModelGateway--ApiKey'
//   properties: {
//     value: 'REPLACE_AFTER_PROVISION'
//     contentType: 'text/plain'
//   }
// }

// ---------------------------------------------------------------------------
// RBAC: grant App Service managed identity Key Vault Secrets User role
// Built-in role: Key Vault Secrets User = 4633458b-17de-408a-b874-0445c86b69e6
// ---------------------------------------------------------------------------
var kvSecretsUserRoleId = '4633458b-17de-408a-b874-0445c86b69e6'

resource kvRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: keyVault
  name: guid(keyVault.id, appService.id, kvSecretsUserRoleId)
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', kvSecretsUserRoleId)
    principalId: appService.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

// ---------------------------------------------------------------------------
// Outputs
// ---------------------------------------------------------------------------
output appServiceHostName string = appService.properties.defaultHostName
output appServicePrincipalId string = appService.identity.principalId
output keyVaultUri string = keyVault.properties.vaultUri
output storageAccountName string = storageAccount.name
output dbMountPath string = dbMountPath
