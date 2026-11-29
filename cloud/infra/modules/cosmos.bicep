// Azure Cosmos DB for NoSQL: estado de ms-teams, ms-applications y ms-notifications
// (plan de contingencia, fase 2: cloud/microservices/docs/despliegue/PLAN-FASE2-COSMOS.md).
//
// - Nivel gratuito: 1000 RU/s y 25 GB sin costo, 1 cuenta por suscripción. Solo se puede activar
//   AL CREAR la cuenta: si se crea sin él, hay que borrarla y recrearla.
// - Una base de datos con 1000 RU/s COMPARTIDAS entre los 3 contenedores (lo que cubre el nivel
//   gratuito). Contenedores con rendimiento propio se cobrarían aparte.
// - Sin claves: disableLocalAuth=true; las apps entran con la identidad administrada y el rol de
//   datos "Cosmos DB Built-in Data Contributor".
param location string
param name string
@description('principalId de la identidad administrada de las apps (id-teamforme).')
param dataPrincipalId string
@description('Nivel gratuito. false si la suscripción ya tiene otra cuenta con nivel gratuito.')
param enableFreeTier bool = true
param databaseName string = 'teamforme'
@minValue(400)
param sharedThroughput int = 1000

resource account 'Microsoft.DocumentDB/databaseAccounts@2024-11-15' = {
  name: name
  location: location
  kind: 'GlobalDocumentDB'
  properties: {
    databaseAccountOfferType: 'Standard'
    enableFreeTier: enableFreeTier
    disableLocalAuth: true
    consistencyPolicy: { defaultConsistencyLevel: 'Session' }
    locations: [
      { locationName: location, failoverPriority: 0, isZoneRedundant: false }
    ]
    publicNetworkAccess: 'Enabled'
    minimalTlsVersion: 'Tls12'
    // Backup periódico (predeterminado, sin costo): cada 4 h, 2 copias, almacenamiento geo-redundante.
    backupPolicy: {
      type: 'Periodic'
      periodicModeProperties: {
        backupIntervalInMinutes: 240
        backupRetentionIntervalInHours: 8
        backupStorageRedundancy: 'Geo'
      }
    }
  }
}

resource database 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases@2024-11-15' = {
  parent: account
  name: databaseName
  properties: {
    resource: { id: databaseName }
    options: { throughput: sharedThroughput }
  }
}

// Reservar y liberar cupos solo conocen el id del equipo → partición /id (lectura puntual).
resource teams 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: database
  name: 'teams'
  properties: {
    resource: {
      id: 'teams'
      partitionKey: { paths: ['/id'], kind: 'Hash' }
    }
  }
}

// GET /applications/{id} solo conoce el id → partición /id. El worker filtra por estado y vencimiento.
resource applications 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: database
  name: 'applications'
  properties: {
    resource: {
      id: 'applications'
      partitionKey: { paths: ['/id'], kind: 'Hash' }
    }
  }
}

// Lectura por usuario → partición /userId. Las notificaciones caducan a los 90 días (TTL).
resource notifications 'Microsoft.DocumentDB/databaseAccounts/sqlDatabases/containers@2024-11-15' = {
  parent: database
  name: 'notifications'
  properties: {
    resource: {
      id: 'notifications'
      partitionKey: { paths: ['/userId'], kind: 'Hash' }
      defaultTtl: 7776000
    }
  }
}

// Rol de datos integrado "Cosmos DB Built-in Data Contributor" (leer y escribir documentos).
var dataContributorRoleId = '00000000-0000-0000-0000-000000000002'

resource dataAccess 'Microsoft.DocumentDB/databaseAccounts/sqlRoleAssignments@2024-11-15' = {
  parent: account
  name: guid(account.id, dataPrincipalId, dataContributorRoleId)
  properties: {
    roleDefinitionId: '${account.id}/sqlRoleDefinitions/${dataContributorRoleId}'
    principalId: dataPrincipalId
    scope: account.id
  }
}

output name string = account.name
output endpoint string = account.properties.documentEndpoint
output databaseName string = database.name
