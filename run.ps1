param(
    [ValidateSet("Debug", "Release")]
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$dotnet = "C:\Program Files\dotnet\dotnet.exe"
if (!(Test-Path $dotnet)) { $dotnet = (Get-Command dotnet).Source }

# Gracefully close any running Velo window before rebuilding
$running = Get-Process -Name "Velo" -ErrorAction SilentlyContinue
if ($running) {
    Write-Host "Closing running Velo instance..." -ForegroundColor Yellow
    foreach ($proc in $running) {
        try { [void]$proc.CloseMainWindow() } catch {}
    }
    Start-Sleep -Milliseconds 700
    $still = Get-Process -Name "Velo" -ErrorAction SilentlyContinue
    if ($still) {
        foreach ($proc in $still) {
            try { Stop-Process -Id $proc.Id -Force -ErrorAction Stop } catch {
                Write-Warning "Velo (PID $($proc.Id)) dang chay. Hay dong cua so Velo roi chay lai .\run.ps1"
                exit 1
            }
        }
    }
}

Write-Host "Building Velo for Windows 11 ($Configuration, x64)..." -ForegroundColor Cyan
& $dotnet build "$PSScriptRoot\src\Olaz.App\Olaz.App.csproj" -c $Configuration -p:Platform=x64
if ($LASTEXITCODE -ne 0) { exit $LASTEXITCODE }

$exe = "$PSScriptRoot\src\Olaz.App\bin\x64\$Configuration\net9.0-windows10.0.22621.0\win-x64\Velo.exe"
Write-Host "Launching $exe ..." -ForegroundColor Green
Start-Process -FilePath $exe
