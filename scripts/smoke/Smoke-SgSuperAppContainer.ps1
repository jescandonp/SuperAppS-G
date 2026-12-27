<#
.SYNOPSIS
  Smoke multiplataforma minimo: construye la imagen de la API y comprueba en un contenedor Linux lo que
  el despliegue necesita (fuente, ICU, zona horaria, arranque, login) y que la hora de negocio es la de Bogota
  aunque el sistema este en UTC.
.PARAMETER DbHost
  Host de PostgreSQL visto desde el contenedor (host.docker.internal para la base local).
.PARAMETER Port
  Puerto local donde se publica la API de prueba.
#>
param(
    [string]$DbHost = "host.docker.internal",
    [string]$DbPassword = "sg_app_change_me",
    [string]$AdminPassword = "Admin123",
    [int]$Port = 5098
)

# Continue, no Stop: en Windows PowerShell 5.1 el stderr de un comando nativo (docker) se vuelve error
# terminante con Stop. Cada paso se valida con $LASTEXITCODE o con Check.
$ErrorActionPreference = "Continue"
$root = Resolve-Path (Join-Path $PSScriptRoot "..\..")
$image = "sg-superapp-api:smoke"
$name = "sgapi-smoke"
$failures = @()

function Check([string]$Label, [bool]$Ok) {
    if ($Ok) { Write-Host "OK    $Label" } else { Write-Host "FALLA $Label"; $script:failures += $Label }
}

docker build -t $image (Join-Path $root "apps\sg-superapp-api") 2>&1 | Out-Null
Check "la imagen construye" ($LASTEXITCODE -eq 0)

docker rm -f $name 2>&1 | Out-Null
try {
    # El sistema del contenedor en UTC a proposito: la API no debe depender del TZ del host.
    docker run -d --name $name -p "${Port}:8080" -e "TZ=UTC" `
        -e "ConnectionStrings__Postgres=Host=$DbHost;Port=5432;Database=sg_superapp_dev;Username=sg_app;Password=$DbPassword" $image 2>&1 | Out-Null

    $env:MSYS_NO_PATHCONV = "1"
    docker exec $name test -f /usr/share/fonts/truetype/liberation/LiberationSans-Regular.ttf
    Check "fuente Liberation Sans presente" ($LASTEXITCODE -eq 0)
    docker exec $name test -f /usr/share/zoneinfo/America/Bogota
    Check "tzdata presente (America/Bogota)" ($LASTEXITCODE -eq 0)
    $icu = docker exec $name sh -c "ls /usr/lib/x86_64-linux-gnu | grep -c libicu"
    Check "ICU presente" ([int]$icu -gt 0)

    $healthy = $false
    for ($i = 0; $i -lt 30 -and -not $healthy; $i++) {
        try { $healthy = (Invoke-RestMethod "http://localhost:$Port/api/health").status -eq "ok" } catch { Start-Sleep 2 }
    }
    Check "la API arranca y /api/health responde ok" $healthy

    if ($healthy) {
        $login = Invoke-RestMethod -Method Post "http://localhost:$Port/api/auth/login" -ContentType "application/json" `
            -Body (@{ username = "admin.sg"; password = $AdminPassword } | ConvertTo-Json)
        Check "login de admin.sg contra la base" ($login.authenticated -eq $true)
        $headers = (Invoke-WebRequest "http://localhost:$Port/api/health" -UseBasicParsing).Headers
        Check "cabeceras de seguridad (nosniff)" ($headers["X-Content-Type-Options"] -eq "nosniff")
    }

    # Hora de negocio, sesion de PostgreSQL y cultura es-CO, con el sistema en UTC.
    $tz = docker run --rm -e TZ=UTC -e PGHOST=$DbHost -v "$($root.Path)\scripts\smoke\TimeZoneCheck:/w/scripts/smoke/TimeZoneCheck" `
        -v "$($root.Path)\apps\sg-superapp-api\Services\BogotaClock.cs:/w/apps/sg-superapp-api/Services/BogotaClock.cs" `
        -w /w/scripts/smoke/TimeZoneCheck mcr.microsoft.com/dotnet/sdk:10.0 sh -c "dotnet run 2>&1 | tail -3" 2>&1
    $tz | ForEach-Object { Write-Host "      $_" }
    Check "01:00 UTC del 27 sigue siendo el dia 26 (20:00) en Bogota" (($tz -join "`n") -match "clock: 2026-12-26 20:00")
    Check "la sesion de PostgreSQL usa America/Bogota" (($tz -join "`n") -match "TimeZone=America/Bogota")
    Check "cultura es-CO funciona (ICU)" (($tz -join "`n") -match "1\.234,50")
}
finally {
    docker rm -f $name 2>&1 | Out-Null
}

if ($failures.Count -gt 0) { throw "Smoke fallido: $($failures -join '; ')" }
Write-Host "Smoke del contenedor completado."
