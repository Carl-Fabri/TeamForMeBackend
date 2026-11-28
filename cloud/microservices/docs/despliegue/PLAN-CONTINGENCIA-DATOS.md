# Plan de contingencia para la persistencia de datos

**Objetivo:** que una caída de Azure (una app, una región o toda la suscripción) o de otro servicio
del que dependemos (GitHub, registros de imágenes, Key Vault, CDNs) no signifique perder los datos
de TeamForMe, y saber exactamente cómo recuperar el servicio.

Estado de partida verificado el **2026-11-26** en `rg-teamforme`.

## 1. Conceptos y objetivos
- **RPO** (*Recovery Point Objective*): cuántos datos podemos perder, medido en tiempo.
- **RTO** (*Recovery Time Objective*): cuánto puede tardar el servicio en volver.

| Nivel | RPO objetivo | RTO objetivo | Cuándo se alcanza |
|---|---|---|---|
| Hoy | **Ilimitado**: todo se pierde al reiniciar | 5–10 min (la app vuelve, vacía) | — |
| Fase 1 | 24 h | 1 h | Copias de seguridad diarias fuera de Azure |
| Fase 2 | ≤ 1 h (≤ 5 min con backup continuo) | 30 min | Base de datos administrada con backup automático |
| Fase 3 | ≤ 1 h | 1–2 h, en otra región u otro proveedor | Plan de recuperación en región secundaria o fuera de Azure |

## 2. Inventario de datos y protección actual

| Dato | Dónde vive hoy | Criticidad | Protección actual | Riesgo |
|---|---|---|---|---|
| **Equipos y cupos ocupados** (`TeamStore`) | Memoria de `ms-teams` | **Alta** | Ninguna | Se pierde al reiniciar o redesplegar la app |
| **Postulaciones** (`ApplicationStore`) | Memoria de `ms-applications` | **Alta** | Ninguna | Igual |
| **Notificaciones** (`NotificationStore`) | Memoria de `ms-notifications` | Media | Ninguna | Igual |
| Catálogo de eventos y usuarios | Código (datos semilla de `ms-events`, `ms-users`) | Media | Git, en 2 repositorios de GitHub | Bajo: viajan con la imagen |
| Secretos (`Internal--ApiKey`, `grafana-admin-password`) | Key Vault `kv-teamforme-wilb7d` + `cloud/infra/secrets.local.json` (tu PC) | **Alta** | Borrado suave de 7 días; **sin** protección contra purga; copia local sin cifrar | Si se purga el vault y se pierde la PC, hay que regenerarlos |
| Imágenes de contenedor | ACR `acrteamformewilb7d` (Basic, solo Central US) y `acrteamforme93140` | Media | Se pueden reconstruir desde el código | Sin registro secundario: si ACR no está disponible, no se puede desplegar sin reconstruir |
| Infraestructura | Bicep en el repositorio TeamForMeBackend | Alta | Git | Bajo: reproducible |
| Métricas (Prometheus) | Disco del contenedor, sin volumen | Baja | Ninguna | Se pierden al reiniciar |
| Logs | Log Analytics (30 días, tope de 0,5 GB/día) | Baja | Retención de Azure | Bajo |
| Dashboards de Grafana | Imagen (aprovisionados como código) | Baja | Git | Bajo |

**Conclusión:** el código, la infraestructura y los dashboards ya son recuperables desde Git. El
punto débil son los **datos de negocio**: hoy no se persisten en ningún lado.

## 3. Escenarios de falla

| # | Escenario | Probabilidad | Impacto hoy | Respuesta (sección) |
|---|---|---|---|---|
| E1 | Se reinicia una réplica o se publica una revisión nueva de `ms-teams`/`ms-applications`/`ms-notifications` | **Alta**: ocurre en cada despliegue | Se pierden todas las postulaciones y los cupos | Fase 2 · runbook R1 |
| E2 | Despliegue defectuoso o datos corrompidos por un error | Media | Servicio caído o datos incorrectos | R2 |
| E3 | Caída de Container Apps en Central US | Baja | Sistema caído | Fase 3 · R3 |
| E4 | **Suscripción suspendida** (crédito de Azure for Students agotado o vencido) | **Media**: depende del crédito | Todo Azure detenido; datos y secretos inaccesibles | Fase 1 + Fase 3 · R4 |
| E5 | Key Vault borrado o inaccesible | Baja | Los microservicios no arrancan (fallan al leer secretos) | R5 |
| E6 | ACR no disponible o borrado | Baja | No se puede desplegar ni escalar a réplicas nuevas | R6 |
| E7 | GitHub caído (Actions o repositorios) | Baja | No hay CI/CD; el sistema sigue corriendo | R7 |
| E8 | Entra ID / OIDC falla (el login de GitHub en Azure falla) | Baja | No hay despliegues automáticos | R7 |
| E9 | Caen MCR, Docker Hub o npm (imágenes base, dependencias) | Baja | Los builds fallan; lo desplegado sigue | Imágenes ya publicadas en dos registros (Fase 1) |
| E10 | Caen jsDelivr (Scalar en `/docs`) u OpenStreetMap (mapa) | Baja | Sin `/docs` o sin mapa; el resto funciona | Degradación aceptada: el mapa ya está aislado con `catch` |
| E11 | Borrado accidental del grupo de recursos | Baja | Todo perdido en Azure | R4 (reconstrucción) |

## 4. Estrategia por fases

### Fase 1 · Copias fuera de Azure (costo 0, inmediata)
Objetivo: que **una caída total de Azure (E4, E11) no se lleve los datos ni la capacidad de volver
a desplegar**.

| Acción | Cómo | Protege contra |
|---|---|---|
| 1.1 Endpoint de exportación en cada servicio con estado | `GET /internal/export` (protegido con `X-Internal-Key`) que devuelve el estado completo en JSON; `POST /internal/import` para restaurarlo | E1, E2, E4 |
| 1.2 Backup programado | Workflow `backup.yml` en GitHub Actions (`schedule: cron '0 6 * * *'`, más ejecución manual): llama a los 3 `export` y guarda los JSON **como artefacto de GitHub** (retención de 90 días) y en Azure Blob Storage | E1, E2, E4 (copia fuera de Azure) |
| 1.3 Segundo registro de imágenes | Los workflows de despliegue también publican en **GitHub Container Registry** (`ghcr.io/carl-fabri/...`), gratis para repositorios públicos | E6, E9, E4 |
| 1.4 Protección contra purga en Key Vault | `az keyvault update -n kv-teamforme-wilb7d --enable-purge-protection true` (irreversible: el vault no se puede purgar antes de 7 días) | E5 |
| 1.5 Copia cifrada de los secretos | Guardar `secrets.local.json` en un gestor de contraseñas (no en Git, no en texto plano); ya están también en GitHub Secrets | E5, E4 |
| 1.6 Alertas de crédito | Presupuesto de 20 USD con avisos al 50/80/100 % en Cost Management | E4 (verlo venir) |

#### Estado de la Fase 1: implementada en el código
| Acción | Implementación | Qué falta para que esté activa |
|---|---|---|
| 1.1 | `GET/POST /internal/export` y `/internal/import` en `ms-teams`, `ms-applications` y `ms-notifications`. Formato común `BackupEnvelope<T>` (`TeamForMe.Shared/BackupEnvelope.cs`): servicio, versión de formato, fecha e ítems. La importación valida la copia (servicio, versión, aforo, ids y estados) y responde 400 si no es válida. Pruebas en `tests/TeamForMe.Services.Tests` | Desplegar el backend (push a `master`) |
| 1.2 | `.github/workflows/backup.yml`: diario a las 06:00 UTC y manual. Guarda el **artefacto `backup-<fecha>`** (90 días) y, si existe la cuenta, una copia en `stteamformebk*/backups/<fecha>/` (30 días). Scripts reutilizables: `cloud/scripts/backup/backup.ps1` y `restore.ps1` (modos `-Domain` para Azure y `-ComposeNetwork` para Docker Compose) | Desplegar el backend; la cuenta de almacenamiento se crea en la próxima ejecución de **Infra** |
| 1.3 | Los workflows de despliegue de los dos repositorios publican además en `ghcr.io/carl-fabri/teamforme-<componente>:<tag>` | El próximo despliegue. Para hacer pull sin autenticación, marcar los paquetes como públicos en GitHub (*Packages → Package settings → Change visibility*) |
| 1.4 | `enablePurgeProtection: true` en `cloud/infra/modules/keyvault.bicep` | La próxima ejecución de **Infra**. Es **irreversible**, y por eso R5 usa `az keyvault recover` en lugar de recrear el vault |
| 1.5 | — (manual) | Guardar `cloud/infra/secrets.local.json` en un gestor de contraseñas |
| 1.6 | — (manual) | Crear el presupuesto en *Cost Management → Budgets* |

Uso rápido:
```powershell
$env:INTERNAL_API_KEY = (Get-Content cloud\infra\secrets.local.json | ConvertFrom-Json).internalApiKey
```
```powershell
./cloud/scripts/backup/backup.ps1 -Domain greenfield-b6549157.centralus.azurecontainerapps.io
```
```powershell
./cloud/scripts/backup/restore.ps1 -BackupDir backups\<fecha> -Domain greenfield-b6549157.centralus.azurecontainerapps.io
```

### Fase 2 · Persistencia real (la que elimina E1)
Mover el estado de memoria a una base de datos administrada con backup automático. Plan detallado de implementación: [PLAN-FASE2-COSMOS.md](PLAN-FASE2-COSMOS.md).

**Opción recomendada: Azure Cosmos DB for NoSQL (nivel gratuito).**

| Criterio | Cosmos DB for NoSQL | Azure Database for PostgreSQL Flexible (B1ms) |
|---|---|---|
| Costo con Azure for Students | Nivel gratuito: 1000 RU/s y 25 GB por cuenta (una por suscripción) | Puede entrar en la oferta gratuita de 12 meses; luego se paga |
| Encaje con el modelo | Documentos JSON iguales a los modelos actuales (`TeamModel`, `ApplicationModel`) | Requiere esquema y migraciones |
| Concurrencia del aforo | Actualización condicional con **ETag** (concurrencia optimista) | `UPDATE … WHERE filled < capacity RETURNING …` |
| Backup | Automático: periódico (por defecto cada 4 h, 2 copias en almacenamiento geo-redundante) o **continuo** con restauración a un punto en el tiempo (7 días) | Automático, restauración a un punto en el tiempo (7 días) |
| Multi-región | Se agrega una región de lectura o escritura con un clic (con costo) | Réplica de lectura en otra región (con costo) |

Verifica los precios vigentes en la calculadora de Azure antes de activar los niveles con costo.

Diseño:

| Contenedor | Clave de partición | Documento |
|---|---|---|
| `teams` | `/eventId` | `TeamModel` + `filled` (con `_etag` para la reserva) |
| `applications` | `/teamId` | `ApplicationModel` (+ `dueAt` para el worker) |
| `notifications` | `/userId` | `NotificationModel` (TTL opcional de 90 días) |

Cambios de código:
1. `TeamStore`, `ApplicationStore` y `NotificationStore` pasan a una interfaz con dos
   implementaciones: **memoria** (desarrollo y pruebas) y **Cosmos** (producción), elegida por configuración.
2. La reserva de cupo deja de usar `lock` y pasa a ser: leer el equipo → si `filled < capacity`,
   reemplazarlo con `IfMatchEtag` → si hay conflicto (412), reintentar. Así se mantiene la garantía
   probada de "10 postulaciones simultáneas al último cupo → 1 aceptada".
3. La cadena de conexión no se usa: los servicios se autentican con la identidad `id-teamforme` y
   el rol *Cosmos DB Built-in Data Contributor*.
4. Con el estado fuera de la memoria, `ms-teams`, `ms-applications` y `ms-notifications` **pueden
   escalar horizontalmente** (hoy están fijos en 1 réplica).
5. El worker de resolución se mantiene: busca en `applications` las pendientes vencidas.

### Fase 3 · Recuperación en otra región u otro proveedor
Objetivo: volver a dar servicio si cae Central US (E3) o si Azure entero no está disponible (E4).

| Estrategia | Dónde | Costo en reposo | RTO | Notas |
|---|---|---|---|---|
| **3A · Región secundaria en Azure ("pilot light")** | **East US**, permitida por la política de la suscripción. Ya existe el entorno vacío `teamforme-env` (East US), que se puede reutilizar | ~0 (entorno vacío) | 1–2 h | `infra.yml` con `AZURE_LOCATION=eastus` y `existingEnvironmentName=teamforme-env`; datos desde el último backup (Fase 1) o desde la réplica de Cosmos (Fase 2) |
| **3B · Fuera de Azure ("nube privada" o VM de otro proveedor)** | Cualquier máquina con Docker: tu PC, una VM o un servidor del laboratorio | 0 | 1 h | `docker compose up` con las imágenes de GHCR y restauración del último backup (`/internal/import`). Es el plan para E4 |

La región secundaria y el plan fuera de Azure no se excluyen: 3A para incidentes regionales y 3B
para cuando Azure entero no está disponible.

## 5. Runbooks (procedimientos)

### R1 · Datos perdidos por reinicio (hoy, antes de la Fase 2)
1. Confirmar la pérdida: `GET <gateway>/api/events/evt-hackcloud-2026/teams` muestra los cupos semilla.
2. Descargar el último backup: artefacto `backup-<fecha>` de la ejecución más reciente de
   **Backup · datos** en GitHub (o la carpeta `backups/<fecha>/` del Blob Storage).
3. Restaurar los tres servicios (reemplaza su estado actual):
   `./cloud/scripts/backup/restore.ps1 -BackupDir <carpeta> -Domain <dominio del entorno>`
   con `INTERNAL_API_KEY` definida. Cada servicio valida la copia y responde 400 si no es válida.
4. Sin backup: comunicar que las postulaciones de las últimas horas se perdieron y pedir que se repitan.

### R2 · Despliegue defectuoso o datos corruptos
1. Volver a la imagen anterior: `az containerapp update -n <app> -g rg-teamforme --image <registro>/<repo>:<tag-anterior>`.
2. Con Cosmos (Fase 2): restaurar a un punto en el tiempo en una cuenta nueva desde el portal
   (*Restore → Point in time*), comprobar los datos y apuntar los servicios a la cuenta restaurada.
3. Ejecutar `scripts/smoke-test.ps1 -BaseUrl <gateway> -ExpectKeyVault` hasta obtener **GO**.

### R3 · Caída de Central US
1. Confirmar en Azure Status y en `az containerapp list` que la falla es regional.
2. En GitHub (TeamForMeBackend): cambiar `AZURE_LOCATION=eastus` y ejecutar **Infra** con el
   entorno `teamforme-env`. Desplegar el frontend en ese entorno con su workflow
   (`FRONTEND_APP` apuntando a la app nueva).
3. Restaurar datos: réplica de Cosmos o el último backup (`/internal/import`).
4. Avisar de la nueva URL del gateway (sin dominio propio, la URL cambia de región).
5. Cuando vuelva Central US: exportar desde East US e importar en Central US, y apagar East US.

### R4 · Azure no disponible o suscripción suspendida
1. Descargar el último artefacto de `backup.yml` desde GitHub (no depende de Azure).
2. En cualquier equipo con Docker: clonar TeamForMeBackend y, dentro de `cloud/`, clonar el
   frontend en `TeamForMeFrontend/`. Crear `.env` con `INTERNAL_API_KEY` (desde el gestor de contraseñas).
3. `docker compose up -d` (imágenes de GHCR, o `--build` si no hay registro disponible).
4. Restaurar los tres JSON del backup dentro de la red de compose:
   `./scripts/backup/restore.ps1 -BackupDir <carpeta> -ComposeNetwork cloud_default`.
5. `scripts/smoke-test.ps1` contra `http://localhost:<GATEWAY_PORT>` hasta obtener GO.
6. Exponer temporalmente, si hace falta, con un túnel (por ejemplo, Cloudflare Tunnel) o una VM de
   otro proveedor.
7. Cuando Azure vuelva: `infra.yml` + importar los datos acumulados durante la contingencia.

### R5 · Key Vault borrado o inaccesible
1. Si se borró: `az keyvault recover -n kv-teamforme-wilb7d` (dentro de los 7 días de borrado suave).
2. Si no se puede recuperar: Fase 1 de `infra.yml` recrea el vault y carga los secretos desde
   GitHub Secrets (`INTERNAL_API_KEY`, `GRAFANA_ADMIN_PASSWORD`).
3. Reiniciar las revisiones para que los servicios relean los secretos.

### R6 · ACR no disponible
1. Desplegar desde GHCR: `az containerapp update -n <app> --image ghcr.io/carl-fabri/<imagen>:<tag>`
   (requiere registrar GHCR en la app, o que el paquete sea público).
2. Si tampoco hay GHCR: `infra.yml` reconstruye y publica todas las imágenes en un ACR nuevo.

### R7 · GitHub o el login OIDC no disponibles
1. El sistema desplegado sigue funcionando: no hay que hacer nada urgente.
2. Si hace falta desplegar: desde una copia local del repositorio, con `az login`, ejecutar
   `cloud/scripts/azure/deploy.ps1` (no depende de GitHub).

## 6. Pruebas del plan (simulacros)
| Frecuencia | Simulacro | Éxito si |
|---|---|---|
| Cada despliegue | `smoke-test.ps1` en `infra.yml` | GO 15/15 |
| Mensual | Restaurar el último backup en local (R4 pasos 1–5) | Smoke test GO y los datos restaurados coinciden |
| Mensual | Reiniciar la revisión de `ms-teams` (con la Fase 2) | Los cupos se mantienen |
| Trimestral | Recuperación en East US (R3) en el grupo de ensayo | Servicio en < 2 h |
| Trimestral | `az keyvault recover` en un vault de prueba | Secretos recuperados |

Registrar cada simulacro: fecha, duración real (RTO medido), datos perdidos (RPO medido) y problemas encontrados.

## 7. Roles y comunicación
| Rol | Responsable | Tareas |
|---|---|---|
| Responsable del incidente | Dueño del proyecto (Carl-Fabri) | Declarar la contingencia, elegir el runbook y comunicar |
| Operación | Quien tenga acceso a Azure y GitHub | Ejecutar los runbooks |
| Comunicación | Equipo | Avisar a los usuarios: qué pasó, qué datos se perdieron y la nueva URL si cambia |

Plantilla de aviso: *"TeamForMe está en contingencia desde las HH:MM por [causa]. Datos
disponibles hasta las HH:MM del último respaldo. Nueva dirección temporal: [URL]. Próxima
actualización: HH:MM."*

## 8. Plan de implementación
| Paso | Fase | Esfuerzo | Costo estimado | Elimina |
|---|---|---|---|---|
| Alertas de presupuesto | 1 | 10 min | 0 | Sorpresa en E4 |
| Protección contra purga en Key Vault | 1 | 5 min | 0 | Purga en E5 |
| Endpoints `/internal/export` y `/internal/import` + pruebas | 1 | 0,5 día | 0 | — |
| Workflow `backup.yml` (artefacto de GitHub + Blob) | 1 | 0,5 día | ~0 (Blob LRS, pocos KB) | RPO ilimitado → 24 h |
| Publicar imágenes también en GHCR | 1 | 1 h | 0 | E6, E9 |
| Cosmos DB (nivel gratuito) + stores persistentes + reserva con ETag | 2 | 2–3 días | 0 dentro del nivel gratuito | **E1** (RPO ≤ 1 h) |
| Escalado horizontal de teams/applications/notifications | 2 | 0,5 día | Según réplicas | Punto único de falla |
| Ensayo de recuperación en East US | 3 | 0,5 día | Solo durante el ensayo | E3 sin probar |
| Ensayo de recuperación fuera de Azure (Docker Compose + backup) | 3 | 2 h | 0 | E4 sin probar |

Orden recomendado: primero los 5 pasos de la Fase 1, que en un día dejan una copia de los datos
fuera de Azure; después la Fase 2, que resuelve la pérdida en cada despliegue (E1, el escenario
más probable).
