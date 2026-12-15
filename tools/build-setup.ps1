# Buduje instalator Tandem: out\TandemSetup.exe (jeden plik, w środku Tandem + kamera + odinstalator).
# Używa go GitHub Actions (windows.yml) i można go uruchomić lokalnie:
#   powershell -ExecutionPolicy Bypass -File tools\build-setup.ps1 [-CameraDll ścieżka\TandemCam.dll] [-AacDll ścieżka\fdk-aac.dll]
# Bez -CameraDll szuka DLL kolejno: native\bin, C:\Program Files\Tandem, Pobrane.
param([string]$CameraDll, [string]$AacDll)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$root = Split-Path $PSScriptRoot -Parent
$out = Join-Path $root 'out'
$app = Join-Path $out 'app'
if (Test-Path $out) { Remove-Item $out -Recurse -Force }
New-Item -ItemType Directory $app | Out-Null

Write-Host '1/4 Tandem (self-contained, win-x64)...'
dotnet publish (Join-Path $root 'windows\Tandem.Windows\Tandem.Windows.csproj') -c Release -r win-x64 --self-contained `
    -p:PublishReadyToRun=false -p:DebugType=none -o $app --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Budowanie Tandem nie powiodło się.' }

Write-Host '2/4 Odinstalator...'
$setupProject = Join-Path $root 'windows\Tandem.Setup\Tandem.Setup.csproj'
dotnet build $setupProject -c Release -p:Uninstaller=true -p:DebugType=none -o (Join-Path $out 'uninstall') --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Budowanie odinstalatora nie powiodło się.' }
Copy-Item (Join-Path $out 'uninstall\Uninstall.exe') $app

Write-Host '3/4 Kamera (TandemCam.dll)...'
if (-not $CameraDll) {
    $downloads = (New-Object -ComObject Shell.Application).Namespace('shell:Downloads').Self.Path
    $CameraDll = @(
        (Join-Path $root 'native\bin\TandemCam.dll'),
        (Join-Path $env:ProgramFiles 'Tandem\TandemCam.dll'),
        (Join-Path $downloads 'TandemCam.dll')
    ) | Where-Object { Test-Path $_ } | Select-Object -First 1
}
if (-not $CameraDll -or -not (Test-Path $CameraDll)) { throw 'Brak TandemCam.dll (podaj -CameraDll).' }
Write-Host "    $CameraDll"
Copy-Item $CameraDll (Join-Path $app 'TandemCam.dll')
# Dźwięk z klonowania ekranu (AAC-ELD) – opcjonalnie; bez niej obraz działa, tylko bez dźwięku.
if ($AacDll -and (Test-Path $AacDll)) {
    Write-Host "    $AacDll"
    Copy-Item $AacDll (Join-Path $app 'fdk-aac.dll')
} else { Write-Host '    (bez fdk-aac.dll – klonowanie ekranu bez dźwięku)' }

Write-Host '4/4 Paczka i instalator...'
$zip = Join-Path $out 'payload.zip'
[IO.Compression.ZipFile]::CreateFromDirectory($app, $zip, [IO.Compression.CompressionLevel]::Optimal, $false)
dotnet build $setupProject -c Release "-p:PayloadZip=$zip" -p:DebugType=none -o (Join-Path $out 'setup') --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Budowanie instalatora nie powiodło się.' }
Copy-Item (Join-Path $out 'setup\TandemSetup.exe') $out

$mb = [math]::Round((Get-Item (Join-Path $out 'TandemSetup.exe')).Length / 1MB, 1)
Write-Host "Gotowe: $out\TandemSetup.exe ($mb MB)" -ForegroundColor Green
