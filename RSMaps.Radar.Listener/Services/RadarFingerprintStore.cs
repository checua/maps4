using System.Text.Json;

namespace RSMaps.Radar.Listener.Services;

/// <summary>
/// Almacén durable local de huellas de RADAR (Fase B, paso 1).
///
/// Guarda en un JSON junto al ejecutable las huellas vistas, con su
/// primer chat, primer MessageId y fecha de primera detección, más
/// la lista de chats donde apareció. Sobrevive a reinicios del
/// Listener, a diferencia de idsConocidosPorChat, que es solo memoria.
///
/// Ventana: una huella vista hace más de VentanaHoras se trata como
/// nueva (el asesor reposteó la misma demanda días después).
/// Por defecto 72 horas; se cambia con RADAR_DEDUP_WINDOW_HOURS.
///
/// Esto es el paso 1 local. El paso 2, cuando toque, es reclamar la
/// misma huella en RSMaps (SQL Azure) para que dos Agents no alerten
/// dos veces; la función de huella es la misma y no cambia.
///
/// Si el archivo está corrupto, se respalda como .corrupto-<fecha>
/// y se arranca vacío, sin tumbar el Listener.
/// </summary>
public sealed class RadarFingerprintStore
{
    public sealed class Registro
    {
        public string Huella { get; set; } = "";
        public string PrimerChat { get; set; } = "";
        public string PrimerMessageId { get; set; } = "";
        public DateTime PrimerDetectadoUtc { get; set; }
        public List<string> Chats { get; set; } = [];
        public int VecesVisto { get; set; }
    }

    private sealed class Archivo
    {
        public List<Registro> Huellas { get; set; } = [];
    }

    private readonly string _ruta;
    private readonly TimeSpan _ventana;
    private readonly Dictionary<string, Registro> _huellas = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _candado = new();

    public int VentanaHoras { get; }
    public int Count { get { lock (_candado) return _huellas.Count; } }

    public RadarFingerprintStore(string? ruta = null, int? ventanaHoras = null)
    {
        _ruta = ruta ?? Path.Combine(AppContext.BaseDirectory, "radar-fingerprints.json");
        int horas = ventanaHoras ?? LeerVentanaDesdeEntorno();
        VentanaHoras = horas <= 0 ? 72 : horas;
        _ventana = TimeSpan.FromHours(VentanaHoras);
        Cargar();
    }

    public static int LeerVentanaDesdeEntorno()
    {
        string? valor = Environment.GetEnvironmentVariable("RADAR_DEDUP_WINDOW_HOURS")?.Trim();
        return int.TryParse(valor, out int horas) && horas > 0 ? horas : 72;
    }

    /// <summary>
    /// Reclama una huella. Devuelve true si YA existía dentro de la
    /// ventana (duplicado cross-post) y false si es la primera vez.
    /// En ambos casos registra el chat de origen en la lista.
    /// </summary>
    public bool TryReclamar(
        string huella,
        string chatOrigen,
        string messageId,
        DateTime ahoraUtc,
        out string? primerChat)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(huella);
        primerChat = null;

        lock (_candado)
        {
            Podar(ahoraUtc);

            if (_huellas.TryGetValue(huella, out Registro? existente))
            {
                primerChat = existente.PrimerChat;
                existente.VecesVisto++;
                if (!existente.Chats.Contains(chatOrigen, StringComparer.OrdinalIgnoreCase))
                    existente.Chats.Add(chatOrigen);
                Guardar();
                return true;
            }

            _huellas[huella] = new Registro
            {
                Huella = huella,
                PrimerChat = chatOrigen,
                PrimerMessageId = messageId,
                PrimerDetectadoUtc = ahoraUtc,
                Chats = [chatOrigen],
                VecesVisto = 1
            };
            Guardar();
            return false;
        }
    }

    private void Podar(DateTime ahoraUtc)
    {
        var vencidas = _huellas.Values
            .Where(r => ahoraUtc - r.PrimerDetectadoUtc > _ventana)
            .Select(r => r.Huella)
            .ToList();
        foreach (string huella in vencidas)
            _huellas.Remove(huella);
    }

    private void Cargar()
    {
        try
        {
            if (!File.Exists(_ruta))
                return;

            string json = File.ReadAllText(_ruta);
            Archivo? archivo = JsonSerializer.Deserialize<Archivo>(json);
            if (archivo?.Huellas is null)
                return;

            DateTime ahora = DateTime.UtcNow;
            foreach (Registro registro in archivo.Huellas)
            {
                if (string.IsNullOrWhiteSpace(registro.Huella))
                    continue;
                if (ahora - registro.PrimerDetectadoUtc > _ventana)
                    continue;
                _huellas[registro.Huella] = registro;
            }
        }
        catch (Exception ex)
        {
            try
            {
                string respaldo = _ruta + ".corrupto-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss");
                File.Move(_ruta, respaldo);
                Console.WriteLine($"  ⚠ Huellas RADAR corruptas, respaldo en {respaldo}: {ex.Message}");
            }
            catch
            {
                Console.WriteLine($"  ⚠ Huellas RADAR corruptas y no se pudo respaldar: {ex.Message}");
            }
            _huellas.Clear();
        }
    }

    private void Guardar()
    {
        var archivo = new Archivo { Huellas = _huellas.Values.ToList() };
        string json = JsonSerializer.Serialize(archivo, new JsonSerializerOptions { WriteIndented = true });
        string temporal = _ruta + ".tmp";
        File.WriteAllText(temporal, json);
        File.Move(temporal, _ruta, overwrite: true);
    }
}
