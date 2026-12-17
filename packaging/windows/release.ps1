<#
.SYNOPSIS
    Выпуск EliteRec для Windows на канал обновлений: сборка, подпись манифеста, выкладка, проверка.

.DESCRIPTION
    1. Собирает установщик с заводской настройкой линии (build.ps1 -Provisioning) и публичный — без неё:
       его раздаёт сайт elitesip.vip/programs.html, и пара Basic канала туда попадать не должна. Публичная
       копия не обновляется сама. Её отпечаток и размер — в том же подписанном манифесте (public_sha256,
       public_size); сайт забирает её с канала (sync-programs.py проекта EliteSIP-Site) и сверяет с ними.
    2. Пишет манифест (format 1: версия, адрес на канале, sha256, размер) и подписывает его ключом линии
       EliteRec Windows; подпись тут же проверяется кодом программы (releasekit verify).
    3. Кладёт установщик, потом манифест — наоборот машины пошли бы за файлом, которого ещё нет.
    4. Забирает с канала то, что он отдаёт, с парой Basic: манифест байт в байт, установщик по sha256,
       и отказ 401 без пары.

    Ключи — %APPDATA%\EliteRec-release\windows (releases.key, releases.pub, provisioning.json; копия в
    E:\projects\Keys\EliteRec-windows-release). Доступ к каналу — %APPDATA%\EliteSIP-release\publish.local.json
    (тот же сервер, что у EliteSIP). Секреты в командную строку не попадают.

.EXAMPLE
    .\packaging\windows\release.ps1 -Version 0.1.9 -Notes "Первый выпуск для Windows"
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version,
    [string] $Notes = '',
    [switch] $DryRun,
    # Не собирать заново, а подписать и выложить уже собранное в artifacts\release-windows\<версия>.
    [switch] $NoBuild,
    [switch] $VerifyOnly
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$keys = Join-Path $env:APPDATA 'EliteRec-release\windows'
$config = Get-Content (Join-Path $env:APPDATA 'EliteSIP-release\publish.local.json') -Raw | ConvertFrom-Json
$base = $config.update.baseURL.TrimEnd('/')
$manifestKey = 'releases/eliterec/windows/current.json'
$installerName = "EliteRec-$Version-setup.exe"
$installerKey = "releases/eliterec/windows/$installerName"
$publicName = "EliteRec-$Version-public-setup.exe"
$publicKey = "releases/eliterec/windows/$publicName"
$out = Join-Path $root "artifacts\release-windows\$Version"
$installer = Join-Path $out $installerName
$public = Join-Path $out $publicName
$manifest = Join-Path $out 'current.json'
$releasekit = { dotnet run --project (Join-Path $root 'tools\EliteRec.ReleaseKit') -c Release -- @args }

foreach ($file in 'releases.key', 'releases.pub', 'provisioning.json') {
    if (-not (Test-Path (Join-Path $keys $file))) { throw "Нет $keys\$file." }
}
$provisioningKey = (Get-Content (Join-Path $keys 'provisioning.json') -Raw | ConvertFrom-Json).releasesPublicKey
if ($provisioningKey -ne (& $releasekit public (Join-Path $keys 'releases.key')).Trim()) {
    throw 'releasesPublicKey в provisioning.json — не пара к releases.key.'
}
$basic = 'Basic ' + [Convert]::ToBase64String([Text.Encoding]::UTF8.GetBytes("$($config.update.basicUser):$($config.update.basicPassword)"))

if (-not $VerifyOnly) {
    if (-not $NoBuild) {
        $publicOut = Join-Path $out 'public'
        & (Join-Path $PSScriptRoot 'build.ps1') -Version $Version -Output $publicOut
        Move-Item -Force (Join-Path $publicOut $installerName) $public
        & (Join-Path $PSScriptRoot 'build.ps1') -Version $Version -Output $out -Provisioning (Join-Path $keys 'provisioning.json')
    }
    foreach ($file in $installer, $public) { if (-not (Test-Path $file)) { throw "Нет $file." } }
    $payload = [ordered]@{
        format = 1; version = $Version; url = "$base/$installerKey"
        sha256 = (Get-FileHash $installer -Algorithm SHA256).Hash.ToLower(); size = (Get-Item $installer).Length
        public_sha256 = (Get-FileHash $public -Algorithm SHA256).Hash.ToLower(); public_size = (Get-Item $public).Length
        published_at = (Get-Date).ToUniversalTime().ToString('yyyy-MM-ddTHH:mm:ssZ'); notes = $Notes
    }
    $plain = Join-Path $out 'manifest.json'
    [IO.File]::WriteAllText($plain, ($payload | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
    & $releasekit sign $plain (Join-Path $keys 'releases.key') $manifest | Out-Null
    & $releasekit verify $manifest (Join-Path $keys 'releases.pub') "$base/$manifestKey"
    if ($LASTEXITCODE -ne 0) { throw 'Манифест не проходит проверку программы.' }
    if ($DryRun) { "проверено, не выложено: $installer, $manifest"; return }

    foreach ($pair in @(@($installer, $installerKey), @($public, $publicKey), @($manifest, $manifestKey))) {
        $response = Invoke-WebRequest -Method Put -Uri "$base/internal/objects/$($pair[1])" -InFile $pair[0] `
            -Headers @{ Authorization = "Bearer $($config.update.adminToken)" } -ContentType 'application/octet-stream' -UseBasicParsing
        if ($response.StatusCode -notin 200, 201, 204) { throw "PUT $($pair[1]): $($response.StatusCode)" }
        "выложено: $($pair[1])"
    }
}

# Что канал отдаёт теперь.
$served = Join-Path ([IO.Path]::GetTempPath()) "eliterec-served-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $served | Out-Null
try {
    Invoke-WebRequest "$base/$manifestKey" -Headers @{ Authorization = $basic } -OutFile "$served\current.json" -UseBasicParsing
    & $releasekit verify "$served\current.json" (Join-Path $keys 'releases.pub') "$base/$manifestKey"
    if ($LASTEXITCODE -ne 0) { throw 'Манифест с канала не проходит проверку.' }
    if (-not $VerifyOnly -and (Get-FileHash "$served\current.json").Hash -ne (Get-FileHash $manifest).Hash) { throw 'Канал отдаёт не тот манифест.' }
    $servedManifest = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String((Get-Content "$served\current.json" -Raw | ConvertFrom-Json).payload)) | ConvertFrom-Json
    Invoke-WebRequest $servedManifest.url -Headers @{ Authorization = $basic } -OutFile "$served\setup.exe" -UseBasicParsing
    if ((Get-FileHash "$served\setup.exe" -Algorithm SHA256).Hash.ToLower() -ne $servedManifest.sha256) { throw 'Установщик с канала не совпал с манифестом.' }
    try { Invoke-WebRequest "$base/$manifestKey" -UseBasicParsing | Out-Null; throw 'Канал отдал манифест без пары.' }
    catch [System.Net.WebException] { if ([int]$_.Exception.Response.StatusCode -ne 401) { throw } }
    "канал отдаёт $($servedManifest.version): манифест и установщик сходятся, без пары — 401"
}
finally { Remove-Item $served -Recurse -Force }
