<#
.SYNOPSIS
    Сборка установщика EliteRec для Windows: artifacts\windows\EliteRec-<версия>-setup.exe.

.DESCRIPTION
    Самодостаточная публикация win-x64 (на машинах менеджеров .NET не стоит), проверка кодеков
    на собранном (--check-codecs) и установщик Inno Setup (packaging\windows\installer.iss).

.EXAMPLE
    .\packaging\windows\build.ps1 -Version 0.1.8
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][ValidatePattern('^\d+\.\d+\.\d+$')][string] $Version,
    [string] $Output,
    # Заводская настройка канала обновлений (адрес, пара, открытый ключ линии); без неё обновления выключены.
    [string] $Provisioning
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if (-not $Output) { $Output = Join-Path $root 'artifacts\windows' }
$publish = Join-Path $Output 'publish'

$iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe") |
    Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Нет Inno Setup 6 (winget install JRSoftware.InnoSetup).' }

if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish (Join-Path $root 'src\EliteRec.App\EliteRec.App.csproj') --configuration Release --runtime win-x64 `
    --self-contained true --output $publish --nologo -p:Version=$Version -p:PublishReadyToRun=true -p:DebugType=none
if ($LASTEXITCODE -ne 0) { throw 'Публикация не удалась.' }

# Отладочные символы Skia и HarfBuzz (100 МБ) менеджеру не нужны.
Get-ChildItem $publish -Filter *.pdb | Remove-Item
# Короткое имя, как в Linux-пакете: по нему ярлык, автозапуск и поиск процесса.
Move-Item (Join-Path $publish 'EliteRec.App.exe') (Join-Path $publish 'EliteRec.exe')
foreach ($codec in 'libmp3lame.dll', 'libFLAC.dll', 'libopus.dll') {
    if (-not (Test-Path (Join-Path $publish $codec))) { throw "В публикации нет $codec." }
}
if ($Provisioning) { Copy-Item $Provisioning (Join-Path $publish 'provisioning.json') }
Copy-Item (Join-Path $root 'packaging\windows\codecs\COPYING.*'), (Join-Path $root 'packaging\windows\codecs\LICENSE.*') $publish

# Кодеки проверяются на том, что уедет к менеджеру, а не на каталоге сборки.
$check = Start-Process (Join-Path $publish 'EliteRec.exe') -ArgumentList '--check-codecs' -Wait -PassThru -WindowStyle Hidden
if ($check.ExitCode -ne 0) { throw "Кодеки в публикации не работают (код $($check.ExitCode))." }

& $iscc /Qp "/DAppVersion=$Version" "/DPublishDir=$publish" "/DOutputDir=$Output" (Join-Path $PSScriptRoot 'installer.iss')
if ($LASTEXITCODE -ne 0) { throw 'Установщик не собран.' }
$installer = Join-Path $Output "EliteRec-$Version-setup.exe"
"{0}  {1:N1} МБ  sha256 {2}" -f $installer, ((Get-Item $installer).Length / 1MB), (Get-FileHash $installer -Algorithm SHA256).Hash.ToLower()
