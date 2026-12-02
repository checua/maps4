using System.Text.Json;

namespace RSMaps.Radar.Listener.Services;

/// <summary>
/// Archivo de salud del Listener (Fase A, blindaje).
///
/// El heartbeat ya existe y sincroniza configuración cada 60 s, pero
/// solo escribe en consola: si el proceso se cae, la PC se apaga o
/// se pierde la sesión de WhatsApp Web, nadie se entera.
///
/// Este archivo, radar-health.json junto al ejecutable, se actualiza
/// al final de cada barrido con la última vez visto, el último
/// barrido, contadores y el último error. El watchdog
/// (tools/Watch-RadarListener.ps1) lo lee: si el proceso no corre,
/// lo arranca; si el archivo tiene más de 15 minutos sin actualizar
/// con el proceso corriendo, registra que WhatsApp puede estar atorado.
///
/// No envía nada por sí solo. Es la señal que el watchdog y J leen.
/// </summary>
public static class RadarHealthFile
{
    private static readonly string Ruta =
        Path.Combine(AppContext.BaseDirectory, "radar-health.json");

    private static int _mensajesVistos;
    private static int _duplicadosOmitidos;
    private static int _erroresDom;
    private static DateTime? _ultimoMensajeUtc;
    private static string? _ultimoError;

    public static void RegistrarMensaje(DateTime? detectadoUtc = null)
    {
        Interlocked.Increment(ref _mensajesVistos);
        _ultimoMensajeUtc = (detectadoUtc ?? DateTime.UtcNow).ToUniversalTime();
    }

    public static void RegistrarDuplicado() =>
        Interlocked.Increment(ref _duplicadosOmitidos);

    public static void RegistrarErrorDom(string detalle)
    {
        Interlocked.Increment(ref _erroresDom);
        _ultimoError = detalle.Length <= 300 ? detalle : detalle[..300];
    }

    public static void Escribir(bool whatsappConectado, DateTime ultimoBarridoUtc)
    {
        try
        {
            var salud = new
            {
                actualizadoUtc = DateTime.UtcNow.ToString("o"),
                whatsappConectado,
                ultimoBarridoUtc = ultimoBarridoUtc.ToString("o"),
                ultimoMensajeUtc = _ultimoMensajeUtc?.ToString("o"),
                mensajesVistos = _mensajesVistos,
                duplicadosOmitidos = _duplicadosOmitidos,
                erroresDom = _erroresDom,
                ultimoError = _ultimoError
            };
            string json = JsonSerializer.Serialize(salud, new JsonSerializerOptions { WriteIndented = true });
            string temporal = Ruta + ".tmp";
            File.WriteAllText(temporal, json);
            File.Move(temporal, Ruta, overwrite: true);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ⚠ No pude escribir radar-health.json: {ex.Message}");
        }
    }
}
