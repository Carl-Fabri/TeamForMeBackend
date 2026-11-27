<#
.SYNOPSIS
  Restaura una copia de seguridad hecha con backup.ps1 (plan de contingencia, runbooks R1 y R4).

.DESCRIPTION
  Envía cada <servicio>.json de la carpeta a POST /internal/import del servicio correspondiente.
  REEMPLAZA el estado actual de ese servicio. Cada servicio valida la copia (servicio de origen,
  versión de formato, aforo, ids) y la rechaza con 400 si no es válida.
  La clave interna se toma de -InternalKey o de INTERNAL_API_KEY; nunca se imprime.

.EXAMPLE
  $env:INTERNAL_API_KEY = '...'; ./restore.ps1 -BackupDir ./backups/20261126-060000 -Domain greenfield-b6549157.centralus.azurecontainerapps.io
  ./restore.ps1 -BackupDir ./backups/20261126-060000 -ComposeNetwork cloud_default
#>
param(
    [Parameter(Mandatory = $true)]
    [string]$BackupDir,
    [string]$Domain = "",
    [string]$ComposeNetwork = "",
    [string]$InternalKey = $env:INTERNAL_API_KEY,
    [string[]]$Services = @("ms-teams", "ms-applications", "ms-notifications")
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($InternalKey)) { throw "Falta la clave interna: usa -InternalKey o la variable INTERNAL_API_KEY." }
if (-not $Domain -and -not $ComposeNetwork) { throw "Indica -Domain (Azure) o -ComposeNetwork (Docker Compose)." }
$dir = (Resolve-Path $BackupDir).Path
$failed = 0

foreach ($svc in $Services) {
    $file = Join-Path $dir "$svc.json"
    if (-not (Test-Path $file)) {
        Write-Host ("[SALTA] {0,-17} no hay {1}" -f $svc, "$svc.json") -ForegroundColor Yellow
        continue
    }
    try {
        if ($Domain) {
            $params = @{
                Uri = "https://$svc.$Domain/internal/import"; Method = "Post"; InFile = $file
                ContentType = "application/json"; Headers = @{ "X-Internal-Key" = $InternalKey }
                UseBasicParsing = $true; TimeoutSec = 60
            }
            $result = Invoke-RestMethod @params
        } else {
            $env:TFM_KEY = $InternalKey
            $raw = docker run --rm --network $ComposeNetwork -e TFM_KEY -v "${dir}:/backup:ro" --entrypoint sh curlimages/curl:8.11.1 `
                -c "curl -sS -f -X POST -H 'Content-Type: application/json' -H ""X-Internal-Key: `$TFM_KEY"" --data-binary @/backup/$svc.json http://${svc}:8080/internal/import"
            if ($LASTEXITCODE -ne 0) { throw "curl terminó con código $LASTEXITCODE (¿copia inválida?)" }
            $result = $raw | ConvertFrom-Json
        }
        Write-Host ("[ OK  ] {0,-17} {1} elementos restaurados (copia del {2})" -f $svc, $result.restored, $result.exportedAt) -ForegroundColor Green
    } catch {
        $failed++
        Write-Host ("[FALLA] {0,-17} {1}" -f $svc, $_.Exception.Message) -ForegroundColor Red
    } finally {
        Remove-Item Env:\TFM_KEY -ErrorAction SilentlyContinue
    }
}

if ($failed -gt 0) { exit 1 }
