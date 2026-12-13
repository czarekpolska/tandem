# Buduje Tandem (Release) i instaluje do %LOCALAPPDATA%\Programs\Tandem.
# Po starcie Tandem sam ustawia autostart i "Wyślij do" na nową ścieżkę.
# Uruchom: powershell -ExecutionPolicy Bypass -File tools\install.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$project = Join-Path $root 'windows\Tandem.Windows\Tandem.Windows.csproj'
$target = Join-Path $env:LOCALAPPDATA 'Programs\Tandem'

Write-Host 'Zamykam działający Tandem...'
Get-Process Tandem -ErrorAction SilentlyContinue | Stop-Process -Force
Start-Sleep -Milliseconds 800

Write-Host "Buduję do $target ..."
dotnet publish $project -c Release -o $target --nologo -v q
if ($LASTEXITCODE -ne 0) { throw 'Budowanie nie powiodło się.' }

$exe = Join-Path $target 'Tandem.exe'

# Skrót w menu Start.
$startMenu = Join-Path ([Environment]::GetFolderPath('Programs')) 'Tandem.lnk'
$shell = New-Object -ComObject WScript.Shell
$lnk = $shell.CreateShortcut($startMenu)
$lnk.TargetPath = $exe
$lnk.IconLocation = "$exe,0"
$lnk.Description = 'Tandem – iPhone i PC razem'
$lnk.Save()

Write-Host 'Uruchamiam Tandem...'
Start-Process $exe
Write-Host "Gotowe: $exe" -ForegroundColor Green
