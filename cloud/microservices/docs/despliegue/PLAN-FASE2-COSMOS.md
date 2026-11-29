# Fase 2 · Migración del estado a Azure Cosmos DB (plan de implementación)

Continuación de [PLAN-CONTINGENCIA-DATOS.md](PLAN-CONTINGENCIA-DATOS.md), sección 4, Fase 2.

**Objetivo:** que ningún dato de negocio viva solo en memoria. Hoy cada reinicio, cada revisión
nueva o cada apagado borra equipos, postulaciones y notificaciones (escenario E1). Así ocurrió el
27/11/2026, al detener el sistema. Además, ms-teams, ms-applications y ms-notifications podrán
escalar horizontalmente, porque hoy están fijos en 1 réplica.

**Estado (29/11/2026):** **implementado en el código, sin activar en Azure.**

| Pieza | Archivo | Estado |
|---|---|---|
| Persistencia compartida (`Persistence:Provider`, `CosmosClient` con identidad, health check, utilidades de consulta y reemplazo total) | `src/TeamForMe.Shared/Persistence.cs` | Compila |
| ms-teams: `ITeamRepository`, `TeamStore` (memoria) y `CosmosTeamRepository` (reserva y liberación con patch condicional, semilla idempotente) | `src/MS.Teams/TeamRepository.cs`, `Program.cs` | Compila |
| ms-applications: `IApplicationRepository`, `CosmosApplicationRepository` (worker multirréplica con patch condicional, métrica de pendientes por consulta) | `src/MS.Applications/ApplicationRepository.cs`, `Program.cs` | Compila |
| ms-notifications: `INotificationRepository`, `CosmosNotificationRepository`, **id idempotente** `ntf-<postulación>-<estado>` (también en memoria) | `src/MS.Notifications/NotificationRepository.cs`, `Program.cs` | Compila |
| Pruebas de contrato (memoria siempre; Cosmos con `COSMOS_TEST_ENDPOINT`), 10 reservas simultáneas, idempotencia, resolución única | `tests/TeamForMe.Services.Tests/RepositoryContractTests.cs` | Compilan; se ejecutan en la CI |
| Bicep: cuenta con nivel gratuito, base compartida de 1000 RU/s, 3 contenedores, rol de datos; variables y escalado 1–3 en las apps | `cloud/infra/modules/cosmos.bicep`, `main.bicep` (`deployCosmos`), `containerapps.bicep` | `bicep build` OK |
| `infra.yml`: entrada `deploy_cosmos` (por defecto `true`) | `.github/workflows/infra.yml` | YAML válido |

Sin `Persistence:Provider` todo sigue en memoria: Docker Compose y un `deploy.yml` (que solo
cambia la imagen) se comportan igual que antes. Cosmos se activa al ejecutar **Infra**.

> **Bloqueo actual:** la suscripción *Azure for Students* está **deshabilitada** (`state: Disabled`,
> solo lectura). `az deployment group validate` responde `ReadOnlyDisabledSubscription`. Es el
> escenario **E4** del plan de contingencia: no se puede crear ni desplegar nada hasta reactivarla
> (renovación de Azure for Students o paso a pago por uso). Mientras tanto aplica el runbook R4
> (Docker Compose fuera de Azure con las imágenes de GHCR).

**Requisito previo:** fusionar antes en `master` la rama `feature/algoritmos-infraestructura-azure`
(Fase 1). La migración de datos reutiliza sus endpoints `/internal/export` e `/internal/import`.

---

## 1. Decisiones

| Tema | Decisión | Motivo |
|---|---|---|
| Motor | **Cosmos DB for NoSQL, cuenta con nivel gratuito** (`enableFreeTier: true`) | 1000 RU/s y 25 GB gratis de por vida, 1 cuenta por suscripción. Solo se puede activar **al crear** la cuenta. No hay cuentas de Cosmos en la suscripción (comprobado), así que el cupo gratuito está disponible |
| Rendimiento | **Una base de datos `teamforme` con 1000 RU/s compartidas** entre los 3 contenedores | El nivel gratuito cubre exactamente una base de datos compartida de 1000 RU/s. Más contenedores con rendimiento propio sí se cobrarían |
| Serverless | **No** | El nivel gratuito no aplica a cuentas serverless. Queda solo como alternativa (sección 7) |
| Autenticación | **Identidad administrada `id-teamforme` + RBAC de datos** (*Cosmos DB Built-in Data Contributor*). `disableLocalAuth: true` | Igual que con Key Vault: sin claves ni cadenas de conexión. Las apps ya tienen la identidad asignada (comprobado en `ms-teams`), y en el entorno Express funciona |
| Consistencia | `Session` | Valor por defecto: cada réplica lee sus propias escrituras. La reserva de cupo no depende de ella, porque es una escritura condicional |
| Región | `centralus` (la del entorno `teamforme-env-cus`) | Latencia mínima y está en la política de regiones permitidas |
| Backup | Periódico, el predeterminado (cada 4 h, 2 copias) | Sin costo adicional. El continuo (restauración a un punto en el tiempo) se evalúa aparte: **verifica su precio** antes de activarlo |
| Local y pruebas | Se mantiene la implementación **en memoria**, elegida por configuración | `docker compose` y las pruebas siguen sin depender de Azure |

## 2. Modelo de datos

| Contenedor | Clave de partición | Documento | Notas |
|---|---|---|---|
| `teams` | `/id` | `TeamState` (`id`, `eventId`, `name`, `tag`, `capacity`, `filled`, `isPrivate`, `members`, `alwaysRejects`) | `/teams/{teamId}/reserve` solo recibe el `teamId`. Con `/id` la reserva es una lectura o escritura puntual (1 partición). `GET /events/{eventId}/teams` pasa a ser una consulta entre particiones, aceptable con decenas de equipos |
| `applications` | `/id` | `ApplicationModel` + `dueAt` + `alwaysRejects` | `GET /applications/{id}` solo tiene el id. Índice compuesto `(status, dueAt)` para el worker |
| `notifications` | `/userId` | `NotificationModel` | `GET /users/{userId}/notifications` consulta una sola partición. TTL por defecto de 90 días (`defaultTtl: 7776000`) |

> El plan original proponía `/eventId` y `/teamId`. Se cambia a `/id` porque las operaciones
> calientes (reservar, liberar, consultar una postulación) solo conocen el id del documento.

## 3. Cambios de código

### 3.1 Paquete y configuración compartida (`TeamForMe.Shared`)
- Agregar `Microsoft.Azure.Cosmos` (3.x estable) a `Directory.Packages`/csproj.
- Nuevo `Persistence.cs` con `builder.AddTeamForMePersistence()`:
  - `Persistence:Provider` = `Memory` (por defecto) o `Cosmos`.
  - Con `Cosmos`, registra un `CosmosClient` singleton:
    - Endpoint en `Cosmos:Endpoint`.
    - Credencial `DefaultAzureCredential`, con el `AZURE_CLIENT_ID` que las apps ya reciben.
    - Serializador System.Text.Json en camelCase (`UseSystemTextJsonSerializerWithOptions`).
  - `Cosmos:Database` = `teamforme`.
- Health check `/health/ready` que hace una lectura barata al contenedor. Si Cosmos no responde,
  la réplica deja de recibir tráfico en lugar de devolver 500.

### 3.2 ms-teams
- Extraer `ITeamRepository`: `ByEvent`, `Find`, `Reserve`, `Release`, `Snapshot`, `Restore`.
  `TeamStore` actual pasa a `MemoryTeamRepository`, sin cambios de lógica.
- `CosmosTeamRepository`:
  - **Reserva atómica en una sola llamada**: `PatchItemAsync` con
    `PatchOperation.Increment("/filled", 1)` y
    `FilterPredicate = "FROM c WHERE c.filled < c.capacity"`.
    - 200 → reservado.
    - 412 → `Full`.
    - 404 → `NotFound`.
  - Si el filtro con `Increment` no se comporta como se espera en la versión del SDK (lo
    documentado combina filtro e incremento en el ejemplo de transacciones), se usa la alternativa:
    leer → `ReplaceItemAsync` con `IfMatchEtag` → reintentar si hay 412.
  - **Liberar:** `Increment("/filled", -1)` con `FilterPredicate = "FROM c WHERE c.filled > 0"`.
    Un 412 aquí significa que ya estaba en 0 y se trata como éxito.
  - **Métricas:** los gauges `seats_filled` y `seats_capacity` se actualizan con el documento que
    devuelve la escritura. Con varias réplicas, cada una publica su última vista; Prometheus toma el
    máximo por `team_id` en el dashboard.
- **Semilla:** al arrancar, si el contenedor está vacío, se insertan los 5 equipos con
  `CreateItemAsync`, ignorando 409. Así es idempotente aunque arranquen varias réplicas a la vez.

### 3.3 ms-applications
- `IApplicationRepository`: `Add`, `Find`, `DuePending(now)`, `TryResolve(entry, status)`,
  `CountPending`, `Snapshot`, `Restore`.
- `TryResolve` en Cosmos: `PatchItemAsync` con `Set("/status", status)` y
  `FilterPredicate = "FROM c WHERE c.status = 'pending'"`.
  - Con varias réplicas, todas ven la misma postulación vencida, pero **solo una gana**; las demás
    reciben 412 y la saltan.
  - Así se mantiene "exactamente un aviso y una liberación por postulación".
- `DuePending`: consulta
  `SELECT * FROM c WHERE c.status = 'pending' AND c.dueAt <= @now`, limitada a 50 por ciclo.
- **Métrica `applications_pending`:** se calcula con `SELECT VALUE COUNT(1) …` cada 15 s, no con
  `Inc`/`Dec` en memoria, que con varias réplicas daría valores distintos.
- **Costo del worker:** consulta cada 1 s × réplicas. A ~3 RU por consulta vacía, son ~3 RU/s por
  réplica, holgado dentro de 1000 RU/s. Si se escala a muchas réplicas, subir el intervalo a 2–5 s.

### 3.4 ms-notifications
- `INotificationRepository`: `Add`, `ForUser`, `Snapshot`, `Restore`.
- **Id determinista** `ntf-<applicationId>-<status>`: si ms-applications reintenta el aviso,
  `CreateItemAsync` devuelve 409 y se responde como creado (idempotente). Hoy un reintento
  duplicaría la notificación.
- `ForUser`: `SELECT * FROM c WHERE c.userId = @u ORDER BY c.createdAt DESC`, en una sola partición.

### 3.5 Copias de seguridad (se mantienen)
- `/internal/export` lee todo el contenedor (`SELECT * FROM c`) y devuelve el mismo
  `BackupEnvelope<T>`.
- `/internal/import` valida igual que hoy y luego:
  1. Hace upsert de cada ítem de la copia.
  2. Borra los documentos que no están en la copia.

  El resultado es el mismo "reemplazo total" que en memoria, sin una transacción entre
  particiones. Por eso el runbook pide hacerlo con el tráfico detenido.
- `backup.yml` y `restore.ps1` **no cambian**: siguen siendo la copia fuera de Azure (E4).

## 4. Infraestructura (Bicep)

Nuevo `cloud/infra/modules/cosmos.bicep`, llamado desde `main.bicep`:

| Recurso | Propiedades clave |
|---|---|
| `Microsoft.DocumentDB/databaseAccounts` `cosmos-teamforme-<sufijo>` | `kind: GlobalDocumentDB`, `enableFreeTier: true`, `disableLocalAuth: true`, una región (`centralus`), `consistencyPolicy: Session`, `publicNetworkAccess: Enabled` |
| `sqlDatabases` `teamforme` | `options.throughput: 1000` (compartido) |
| `containers` `teams`, `applications`, `notifications` | Claves de partición de la sección 2. `applications` con índice compuesto `(status ASC, dueAt ASC)`. `notifications` con `defaultTtl: 7776000` |
| `sqlRoleAssignments` | Rol `00000000-0000-0000-0000-000000000002` (Built-in Data Contributor) para el `principalId` de `id-teamforme`, con alcance la cuenta |

Cambios en `containerapps.bicep`:
- Variables de entorno de los 3 servicios:
  - `Persistence__Provider=Cosmos`
  - `Cosmos__Endpoint=<documentEndpoint>`
  - `Cosmos__Database=teamforme`
- Escalado de ms-teams, ms-applications y ms-notifications: `minReplicas 1 → maxReplicas 3`, con
  regla HTTP de 50 solicitudes concurrentes.

Docker Compose: sin cambios (`Persistence__Provider` no definido = memoria).

## 5. Migración de los datos

Los datos actuales ya se perdieron con el apagado: la migración parte de la semilla. El
procedimiento sirve también para cualquier migración futura:

1. **Encender** el sistema (start de las 9 apps) y **desplegar la Fase 1** (`master`).
2. **Exportar** con *Actions → Backup · datos → Run workflow* y descargar el artefacto
   `backup-<fecha>`. Es el punto de retorno.
3. **Detener el tráfico:** stop del `gateway` para que no entren postulaciones durante el cambio.
4. **Infra** (`infra.yml`) crea la cuenta de Cosmos, la base, los contenedores y el rol.
   Las apps siguen en memoria.
5. **Desplegar la Fase 2** con `Persistence__Provider=Cosmos`. Cada servicio arranca, encuentra
   su contenedor vacío e inserta la semilla.
6. **Restaurar:**
   `./cloud/scripts/backup/restore.ps1 -BackupDir <carpeta> -Domain <dominio>`. Reemplaza la
   semilla por los datos exportados en el paso 2.
7. **Verificar** (sección 6) y **encender el gateway**.
8. **Rollback:** volver a la imagen anterior con `Persistence__Provider` vacío y restaurar la misma
   copia. Los datos en Cosmos quedan intactos para reintentar.

## 6. Pruebas y criterios de terminado

| Prueba | Dónde | Criterio |
|---|---|---|
| Contrato de repositorios (mismas pruebas para Memoria y Cosmos) | `TeamForMe.Services.Tests` | Memoria en cada CI. Cosmos con `COSMOS_TEST_ENDPOINT` definido (manual o job opcional) |
| **10 reservas simultáneas al último cupo** | Igual, contra Cosmos | Exactamente 1 `Reserved`, 9 `Full`; `filled == capacity` |
| Worker con 3 réplicas | Pruebas manuales en Azure (`maxReplicas 3`, carga con `hey`/k6) | Cada postulación vencida se resuelve **una vez**: 1 notificación y como mucho 1 liberación |
| Persistencia | Azure | Tras reiniciar las 3 apps (o stop/start), `GET /api/events/evt-hackcloud-2026/teams` y las postulaciones creadas antes siguen iguales |
| Export/import sobre Cosmos | `backup.ps1` + `restore.ps1` | Ida y vuelta sin diferencias (comparación de los JSON) |
| Seguridad | Azure | `disableLocalAuth=true`: las claves de cuenta no funcionan. Solo `id-teamforme` y el administrador acceden |
| Costo | Cost Management | Cosmos en 0 USD tras 7 días (dentro del nivel gratuito) |

El emulador de Cosmos para Linux (`vnext-preview`) **no** se usa en CI hasta comprobar que admite
`FilterPredicate`. Las pruebas contra Cosmos se ejecutan contra la cuenta real, en una base
`teamforme-tests` aparte.

## 7. Riesgos y alternativas

| Riesgo | Mitigación |
|---|---|
| La suscripción de estudiante rechaza crear Cosmos DB en la región (capacidad o política; hay casos reportados) | Primer paso del plan: `az cosmosdb create` de prueba en `centralus`. Si falla, probar otra región permitida (`eastus`, `canadacentral`, `mexicocentral`). Si todas fallan, usar la **alternativa B** |
| Se crea la cuenta sin `enableFreeTier` | No se puede activar después: borrar y recrear antes de cargar datos. Bicep lo fija |
| Superar 1000 RU/s (escalado, worker agresivo) | Cosmos responde 429 y el SDK reintenta solo. Alertas de RU consumidas en Azure Monitor; intervalo del worker configurable |
| Cosmos no disponible | Health check `/health/ready`: las réplicas salen de rotación. Backup diario de la Fase 1 fuera de Azure (E4) |
| Suscripción suspendida (E4) | Sin cambios respecto a la Fase 1: compose local o fuera de Azure + `restore.ps1` con el último artefacto |

**Alternativa B · Azure Table Storage** (en la cuenta `stteamformebk*` que ya crea la Fase 1):
- Costo casi nulo y sin restricciones de cupo.
- Admite concurrencia optimista con ETag: la reserva sería leer → `UpdateEntity` con `IfMatch` →
  reintentar.
- Menos consultas (sin índices compuestos), suficientes para estos volúmenes.
- Las interfaces de repositorio de la sección 3 son las mismas, así que cambiar de motor solo afecta
  a la implementación.

**Alternativa C · Cosmos serverless:** sin nivel gratuito, se paga por RU consumida (centavos al
mes con este tráfico). Solo si se usa la cuenta gratuita para otra cosa.

## 8. Orden de trabajo y estimación

| # | Paso | Rama / PR | Estimación |
|---|---|---|---|
| 0 | Fusionar la Fase 1 y comprobar la creación de Cosmos en la región (riesgo 1) | — | 0,5 h |
| 1 | `TeamForMe.Shared`: persistencia, cliente, health check | `feature/fase2-cosmos` | 2 h |
| 2 | ms-teams: repositorio, reserva condicional, semilla, pruebas de contrato y concurrencia | igual | 3 h |
| 3 | ms-applications: repositorio, worker multirréplica, métrica por consulta | igual | 3 h |
| 4 | ms-notifications: repositorio, id idempotente, TTL | igual | 1,5 h |
| 5 | Bicep `cosmos.bicep` + variables y escalado en `containerapps.bicep`; what-if | igual | 2 h |
| 6 | Documentación (`ms-*.md`, este plan, sistema lanzado) y tablero 12 del diseño | igual | 1 h |
| 7 | Migración en Azure (sección 5) y pruebas de la sección 6 | — | 1,5 h |

Total aproximado: **14–15 h**. Pasos 2–4 independientes entre sí una vez hecho el 1.

## Referencias
- [Nivel gratuito de Azure Cosmos DB](https://learn.microsoft.com/en-us/azure/cosmos-db/free-tier)
- [Actualización parcial de documentos (patch condicional)](https://learn.microsoft.com/en-us/azure/cosmos-db/partial-document-update-getting-started)
- [`PatchItemRequestOptions.FilterPredicate`](https://learn.microsoft.com/en-us/dotnet/api/microsoft.azure.cosmos.patchitemrequestoptions.filterpredicate?view=azure-dotnet)
- [Cosmos DB en suscripciones Azure for Students (Q&A)](https://learn.microsoft.com/en-us/answers/questions/1184994/how-can-i-provision-cosmosdb-on-a-azure-for-studen)
