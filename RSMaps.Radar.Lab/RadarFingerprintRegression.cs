using RSMaps.Radar.Listener.Services;

/// <summary>
/// Regresión de huella de deduplicación cross-post (Fase B, paso 1).
/// Modo Lab: RADAR_LAB_MODE=fingerprint-regression
///
/// Casos, basados en la regresión Rosa Linda / Lupita del contexto:
/// el mismo mensaje en dos grupos debe dar la misma huella y la
/// segunda vez debe contarse como duplicado, con una sola alerta.
/// Un cambio de precio o de zona debe dar otra huella.
/// </summary>
internal static class RadarFingerprintRegression
{
    public static void Run()
    {
        Console.WriteLine("==============================================");
        Console.WriteLine("REGRESION HUELLA DEDUP CROSS-POST");
        Console.WriteLine("==============================================");

        const string texto = "Busco casa en renta en Jardines de Durango, 3 recamaras, 2 banos, mascotas, maximo $15,000.";
        const string telefono = "6181234567";

        // A: mismo texto, otro grupo -> misma huella.
        string? huellaA = RadarMessageFingerprint.Calcular(texto, telefono);
        string? huellaB = RadarMessageFingerprint.Calcular(texto, telefono);
        Verificar(huellaA is not null && huellaA == huellaB,
            "A: mismo texto y autor deben dar la misma huella.");

        // B: acentos, mayúsculas y espacios de más no cambian la huella.
        string? huellaC = RadarMessageFingerprint.Calcular(
            "  BUSCO CASA en renta en Jardines de Durango, 3 recámaras, 2 baños, mascotas, máximo $15,000. ",
            telefono);
        Verificar(huellaA == huellaC,
            "B: acentos, mayúsculas y espacios no deben cambiar la huella.");

        // C: otro precio -> otra huella (no se come demandas distintas).
        string? huellaD = RadarMessageFingerprint.Calcular(
            "Busco casa en renta en Jardines de Durango, 3 recamaras, 2 banos, mascotas, maximo $10,000.",
            telefono);
        Verificar(huellaD is not null && huellaD != huellaA,
            "C: cambiar el precio debe dar otra huella.");

        // D: otro autor -> otra huella.
        string? huellaE = RadarMessageFingerprint.Calcular(texto, "6187654321");
        Verificar(huellaE is not null && huellaE != huellaA,
            "D: otro autor con el mismo texto debe dar otra huella.");

        // E: texto vacío -> sin huella, no se deduplica.
        Verificar(RadarMessageFingerprint.Calcular("   ", telefono) is null,
            "E: texto vacío no debe tener huella.");

        // F: almacén durable, ventana de 72 h, segundo grupo duplicado.
        string ruta = Path.Combine(Path.GetTempPath(), $"radar-fingerprints-test-{Guid.NewGuid():N}.json");
        try
        {
            var almacen = new RadarFingerprintStore(ruta, ventanaHoras: 72);
            DateTime ahora = DateTime.UtcNow;
            bool primero = almacen.TryReclamar(huellaA!, "INVENTARIOS Y PROSPECTOS", "msg-1", ahora, out _);
            bool segundo = almacen.TryReclamar(huellaA!, "Leones Inmobiliarios Dgo", "msg-2", ahora, out string? primerChat);
            Verificar(!primero, "F: la primera vez no es duplicado.");
            Verificar(segundo, "F: la segunda vez en otro grupo sí es duplicado.");
            Verificar(primerChat == "INVENTARIOS Y PROSPECTOS",
                "F: el duplicado debe conservar el primer chat de origen.");

            // G: el almacén sobrevive a reinicio (se recarga del archivo).
            var recargado = new RadarFingerprintStore(ruta, ventanaHoras: 72);
            bool tercero = recargado.TryReclamar(huellaA!, "Terrenos en venta Dgo", "msg-3", ahora, out _);
            Verificar(tercero, "G: tras reiniciar, la huella sigue siendo duplicado.");
            Verificar(recargado.Count == 1, "G: debe haber una sola huella guardada.");

            // H: fuera de ventana (72 h) se trata como nuevo.
            bool fueraVentana = recargado.TryReclamar(huellaA!, "Terrenos en venta Dgo", "msg-4",
                ahora.AddHours(73), out _);
            Verificar(!fueraVentana, "H: fuera de la ventana de 72 h se trata como nuevo.");
        }
        finally
        {
            if (File.Exists(ruta))
                File.Delete(ruta);
        }

        Console.WriteLine("RADAR_FINGERPRINT_REGRESSION_OK");
    }

    private static void Verificar(bool condicion, string mensaje)
    {
        if (!condicion)
            throw new InvalidOperationException("FALLO: " + mensaje);
        Console.WriteLine("  ✓ " + mensaje);
    }
}
