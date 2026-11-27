// Almacenamiento de copias de seguridad (plan de contingencia, fase 1).
// El workflow backup.yml sube aquí, cada día, el export de los servicios con estado.
// La copia que sobrevive a una caída total de Azure es el artefacto de GitHub; esta es la copia
// rápida dentro de Azure, para restaurar sin salir de la nube.
param location string
param name string
@description('Días que se conserva cada copia antes de borrarse automáticamente.')
param retentionDays int = 30

resource account 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: name
  location: location
  kind: 'StorageV2'
  // LRS: el costo mínimo. Las copias son de pocos KB y existe la copia fuera de Azure (GitHub).
  sku: { name: 'Standard_LRS' }
  properties: {
    accessTier: 'Cool'
    allowBlobPublicAccess: false
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
  }
}

resource blobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = {
  parent: account
  name: 'default'
  properties: {
    // Una copia borrada por error se puede recuperar durante 7 días.
    deleteRetentionPolicy: { enabled: true, days: 7 }
  }
}

resource container 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = {
  parent: blobService
  name: 'backups'
  properties: { publicAccess: 'None' }
}

resource lifecycle 'Microsoft.Storage/storageAccounts/managementPolicies@2023-05-01' = {
  parent: account
  name: 'default'
  properties: {
    policy: {
      rules: [
        {
          name: 'borrar-copias-antiguas'
          enabled: true
          type: 'Lifecycle'
          definition: {
            filters: { blobTypes: ['blockBlob'], prefixMatch: ['backups/'] }
            actions: { baseBlob: { delete: { daysAfterModificationGreaterThan: retentionDays } } }
          }
        }
      ]
    }
  }
}

output name string = account.name
