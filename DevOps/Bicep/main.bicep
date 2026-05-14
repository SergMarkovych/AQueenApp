// Bicep template scaffolded for AQueenApp.
// Adjust resource names, SKUs, and parameter values before deploying.

@description('Name of the App Service hosting AQueenApp.')
param appServiceName string = 'aqueen-app'

@description('Azure region.')
param location string = resourceGroup().location

@description('Name of the App Service Plan.')
param appServicePlanName string = 'aqueen-plan'

@description('SKU for the App Service Plan.')
param appServicePlanSku string = 'B1'

@description('Application Insights resource name.')
param appInsightsName string = 'aqueen-appi'

resource appServicePlan 'Microsoft.Web/serverfarms@2023-01-01' = {
  name: appServicePlanName
  location: location
  sku: {
    name: appServicePlanSku
  }
  properties: {
    reserved: false
  }
}

resource appInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: appInsightsName
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
  }
}

resource appService 'Microsoft.Web/sites@2023-01-01' = {
  name: appServiceName
  location: location
  properties: {
    serverFarmId: appServicePlan.id
    httpsOnly: true
    siteConfig: {
      netFrameworkVersion: 'v10.0'
      appSettings: [
        {
          name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
          value: appInsights.properties.ConnectionString
        }
        {
          name: 'ASPNETCORE_ENVIRONMENT'
          value: 'Production'
        }
      ]
    }
  }
}

output appServiceHostName string = appService.properties.defaultHostName
