# Sistema lanzado: sistemas operativos, orquestación, CI/CD y nginx

Estado verificado el **2026-11-19** contra Azure (`rg-teamforme`, Central US), los workflows de
GitHub y las imágenes de contenedor. Describe lo que **está corriendo**, no solo el diseño.

## 1. Qué está desplegado

| App (Container App) | Imagen desplegada | Repositorio | CPU / RAM | Réplicas |
|---|---|---|---|---|
| `teamforme-frontend` | `acrteamforme93140…/teamforme/frontend:202611170750-e8bac97` | TeamForMe | 0,5 / 1 GiB | 0–3 |
| `gateway` | `acrteamformewilb7d…/teamforme/gateway:202611190722-0c6f387` | TeamForMeBackend | 0,25 / 0,5 GiB | 1–5 |
| `ms-events` | `…/teamforme/ms-events:202611190722-0c6f387` | TeamForMeBackend | 0,25 / 0,5 GiB | 0–10 |
| `ms-users` | `…/teamforme/ms-users:…` | TeamForMeBackend | 0,25 / 0,5 GiB | 0–3 |
| `ms-teams` | `…/teamforme/ms-teams:…` | TeamForMeBackend | 0,25 / 0,5 GiB | 1 |
| `ms-applications` | `…/teamforme/ms-applications:…` | TeamForMeBackend | 0,25 / 0,5 GiB | 1 |
| `ms-notifications` | `…/teamforme/ms-notifications:…` | TeamForMeBackend | 0,25 / 0,5 GiB | 1 |
| `prometheus` | `…/teamforme/prometheus:…` | TeamForMeBackend | 0,25 / 0,5 GiB | 1 |
| `grafana` | `…/teamforme/grafana:…` | TeamForMeBackend | 0,25 / 0,5 GiB | 1 |

Las nueve apps viven en el mismo entorno de Container Apps **`teamforme-env-cus`** (tipo
*Express*). El sufijo del tag es el commit desplegado (`e8bac97` en el frontend, `0c6f387` =
merge del PR #4 en el backend).

Recursos de apoyo: Key Vault `kv-teamforme-wilb7d`, identidades administradas `id-teamforme`
(apps) e `id-github-deployer` (pipelines), Log Analytics `log-teamforme-wilb7d`, registros
`acrteamformewilb7d` (backend) y `acrteamforme93140` (frontend).

Entrada pública: **https://gateway.greenfield-b6549157.centralus.azurecontainerapps.io**
(`/eventos` → web, `/api/*` → microservicios, `/docs` → referencia de la API cuando se despliegue
la rama de Scalar).

## 2. Sistemas operativos

### 2.1 Dentro de los contenedores (verificado ejecutando cada imagen base)

| Componente | Imagen base | Sistema operativo | Runtime |
|---|---|---|---|
| 5 microservicios .NET (`ms-*`) | `mcr.microsoft.com/dotnet/aspnet:10.0` | **Ubuntu 24.04.4 LTS** (glibc) | ASP.NET Core 10.0.11, usuario no root (`$APP_UID`) |
| Gateway | `nginx:1.27-alpine` | **Alpine Linux 3.21** (musl) | nginx 1.27.5 |
| Frontend | `node:22-alpine` | **Alpine Linux 3.24** (musl) | Node.js 22.23.3 + Express 5 (SSR de Angular), usuario `node` |
| Grafana | `grafana/grafana:12.1.0` | **Alpine Linux 3.21** | Grafana 12.1.0 |
| Prometheus | `prom/prometheus:v3.5.0` | Imagen mínima **BusyBox 1.36** (sin distribución completa, sin `/etc/os-release`) | Prometheus 3.5.0 (binario Go estático) |

Todas son **Linux x86_64 (linux/amd64)**: los workflows construyen con `platforms: linux/amd64`.
La compilación de los microservicios usa `mcr.microsoft.com/dotnet/sdk:10.0` solo en la etapa de
build; esa imagen no se despliega.

### 2.2 Debajo de los contenedores
| Capa | Sistema operativo | Quién lo administra |
|---|---|---|
| Nodos de Azure Container Apps | Linux administrado por Microsoft (no visible ni configurable desde la suscripción) | Azure |
| Runners de GitHub Actions (`runs-on: ubuntu-latest`) | Ubuntu de GitHub; la versión exacta aparece en el paso *Set up job* de cada ejecución | GitHub |
| AKS (`aks.bicep`, nodos `osSKU: AzureLinux`) | Azure Linux | **No desplegado** hoy |
| VM / VMSS (`vm.bicep`, `vmss.bicep`) | Ubuntu 24.04 LTS | **No desplegado** hoy |
| Desarrollo local | Windows 11 + Docker Desktop (WSL 2) | Tú |

## 3. Cómo se orquestan los microservicios

### 3.1 Orquestador: Azure Container Apps
Container Apps es un orquestador **serverless basado en Kubernetes**, con **KEDA** (autoescalado
por eventos) y **Envoy** (ingreso y balanceo) administrados por Azure: no hay clúster que operar.

| Función de orquestación | Cómo se resuelve | Dónde se define |
|---|---|---|
| Despliegue y versionado | Una **revisión** inmutable por cada imagen nueva; modo `Single` (la nueva reemplaza a la anterior sin caída) | `cloud/infra/modules/containerapps.bicep` |
| Escalado horizontal | Regla HTTP de KEDA: +1 réplica cada 30 peticiones concurrentes (`ms-events` 0–10, `ms-users` 0–3, gateway 1–5) | idem |
| Scale to zero | `minReplicas: 0` en `ms-events`, `ms-users` y el frontend | idem |
| Servicios con estado en memoria | `ms-teams`, `ms-applications`, `ms-notifications` fijos en 1 réplica | idem |
| Salud y autorreparación | Probes `liveness` (`/health/live`) y `readiness` (`/health/ready`) | idem |
| Secretos | Microservicios: SDK de Key Vault + identidad `id-teamforme`. Grafana: secreto de la app (el entorno Express no admite `keyVaultUrl`) | `TeamForMe.Shared/KeyVaultConfiguration.cs`, Bicep |
| Imágenes | Pull desde ACR con la identidad administrada (`AcrPull`) | `registry.bicep` |
| Logs | Consola → Log Analytics | `monitoring.bicep` |

### 3.2 Comunicación entre servicios en el entorno Express
El entorno *Express* no admite ingreso interno por HTTP (`allowInsecure`). Por eso **las nueve
apps tienen ingreso público HTTPS** y se llaman entre sí por su URL pública
`https://<app>.greenfield-b6549157.centralus.azurecontainerapps.io`:

| Origen | Destino | Variable |
|---|---|---|
| gateway | ms-events, ms-teams, ms-applications, ms-users, ms-notifications, frontend | `*_UPSTREAM` |
| ms-applications | ms-teams (reserva y liberación de cupo), ms-notifications | `Services__Teams`, `Services__Notifications` |
| grafana | prometheus | `PROMETHEUS_URL` |

Las rutas servicio a servicio (`/internal/*`) exigen la cabecera `X-Internal-Key`, cuyo valor está
en Key Vault (`Internal--ApiKey`).

### 3.3 Otros orquestadores del proyecto
| Orquestador | Uso | Estado |
|---|---|---|
| **Docker Compose** (`cloud/docker-compose.yml`) | Entorno local completo, con `deploy.resources` y réplicas | En uso para desarrollo |
| **Kubernetes / AKS** (`cloud/k8s/ms-events`, Kustomize: HPA, VPA, PDB, Workload Identity) | Módulo MS.Events | Manifiestos listos; validados en CI; **AKS no desplegado** |
| **Bicep** (`cloud/infra`) | Orquestación de infraestructura (IaC) | En uso por `infra.yml` |

## 4. Flujo de una petición en el sistema lanzado

```mermaid
flowchart LR
    U[Navegador] -->|HTTPS| E[Envoy<br/>ingreso de Container Apps<br/>TLS administrado]
    E --> G[gateway<br/>nginx 1.27 · Alpine]
    G -->|/ · /eventos| F[teamforme-frontend<br/>Node 22 + Express SSR]
    G -->|/api/events| EV[ms-events]
    G -->|/api/teams · /api/events/:id/teams| TM[ms-teams]
    G -->|/api/applications| AP[ms-applications]
    G -->|/api/users| US[ms-users]
    G -->|/api/users/:id/notifications| NT[ms-notifications]
    AP -->|HTTPS + X-Internal-Key| TM
    AP -->|HTTPS + X-Internal-Key| NT
    EV & TM & AP & US & NT -.SDK + identidad.-> KV[(Key Vault)]
    PR[prometheus] -.scrape /metrics.-> EV & TM & AP & US & NT
    GF[grafana] --> PR
```

Ejemplo, "ver el detalle de un evento":
1. El navegador pide `https://gateway…/eventos/evt-hackcloud-2026`.
2. Envoy termina TLS y entrega la petición a nginx. Como no es `/api`, nginx la reenvía al frontend.
3. El frontend (Angular) se carga y, ya en el navegador, pide `GET /api/events/evt-hackcloud-2026`
   y `GET /api/events/evt-hackcloud-2026/teams`.
4. nginx enruta la primera a `ms-events` y la segunda a `ms-teams`, por HTTPS, quitando `/api`.
5. Cada microservicio responde JSON y la página muestra el mapa, el aforo y los equipos.

## 5. ¿Se usa nginx? Sí, como API Gateway

| Pregunta | Respuesta |
|---|---|
| ¿Dónde? | Solo en la app **`gateway`** (`cloud/gateway/`). Responde con la cabecera `Server: nginx`, sin versión (`server_tokens off`) |
| ¿Qué versión? | nginx **1.27.5** sobre **Alpine Linux 3.21** (`nginx:1.27-alpine`) |
| ¿Para qué? | Punto de entrada único: `/` → frontend, `/api/*` → el microservicio dueño del recurso (quitando `/api`), `/internal/*` → **404**, `/api/<servicio>/_info` → diagnóstico, `/health` → sonda propia |
| ¿Cómo se configura? | Plantilla `default.conf.template`, procesada con `envsubst` al arrancar: los destinos llegan por variables `*_UPSTREAM` (URLs públicas HTTPS en Azure; `http://<servicio>:8080` en Docker Compose) |
| ¿Cómo encuentra a los servicios? | `resolver ${NGINX_LOCAL_RESOLVERS} valid=10s` + `proxy_pass` a variables: vuelve a resolver el DNS cada 10 s, así las réplicas nuevas entran en el reparto |
| ¿Cómo habla HTTPS con los upstreams? | `proxy_ssl_server_name on` (SNI): sin esto el ingreso de Azure no sabe a qué app va la conexión |
| ¿Y el frontend? | **No usa nginx**: lo sirve **Node.js + Express** (SSR de Angular, cabecera `X-Powered-By: Express`) |
| ¿Hay otro proxy? | Sí: **Envoy**, el ingreso administrado de Container Apps, delante de cada app (TLS, balanceo entre réplicas, escalado por HTTP). nginx enruta por ruta; Envoy entrega a la réplica |

## 6. Lanzamiento automatizado (CI/CD)

### 6.1 Tecnologías
| Tecnología | Para qué |
|---|---|
| **GitHub Actions** | Ejecuta CI y CD en cada push / PR, en dos repositorios independientes |
| **OIDC + identidad administrada** (`azure/login@v2`, `id-github-deployer`) | Login en Azure sin contraseñas: credenciales federadas por repositorio, rama y entorno `production` (formato por nombre y con IDs inmutables de GitHub) |
| **Azure CLI** | `az deployment group create`, `az containerapp update`, `az acr login` |
| **Bicep** | Infraestructura como código (`cloud/infra`); compilado y validado en CI |
| **Docker Buildx** (`docker/build-push-action@v6`) | Imágenes `linux/amd64` con caché de capas de GitHub (`type=gha`) |
| **Azure Container Registry** | Almacena las imágenes con tag `yyyyMMddHHmm-<sha7>` y `latest` |
| **.NET SDK 10** / **xUnit** | Build y pruebas de los microservicios |
| **Node 22, Angular CLI, Vitest** | Build SSR y pruebas del frontend |
| **kubectl kustomize** | Valida los manifiestos de Kubernetes |
| **PowerShell 7** | `smoke-test.ps1`: 15 pruebas GO/NO-GO contra el gateway desplegado |

### 6.2 Flujo por repositorio
```mermaid
flowchart TB
    subgraph FE[Repositorio TeamForMe · rama main]
      F1[push] --> F2[CI: npm ci · Vitest · build SSR · imagen]
      F2 --> F3[build + push a acrteamforme93140]
      F3 --> F4[az containerapp update teamforme-frontend]
      F4 --> F5[revisión Provisioned/Healthy · HTTP 200]
    end
    subgraph BE[Repositorio TeamForMeBackend · rama master]
      B1[push que toca cloud/microservices, gateway u observability] --> B2[CI: .NET build+test · Bicep · Kustomize · 8 imágenes]
      B2 --> B3[detectar apps del backend existentes]
      B3 --> B4[build + push al registro de cada app]
      B4 --> B5[az containerapp update · revisión sana · HTTP 200]
      M1[infra.yml · manual] --> M2[Bicep fase 1: identidad, Key Vault, ACR, logs]
      M2 --> M3[imágenes] --> M4[Bicep fase 2: Container Apps en teamforme-env-cus]
      M4 --> M5[smoke-test.ps1 GO 15/15]
    end
```

| Workflow | Repositorio | Disparo | Resultado |
|---|---|---|---|
| `ci.yml` | ambos | PR y ramas que no son la principal | Compila y prueba; no toca Azure |
| `deploy.yml` (Deploy · frontend) | TeamForMe | push a `main` | Actualiza `teamforme-frontend` |
| `deploy.yml` (Deploy · backend) | TeamForMeBackend | push a `master` | Actualiza las apps del backend que existen |
| `infra.yml` | TeamForMeBackend | manual | Crea o actualiza la infraestructura completa; reintenta si Azure tiene una app "pendiente de borrado" |

Rollback: `az containerapp update -n <app> -g rg-teamforme --image <registro>/<repo>:<tag-anterior>`,
o `infra.yml` con `image_tag`.

## 7. Hallazgos y recomendaciones

| # | Hallazgo (verificado) | Riesgo | Recomendación |
|---|---|---|---|
| 1 | Los microservicios responden directamente desde internet (`https://ms-events…/events` → 200), saltándose el gateway | Medio: el gateway deja de ser el único punto de entrada; las rutas `/internal` siguen protegidas (401 sin `X-Internal-Key`) | Pasar a un entorno de Container Apps **no Express** con ingreso interno, o agregar restricciones de IP (`ipSecurityRestrictions`) por app |
| 2 | Prometheus es público (`https://prometheus…/graph` → 302 a su interfaz) y no tiene autenticación | Medio: expone métricas internas | Ingreso interno o restricción de IP; el acceso de lectura debería pasar por Grafana |
| 3 | Recursos sin uso: entorno `teamforme-env` y Log Analytics `workspace-rgteamformeIPQq` (East US) y ACR `ca7c45ddbf8aacr` vacío | Costo: un ACR Basic se cobra aunque esté vacío | Eliminarlos |
| 4 | El frontend tiene dos URLs: la del gateway y la propia | Bajo: en la URL propia no existe `/api` y la página muestra error | Usar siempre la del gateway |
| 5 | Datos en memoria en `ms-teams`, `ms-applications`, `ms-notifications` | Se reinician al recrear la app | Persistencia (Cosmos DB / PostgreSQL) |

## 8. Cómo verificarlo tú mismo
```bash
az containerapp list -g rg-teamforme --query "[].{app:name, imagen:properties.template.containers[0].image, externo:properties.configuration.ingress.external}" -o table
```
```bash
docker run --rm --entrypoint sh mcr.microsoft.com/dotnet/aspnet:10.0 -c "cat /etc/os-release"
```
```bash
curl -sI https://gateway.greenfield-b6549157.centralus.azurecontainerapps.io/eventos
```
En GitHub: **Actions** de cada repositorio → la última ejecución → pestaña **Summary**.
