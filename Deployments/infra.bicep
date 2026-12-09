@description('The location of the resources')
param location string = resourceGroup().location

@description('The resource name of the key vault')
param vaultName string

@description('The resource name of the function app')
param functionAppName string

@description('The resource name of the storage account for the function app')
param storageAccountName string

@description('The resource name of the API connection')
param apicName string

@description('The resource name of the logic app')
param logicAppName string

@description('The YNAB personal access token. Set it for the first deploy or to change it; otherwise leave it out, and the vault keeps its value.')
@secure()
param ynabAccessToken string = ''

@description('The SMTP2GO API key. Set it for the first deploy or to change it; otherwise leave it out, and the vault keeps its value.')
@secure()
param smtp2GoApiKey string = ''

@description('The SMTP2GO sender address. Set it for the first deploy or to change it; otherwise leave it out, and the vault keeps its value.')
@secure()
param smtp2GoEmailAddress string = ''

@description('The email addresses to send to the function (used by logic app).')
param toEmailAddresses array


// Flex Consumption (since 2026-12-08; a Windows Consumption plan, Y1, before). On Y1 the app's
// content lived on a file share that only an account key could reach; on Flex the code is a
// package in a blob container, and the app reaches storage with its identity, so the storage
// account takes no keys.
resource hostingPlan 'Microsoft.Web/serverfarms@2024-04-01' = {
  name: '${functionAppName}-plan'
  location: location
  kind: 'functionapp'
  sku: {
    tier: 'FlexConsumption'
    name: 'FC1'
  }
  properties: {
    reserved: true
  }
}

resource functionApp 'Microsoft.Web/sites@2024-04-01' = {
  name: functionAppName
  location: location
  kind: 'functionapp,linux'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: hostingPlan.id
    httpsOnly: true
    siteConfig: {
      minTlsVersion: '1.2'
      ftpsState: 'Disabled'
      appSettings: [
        {
          name: 'AzureWebJobsStorage__accountName'
          value: storageAccount.name
        }
        {
          name: 'APPLICATIONINSIGHTS_CONNECTION_STRING'
          value: applicationInsights.properties.ConnectionString
        }
        {
          name: 'YNAB_ACCESS_TOKEN'
          value: '@Microsoft.KeyVault(VaultName=${vault.name};SecretName=YnabAccessToken)'
        }
        {
          name: 'SMTP2GO_API_KEY'
          value: '@Microsoft.KeyVault(VaultName=${vault.name};SecretName=Smtp2GoApiKey)'
        }
        {
          name: 'SMTP2GO_EMAIL_ADDRESS'
          value: '@Microsoft.KeyVault(VaultName=${vault.name};SecretName=Smtp2GoEmailAddress)'
        }
      ]
    }
    functionAppConfig: {
      deployment: {
        storage: {
          type: 'blobContainer'
          value: '${storageAccount.properties.primaryEndpoints.blob}${deploymentContainer.name}'
          authentication: {
            type: 'SystemAssignedIdentity'
          }
        }
      }
      scaleAndConcurrency: {
        // One a day, from the Logic App.
        maximumInstanceCount: 1
        instanceMemoryMB: 2048
      }
      runtime: {
        name: 'dotnet-isolated'
        version: '10.0'
      }
    }
  }
}

// Deploys sign in with Entra (az functionapp deployment), so the publishing username and password
// Azure makes by default are turned off, for FTP and for the SCM (Kudu) site.
resource scmBasicAuth 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = {
  parent: functionApp
  name: 'scm'
  properties: {
    allow: false
  }
}

resource ftpBasicAuth 'Microsoft.Web/sites/basicPublishingCredentialsPolicies@2024-04-01' = {
  parent: functionApp
  name: 'ftp'
  properties: {
    allow: false
  }
}

resource storageAccount 'Microsoft.Storage/storageAccounts@2022-05-01' = {
  name: storageAccountName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  sku: {
    name: 'Standard_LRS'
  }
  kind: 'StorageV2'
  properties: {
    supportsHttpsTrafficOnly: true
    defaultToOAuthAuthentication: true
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    // No account keys: the app reaches its storage with its identity.
    allowSharedKeyAccess: false
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2022-05-01' existing = {
  parent: storageAccount
  name: 'default'
}

// Where the code goes: deploy-code.sh uploads the package here, and the app reads it from here.
resource deploymentContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2022-05-01' = {
  parent: blobService
  name: 'app-package'
}

// The app's identity reaches its storage (the host's own blobs and the package) as Blob Data Owner.
resource storageBlobDataOwner 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storageAccount.id, functionApp.id, 'b7e6dc6d-f1e8-4753-8033-0f276bb0955b')
  scope: storageAccount
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b7e6dc6d-f1e8-4753-8033-0f276bb0955b')
    principalId: functionApp.identity.principalId
    principalType: 'ServicePrincipal'
  }
}

resource logAnalyticsWorkspace 'Microsoft.OperationalInsights/workspaces@2021-06-01' = {
  name: '${functionAppName}-logs'
  location: location
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
    // At most 0.1 GB a day: a normal day is about 0.5 MB, and a key-less request is refused but
    // still logged, so a flood of them would otherwise be billed by the gigabyte without limit.
    workspaceCapping: {
      dailyQuotaGb: json('0.1')
    }
  }
}

resource applicationInsights 'Microsoft.Insights/components@2020-02-02' = {
  name: functionAppName
  location: location
  kind: 'web'
  properties: {
    Application_Type: 'web'
    Request_Source: 'rest'
    WorkspaceResourceId: logAnalyticsWorkspace.id
  }
}

resource vault 'Microsoft.KeyVault/vaults@2021-11-01-preview' = {
  name: vaultName
  location: location
  properties: {
    accessPolicies: []
    enableRbacAuthorization: true
    softDeleteRetentionInDays: 90
    enabledForDeployment: false
    enabledForDiskEncryption: false
    enabledForTemplateDeployment: false
    tenantId: subscription().tenantId
    sku: {
      name: 'standard'
      family: 'A'
    }
    networkAcls: {
      defaultAction: 'Allow'
      bypass: 'AzureServices'
    }
  }
}

// The app's secrets, written only when the parameter file sets them (the first deploy, or to change
// one). They used to be required and were written on every deploy, so a parameter file older
// than the vault put an old value back (Smtp2GoEmailAddress, found 2026-12-08). Set them in the
// vault directly otherwise (az keyvault secret set). FunctionAppKey, the key the Logic App calls
// the function with, is copied from the app by deploy-code.sh, since the key exists only once the
// code is running.
resource vaultSecretYnabAccessToken 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(ynabAccessToken)) {
  parent: vault
  name: 'YnabAccessToken'
  properties: {
    value: ynabAccessToken
  }
}

resource vaultSecretSmtp2GoApiKey 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(smtp2GoApiKey)) {
  parent: vault
  name: 'Smtp2GoApiKey'
  properties: {
    value: smtp2GoApiKey
  }
}

resource vaultSecretSmtp2GoEmailAddress 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = if (!empty(smtp2GoEmailAddress)) {
  parent: vault
  name: 'Smtp2GoEmailAddress'
  properties: {
    value: smtp2GoEmailAddress
  }
}

resource apiConnectionKeyVault 'Microsoft.Web/connections@2016-06-01' = {
  name: apicName
  location: resourceGroup().location
  properties: {
    displayName: 'Key Vault Connector'
    api: {
      id: '/subscriptions/${subscription().subscriptionId}/providers/Microsoft.Web/locations/${resourceGroup().location}/managedApis/keyvault'
    }
    parameterValueType: 'Alternative'
    alternativeParameterValues: {
      vaultName: vaultName
    }
  }
}

resource stg 'Microsoft.Logic/workflows@2019-05-01' = {
  name: logicAppName
  location: location
  identity: {
    type: 'SystemAssigned'
  }
  tags: {
    displayName: logicAppName
  }
  properties: {
    definition: {
      '$schema': 'https://schema.management.azure.com/providers/Microsoft.Logic/schemas/2016-06-01/workflowdefinition.json#'
      contentVersion: '1.0.0.0'
      parameters: {
        '$connections': {
          defaultValue: {}
          type: 'Object'
        }
      }
      triggers: {
        recurrence: {
          recurrence: {
            frequency: 'Day'
            interval: '1'
            schedule: {
              hours: [
                9
              ]
              minutes: [
                0
              ]
            }
            timeZone: 'Pacific Standard Time'
          }
          type: 'Recurrence'
        }
      }
      actions: {
        Get_secret: {
          runAfter: {}
          type: 'ApiConnection'
          inputs: {
            host: {
              connection: {
                name: '@parameters(\'$connections\')[\'keyvault\'][\'connectionId\']'
              }
            }
            method: 'get'
            path: '/secrets/@{encodeURIComponent(\'FunctionAppKey\')}/value'
          }
        }
        HTTP: {
          runAfter: {
            Get_secret: [
              'Succeeded'
            ]
          }
          type: 'Http'
          inputs: {
            uri: 'https://${functionApp.properties.defaultHostName}/api/IncomingMessage'
            method: 'POST'
            headers: {
              'x-functions-key': '@{body(\'Get_secret\')?[\'value\']}'
            }
            body: {
              isDemo: false
              emailAddresses: toEmailAddresses
              categoryNames: [
                'Discretionary'
                'Groceries'
                'Unplanned'
              ]
            }
          }
          runtimeConfiguration: {
            contentTransfer: {
              transferMode: 'Chunked'
            }
          }
        }
      }
    }
    parameters: {
      '$connections': {
        value: {
          keyvault: {
            id: '/subscriptions/${subscription().subscriptionId}/providers/Microsoft.Web/locations/${location}/managedApis/keyvault'
            connectionId: '/subscriptions/${subscription().subscriptionId}/resourceGroups/${resourceGroup().name}/providers/Microsoft.Web/connections/${apicName}'
            connectionName: apicName
            connectionProperties: {
              authentication: {
                type: 'ManagedServiceIdentity'
              }
            }
          }
        }
      }
    }
  }
}
