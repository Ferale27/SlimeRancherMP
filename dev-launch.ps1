param(
    [switch]$Build,
    [int]$Port = 27015,
    [int]$Width = 1260,
    [int]$Height = 900,
    [string]$Save = ""
)

$ErrorActionPreference = "Stop"

$srcDir = Split-Path -Parent $MyInvocation.MyCommand.Path
$gameDir = "C:\Program Files (x86)\Steam\steamapps\common\Slime Rancher"
$exePath = "$gameDir\SlimeRancher.exe"

if (-not (Test-Path $exePath)) {
    throw "No se encontro SlimeRancher.exe en: $exePath"
}

# 1. Cerrar instancias previas para liberar SlimeRancherMP.dll y evitar ventanas duplicadas
$existing = Get-Process -Name "SlimeRancher" -ErrorAction SilentlyContinue
if ($existing) {
    Write-Host "Cerrando instancias previas de Slime Rancher..." -ForegroundColor Yellow
    $existing | Stop-Process -Force
    $existing | ForEach-Object {
        try { $_.WaitForExit(5000) | Out-Null } catch {}
    }
    Start-Sleep -Milliseconds 300
}

# 2. Compilar si se indico -Build
if ($Build) {
    Write-Host "Compilando SlimeRancherMP..." -ForegroundColor Cyan
    & "$srcDir\build.ps1"
}

# 3. Preparar argumentos para Host y Cliente (ventana normal con barra de titulo para poder moverla)
$hostArgs = @(
    "-screen-fullscreen", "0",
    "-screen-width", $Width,
    "-screen-height", $Height,
    "-srmp-host",
    "-srmp-port", $Port,
    "-srmp-name", "Host",
    "-srmp-pos", "8,40",
    "-srmp-size", "${Width}x${Height}"
)
if (-not [string]::IsNullOrWhiteSpace($Save)) {
    $hostArgs += @("-srmp-save", $Save)
}

$clientX = $Width + 20
$clientArgs = @(
    "-screen-fullscreen", "0",
    "-screen-width", $Width,
    "-screen-height", $Height,
    "-srmp-client",
    "-srmp-ip", "127.0.0.1",
    "-srmp-port", $Port,
    "-srmp-name", "Cliente",
    "-srmp-pos", "${clientX},40",
    "-srmp-size", "${Width}x${Height}"
)

Write-Host "Lanzando Host (${Width}x${Height})..." -ForegroundColor Green
$hostProc = Start-Process -FilePath $exePath -WorkingDirectory $gameDir -ArgumentList $hostArgs -PassThru

Start-Sleep -Milliseconds 500

Write-Host "Lanzando Cliente (${Width}x${Height})..." -ForegroundColor Green
$clientProc = Start-Process -FilePath $exePath -WorkingDirectory $gameDir -ArgumentList $clientArgs -PassThru

# 4. Posicionar ambas ventanas lado a lado
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class Win32WindowHelper {
    [DllImport("user32.dll", SetLastError = true)]
    public static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, bool bRepaint);
}
"@

function Move-ProcessWindow([System.Diagnostics.Process]$proc, [int]$x, [int]$y, [int]$w, [int]$h) {
    $deadline = (Get-Date).AddSeconds(15)
    while ((Get-Date) -lt $deadline) {
        if ($proc.HasExited) { return }
        $proc.Refresh()
        if ($proc.MainWindowHandle -ne [IntPtr]::Zero) {
            [Win32WindowHelper]::MoveWindow($proc.MainWindowHandle, $x, $y, $w, $h, $true) | Out-Null
            return
        }
        Start-Sleep -Milliseconds 200
    }
}

Move-ProcessWindow -proc $hostProc -x 0 -y 40 -w $Width -h $Height
Move-ProcessWindow -proc $clientProc -x ($Width + 10) -y 40 -w $Width -h $Height

Write-Host "Listo: Host (izquierda) y Cliente (derecha) se conectaran automaticamente." -ForegroundColor Cyan
