# Watchdog de RADAR Listener (Fase A, blindaje).
#
# Qué hace:
#   1. Si el proceso RSMaps.Radar.Listener no está corriendo, lo arranca.
#   2. Si está corriendo pero radar-health.json tiene más de 15 minutos
#      sin actualizar, lo registra: WhatsApp Web puede estar atorado o
#      la sesión perdida, aunque el proceso siga vivo.
#
# Uso (una vez, para probar):
#   powershell -ExecutionPolicy Bypass -File .\tools\Watch-RadarListener.ps1 -ListenerExe "C:\Proyectos\RSMaps\RSMaps.Radar.Listener\bin\Release\net10.0\RSMaps.Radar.Listener.exe"
#
# Para que corra solo: Programador de tareas de Windows, al iniciar
# sesión y cada 5 minutos, con esa misma línea de comando.
# El Listener se publica antes con Visual Studio 2026 (Web Deploy no,
# es un exe de consola: compilar en Release y tomar el exe de bin).
#
# Si el Listener se corre con `dotnet RSMaps.Radar.Listener.dll` en
# lugar de exe, pasa -ListenerDll con la ruta del dll y deja
# -ListenerExe vacío.
param(
    [string]$ListenerExe = "",
    [string]$ListenerDll = "",
    [int]$SaludMaxMinutos = 15
)

$ErrorActionPreference = "Stop"
$directorio = Split-Path -Parent $MyInvocation.MyCommand.Path
$raiz = Split-Path -Parent $directorio
$log = Join-Path $raiz "radar-watchdog.log"

function Escribir-Log([string]$mensaje) {
    $linea = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $mensaje"
    Add-Content -Path $log -Value $linea
    Write-Output $linea
}

if ([string]::IsNullOrWhiteSpace($ListenerExe) -and [string]::IsNullOrWhiteSpace($ListenerDll)) {
    # Valor por defecto: exe publicado junto al repo en la PC de trabajo.
    # Ajusta esta ruta a tu publicación Release antes de programarlo.
    $ListenerExe = Join-Path $raiz "RSMaps.Radar.Listener\bin\Release\net10.0\RSMaps.Radar.Listener.exe"
}

$proceso = Get-Process -Name "RSMaps.Radar.Listener" -ErrorAction SilentlyContinue
if ($null -eq $proceso) {
    Escribir-Log "RADAR Listener no corre; arrancando."
    if (-not [string]::IsNullOrWhiteSpace($ListenerExe)) {
        if (-not (Test-Path $ListenerExe)) {
            Escribir-Log "ERROR: no existe el exe: $ListenerExe"
            exit 1
        }
        Start-Process -FilePath $ListenerExe -WorkingDirectory (Split-Path -Parent $ListenerExe)
    } else {
        if (-not (Test-Path $ListenerDll)) {
            Escribir-Log "ERROR: no existe el dll: $ListenerDll"
            exit 1
        }
        Start-Process -FilePath "dotnet" -ArgumentList "`"$ListenerDll`"" -WorkingDirectory (Split-Path -Parent $ListenerDll)
    }
    Escribir-Log "RADAR Listener arrancado."
    exit 0
}

# El proceso corre: ¿está avanzando? La salud se escribe al final
# de cada barrido en radar-health.json, junto al ejecutable.
$salud = $null
if (-not [string]::IsNullOrWhiteSpace($ListenerExe)) {
    $salud = Join-Path (Split-Path -Parent $ListenerExe) "radar-health.json"
} else {
    $salud = Join-Path (Split-Path -Parent $ListenerDll) "radar-health.json"
}

if (-not (Test-Path $salud)) {
    Escribir-Log "AVISO: proceso corre pero no hay radar-health.json todavía."
    exit 0
}

$edad = (Get-Date) - (Get-Item $salud).LastWriteTime
if ($edad.TotalMinutes -gt $SaludMaxMinutos) {
    Escribir-Log "AVISO: radar-health.json sin actualizar hace $([int]$edad.TotalMinutes) min; WhatsApp puede estar atorado o la sesión perdida. Revisa la ventana del Listener."
    exit 0
}

Escribir-Log "OK: proceso corre y salud actualizada hace $([int]$edad.TotalMinutes) min."
