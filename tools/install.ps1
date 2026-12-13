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

# --- Kamera wirtualna (TandemCam.dll) ---
# DLL budują GitHub Actions: https://github.com/czarekpolska/tandem/releases/download/camera/TandemCam.dll
# Pobierz ją do folderu Pobrane (albo native\bin). Usługa kamery Windows (Frame Server) działa jako
# LocalService i nie widzi folderu użytkownika, więc DLL ląduje w C:\Program Files\Tandem (raz pyta o admina).
$camSource = @(
    (Join-Path $root 'native\bin\TandemCam.dll'),
    (Join-Path (New-Object -ComObject Shell.Application).Namespace('shell:Downloads').Self.Path 'TandemCam.dll')
) | Where-Object { Test-Path $_ } | Sort-Object { (Get-Item $_).LastWriteTime } -Descending | Select-Object -First 1
$camTarget = Join-Path $env:ProgramFiles 'Tandem\TandemCam.dll'

if ($camSource) {
    $same = (Test-Path $camTarget) -and ((Get-FileHash $camSource).Hash -eq (Get-FileHash $camTarget).Hash)
    if ($same) {
        Write-Host 'Kamera Tandem Camera jest aktualna.'
    } else {
        Write-Host "Instaluję kamerę z $camSource (Windows zapyta o uprawnienia administratora)..."
        Unblock-File $camSource -ErrorAction SilentlyContinue
        $elevated = @"
`$ErrorActionPreference = 'Stop'
Stop-Service FrameServer, FrameServerMonitor -Force -ErrorAction SilentlyContinue
New-Item -ItemType Directory -Force (Split-Path '$camTarget') | Out-Null
Copy-Item -Force '$camSource' '$camTarget'
Start-Process regsvr32.exe -ArgumentList '/s', '"$camTarget"' -Wait
"@
        $encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($elevated))
        $p = Start-Process powershell.exe -Verb RunAs -Wait -PassThru -ArgumentList '-NoProfile', '-EncodedCommand', $encoded
        if ($p.ExitCode -eq 0) { Write-Host 'Kamera zainstalowana.' -ForegroundColor Green }
        else { Write-Warning "Instalacja kamery nie powiodła się (kod $($p.ExitCode))." }
    }
} else {
    Write-Host 'Pomijam kamerę: brak TandemCam.dll w Pobranych (pobierz z Releases "camera").' -ForegroundColor Yellow
}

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
