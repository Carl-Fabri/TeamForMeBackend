<#
.SYNOPSIS
  Copia de seguridad del estado de los servicios con datos en memoria (plan de contingencia, fase 1).

.DESCRIPTION
  Llama a GET /internal/export de ms-teams, ms-applications y ms-notifications y guarda un JSON
  por servicio más un manifest.json en la carpeta de salida. La clave interna (X-Internal-Key)
  se toma de -InternalKey o de la variable de entorno INTERNAL_API_KEY; nunca se imprime.

  Dos modos:
    -Domain          Azure Container Apps: https://ms-<servicio>.<dominio>
    -ComposeNetwork  Docker Compose local: las peticiones salen de un contenedor curl dentro de la
                     red de compose (los servicios no publican puertos y el gateway bloquea /internal).

.EXAMPLE
  $env:INTERNAL_API_KEY = '...'; ./backup.ps1 -Domain greenfield-b6549157.centralus.azurecontainerapps.io
  ./backup.ps1 -ComposeNetwork cloud_default -OutputDir ./backups/local
#>
param(
    [string]$Domain = "",
    [string]$ComposeNetwork = "",
    [string]$InternalKey = $env:INTERNAL_API_KEY,
    [string]$OutputDir = (Join-Path "backups" (Get-Date -Format "yyyyMMdd-HHmmss"))
)

$ErrorActionPreference = "Stop"
if ([string]::IsNullOrWhiteSpace($InternalKey)) { throw "Falta la clave interna: usa -InternalKey o la variable INTERNAL_API_KEY." }
if (-not $Domain -and -not $ComposeNetwork) { throw "Indica -Domain (Azure) o -ComposeNetwork (Docker Compose)." }

$services = "ms-teams", "ms-applications", "ms-notifications"
New-Item -ItemType Directory -Force -Path $OutputDir | Out-Null
$outFull = (Resolve-Path $OutputDir).Path
$manifest = [ordered]@{ createdAt = (Get-Date).ToUniversalTime().ToString("o"); source = $(if ($Domain) { $Domain } else { "compose:$ComposeNetwork" }); services = [ordered]@{} }
$failed = 0

foreach ($svc in $services) {
    $file = Join-Path $outFull "$svc.json"
    try {
        if ($Domain) {
            Invoke-WebRequest -Uri "https://$svc.$Domain/internal/export" -Headers @{ "X-Internal-Key" = $InternalKey } `
                -UseBasicParsing -TimeoutSec 60 -OutFile $file
        } else {
            # La clave viaja como variable de entorno del contenedor (no en la línea de comandos)
            # y sh la expande dentro del contenedor.
            $env:TFM_KEY = $InternalKey
            $json = docker run --rm --network $ComposeNetwork -e TFM_KEY --entrypoint sh curlimages/curl:8.11.1 `
                -c "curl -sS -f -H ""X-Internal-Key: `$TFM_KEY"" http://${svc}:8080/internal/export"
            if ($LASTEXITCODE -ne 0) { throw "curl terminó con código $LASTEXITCODE" }
            [System.IO.File]::WriteAllText($file, ($json -join "`n"), (New-Object System.Text.UTF8Encoding($false)))
        }
        $doc = Get-Content $file -Raw | ConvertFrom-Json
        if ($doc.service -ne $svc) { throw "La respuesta no es una copia de $svc" }
        $count = @($doc.items).Count
        $manifest.services[$svc] = [ordered]@{ items = $count; exportedAt = $doc.exportedAt; file = "$svc.json" }
        Write-Host ("[ OK  ] {0,-17} {1} elementos" -f $svc, $count) -ForegroundColor Green
    } catch {
        $failed++
        $manifest.services[$svc] = [ordered]@{ error = $_.Exception.Message }
        Write-Host ("[FALLA] {0,-17} {1}" -f $svc, $_.Exception.Message) -ForegroundColor Red
    } finally {
        Remove-Item Env:\TFM_KEY -ErrorAction SilentlyContinue
    }
}

$manifest | ConvertTo-Json -Depth 5 | Set-Content -Encoding utf8 -Path (Join-Path $outFull "manifest.json")
Write-Host "Copia en $outFull"
if ($failed -gt 0) { exit 1 }
