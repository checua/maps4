using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace RSMaps.Radar.Listener.Services;

/// <summary>
/// Huella de contenido para deduplicación cross-post de RADAR.
///
/// Un mismo mensaje reposteado en otro grupo de WhatsApp tiene otro
/// MessageId y otro ChatOrigen, así que la clave durable
/// (IdAgent, ChatOrigen, MessageId) no lo detecta como duplicado.
/// La huella depende solo del contenido propio del mensaje y del
/// teléfono del autor, nunca del chat ni del MessageId.
///
/// Reglas:
/// - Se usa TextoPropio, nunca el texto citado (TextoCitado).
/// - Normalización: minúsculas, sin acentos, sin puntuación ni
///   emojis, espacios colapsados. "BUSCO  casa" y "busco casa"
///   dan la misma huella.
/// - Si el texto está vacío, no hay huella (null) y no se deduplica.
/// - El teléfono se normaliza a solo dígitos. Un autor distinto
///   con el mismo texto da otra huella.
/// </summary>
public static class RadarMessageFingerprint
{
    public static string? Calcular(string? textoPropio, string? telefono)
    {
        string normalizado = NormalizarTexto(textoPropio);
        if (string.IsNullOrWhiteSpace(normalizado))
            return null;

        string telefonoNormalizado = NormalizarTelefono(telefono);
        string entrada = string.IsNullOrWhiteSpace(telefonoNormalizado)
            ? normalizado
            : telefonoNormalizado + "|" + normalizado;

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(entrada));
        return Convert.ToHexString(hash);
    }

    public static string NormalizarTexto(string? texto)
    {
        if (string.IsNullOrWhiteSpace(texto))
            return string.Empty;

        // Quita acentos descomponiendo a Forma D y eliminando
        // las marcas diacríticas (NonSpacingMark).
        string descompuesto = texto.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(descompuesto.Length);
        foreach (char c in descompuesto)
        {
            UnicodeCategory categoria = CharUnicodeInfo.GetUnicodeCategory(c);
            if (categoria == UnicodeCategory.NonSpacingMark)
                continue;
            if (char.IsLetterOrDigit(c) || char.IsWhiteSpace(c))
                sb.Append(char.ToLowerInvariant(c));
            else
                sb.Append(' ');
        }

        // Colapsa espacios y recorta.
        string[] partes = sb.ToString()
            .Split([' ', '\t', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        return string.Join(" ", partes);
    }

    public static string NormalizarTelefono(string? telefono)
    {
        if (string.IsNullOrWhiteSpace(telefono))
            return string.Empty;

        var sb = new StringBuilder(telefono.Length);
        foreach (char c in telefono)
        {
            if (char.IsDigit(c))
                sb.Append(c);
        }
        return sb.ToString();
    }
}
