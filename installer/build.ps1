# Gera o instalador MSI do SecurityWin.
#   powershell -ExecutionPolicy Bypass -File installer\build.ps1 -Version 1.2.3
# Saída: out\SecurityWin-<versão>-x64.msi
# É o mesmo script usado pelo GitHub Actions (.github\workflows\build.yml).
param(
    [string]$Version = "1.0.0"
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $PSScriptRoot
$publish = Join-Path $root "publish"
$out = Join-Path $root "out"

Write-Host "==> Publicando o app $Version (self-contained, arquivo único)"
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
dotnet publish (Join-Path $root "src\SecurityWin.csproj") -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -p:DebugType=none -p:Version=$Version -o $publish
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

Write-Host "==> Gerando o MSI"
dotnet build (Join-Path $PSScriptRoot "SecurityWin.Installer.wixproj") -c Release `
    -p:Version=$Version -p:AppDir=$publish -o $out
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$msi = Get-ChildItem $out -Filter "*.msi" | Select-Object -First 1
Write-Host "==> Pronto: $($msi.FullName) ($([math]::Round($msi.Length / 1MB, 1)) MB)"
