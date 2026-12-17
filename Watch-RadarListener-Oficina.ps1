# Watchdog de RADAR Listener — versión oficina (basada en tools/Watch-RadarListener.ps1).
#
# Diferencia clave con la versión del repo: el Listener de oficina NO se
# arranca con el exe/dll directo, porque entonces pierde las variables
# de entorno (RSMAPS_BASE_URL a Azure, RADAR_AGENT_CONFIG_PATH a
# agent-che.json, RADAR_INTELLIGENCE_MODE=central, fallback 0).
# Por eso, si el Listener no corre, este watchdog arranca
# Arrancar-RadarProduccion.ps1, que ya pone esas variables.
#
# Uso (una vez, para probar, desde C:\Proyectos\RSMaps):
#   powershell -ExecutionPolicy Bypass -File .\Watch-RadarListener-Oficina.ps1
#
# Para que corra solo: Programador de tareas de Windows, al iniciar
# sesión y cada 5 minutos, con esa misma línea de comando.
# El archivo de salud que revisa es el de bin\Release\net10.0\radar-health.json.
# Si el proceso corre pero la salud lleva más de 15 min sin actualizar,
# solo lo registra en radar-watchdog.log; no mata el proceso.

param(
    [int]$SaludMaxMinutos = 15
)

$ErrorActionPreference = "Stop"
$raiz = "C:\Proyectos\RSMaps"
$log = Join-Path $raiz "radar-watchdog.log"
$salud = Join-Path $raiz "RSMaps.Radar.Listener\bin\Release\net10.0\radar-health.json"
$arranque = Join-Path $raiz "Arrancar-RadarProduccion.ps1"

function Escribir-Log([string]$mensaje) {
    $linea = "$(Get-Date -Format 'yyyy-MM-dd HH:mm:ss') $mensaje"
    Add-Content -Path $log -Value $linea
    Write-Output $linea
}

# OJO: cuando el Listener corre con `dotnet RSMaps.Radar.Listener.dll`,
# el proceso se llama "dotnet", no "RSMaps.Radar.Listener". Por eso la
# versión anterior nunca lo veía corriendo y lo arrancaba una y otra vez
# (el segundo intento moría por el candado de instancia única).
# Aquí se busca por la línea de comandos del proceso dotnet.
$proceso = Get-CimInstance Win32_Process -Filter "Name='dotnet.exe'" -ErrorAction SilentlyContinue |
    Where-Object { $_.CommandLine -like "*RSMaps.Radar.Listener.dll*" } |
    Select-Object -First 1
if ($null -eq $proceso) {
    Escribir-Log "RADAR Listener no corre; arrancando con Arrancar-RadarProduccion.ps1."
    if (-not (Test-Path $arranque)) {
        Escribir-Log "ERROR: no existe $arranque"
        exit 1
    }
    Start-Process -FilePath "powershell" -ArgumentList "-ExecutionPolicy Bypass -File `"$arranque`"" -WorkingDirectory $raiz
    Escribir-Log "RADAR Listener arrancado."
    exit 0
}

if (-not (Test-Path $salud)) {
    Escribir-Log "AVISO: proceso corre pero no hay radar-health.json todavia."
    exit 0
}

$edad = (Get-Date) - (Get-Item $salud).LastWriteTime
if ($edad.TotalMinutes -gt $SaludMaxMinutos) {
    Escribir-Log "AVISO: radar-health.json sin actualizar hace $([int]$edad.TotalMinutes) min; WhatsApp puede estar atorado o la sesion perdida. Revisa la ventana del Listener."
    exit 0
}

Escribir-Log "OK: proceso corre y salud actualizada hace $([int]$edad.TotalMinutes) min."
