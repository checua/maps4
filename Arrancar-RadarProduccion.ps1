# Arrancar el Listener RADAR en produccion (oficina)
# Correlo desde C:\Proyectos\RSMaps, con el mismo usuario que vinculo el Agent.
# Apunta a RSMaps en Azure, inteligencia central, sin fallback local, sin modo seguro.

$env:RSMAPS_BASE_URL = 'https://rsmap.azurewebsites.net'
$env:RADAR_AGENT_CONFIG_PATH = "$env:LOCALAPPDATA\RSMaps\RadarAgent\agent-che.json"
$env:RADAR_INTELLIGENCE_MODE = 'central'
$env:RADAR_CENTRAL_FALLBACK_LOCAL = '0'
$env:RADAR_SAFE_LAB = '0'
Remove-Item Env:RADAR_INTERPRETER -ErrorAction SilentlyContinue

dotnet RSMaps.Radar.Listener\bin\Release\net10.0\RSMaps.Radar.Listener.dll
