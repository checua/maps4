using Microsoft.Playwright;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using RSMaps.Radar.Listener.Config;
using RSMaps.Radar.Listener.Models;
using RSMaps.Radar.Listener.Services;

Console.OutputEncoding = Encoding.UTF8;

Console.WriteLine("==================================");
Console.WriteLine("      RSMaps Radar v0.8.0-matching");
Console.WriteLine("==================================");
Console.WriteLine();

using var instanceLock = RadarAgentInstanceLock.Acquire();

var userDataDir = Path.Combine(AppContext.BaseDirectory, "WhatsAppProfile");

using var playwright = await Playwright.CreateAsync();

// Prueba Linux (Muse): headless y Chromium externo solo si el entorno lo pide.
// En Windows, sin estas variables, el comportamiento es el de siempre.
bool headless = Environment.GetEnvironmentVariable("RADAR_HEADLESS") == "1";
string? chromiumPath = Environment.GetEnvironmentVariable("RADAR_CHROMIUM_PATH")?.Trim();

// Prueba Linux (Muse): la salida a internet va por proxy del entorno.
// Solo se usa si RADAR_USE_ENV_PROXY=1; nunca se imprime su valor.
Proxy? proxy = null;
if (Environment.GetEnvironmentVariable("RADAR_USE_ENV_PROXY") == "1")
{
    string? proxyUrl = Environment.GetEnvironmentVariable("https_proxy")
        ?? Environment.GetEnvironmentVariable("HTTPS_PROXY");
    if (!string.IsNullOrWhiteSpace(proxyUrl)
        && Uri.TryCreate(proxyUrl, UriKind.Absolute, out Uri? proxyUri))
    {
        proxy = new Proxy
        {
            Server = $"{proxyUri.Scheme}://{proxyUri.Host}:{proxyUri.Port}",
            Username = string.IsNullOrEmpty(proxyUri.UserInfo)
                ? null
                : Uri.UnescapeDataString(proxyUri.UserInfo.Split(':')[0]),
            Password = proxyUri.UserInfo.Contains(':')
                ? Uri.UnescapeDataString(proxyUri.UserInfo.Split(':', 2)[1])
                : null
        };
    }
}

var context = await playwright.Chromium.LaunchPersistentContextAsync(
    userDataDir,
    new BrowserTypeLaunchPersistentContextOptions
    {
        Headless = headless,
        ExecutablePath = string.IsNullOrWhiteSpace(chromiumPath) ? null : chromiumPath,
        Proxy = proxy,
        Args = headless ? new[] { "--no-sandbox", "--disable-dev-shm-usage" } : null,
        ViewportSize = headless ? new ViewportSize { Width = 1280, Height = 900 } : null
    });

Console.WriteLine("WhatsApp Web abierto.");
Console.WriteLine("Esperando que cargue la lista de chats...");

var page = await RadarWhatsAppSession.ObtenerPaginaActivaAsync(context);

await RadarWhatsAppChatDiscovery.DescubrirYReportarAsync(
    page,
    RadarSettings.ConfiguracionAgente);

var chatsIniciales = RadarSettings.ChatsMonitoreados;

// Blindaje Fase A + dedup Fase B: huellas durables en disco.
// Si el archivo está corrupto, el almacén arranca vacío sin tumbar el Listener.
var huellasRadar = new RadarFingerprintStore();
Console.WriteLine($"Huellas RADAR cargadas: {huellasRadar.Count} (ventana {huellasRadar.VentanaHoras} h).");

Console.WriteLine();
Console.WriteLine("Chats configurados para Radar:");
foreach (var chat in chatsIniciales)
    Console.WriteLine($"  • {chat}");
Console.WriteLine(RadarSettings.ModoSeguroLab
    ? "Chat de alertas: (bloqueado por MODO SEGURO LAB)"
    : $"Chat de alertas: {AlertSettings.ChatDestino}");

var idsConocidosPorChat = new Dictionary<string, HashSet<string>>(
    StringComparer.OrdinalIgnoreCase);

// Tracks successful partial deliveries while a multi-request message is pending.
// This prevents re-sending already confirmed alerts during an in-process retry.
var enviosConfirmadosPorSolicitud = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

// LAB-only state used to simulate one failed delivery followed by recovery.
var entregasLabFalladasUnaVez = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

// Durable deliveries found on the first server query belong to a previous Agent process.
// They remain eligible for recovery until they are confirmed ENVIADO.
var entregasPendientesAlArranque = new HashSet<long>();
var capturarPendientesAlArranque = true;

IRadarInterpreter interpreter = RadarInterpreterFactory.Create();
Console.WriteLine($"Intérprete Radar: {interpreter.GetType().Name}");

Console.WriteLine();
Console.WriteLine("Inicializando chats...");

foreach (var chat in chatsIniciales)
{
    if (!await AbrirChat(page, chat))
    {
        Console.WriteLine($"⚠ No pude localizar '{chat}' ni con sus términos alternativos.");
        continue;
    }

    var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    await EstabilizarMensajesChat(page, ids);
    idsConocidosPorChat[chat] = ids;
    Console.WriteLine($"✓ {chat}: {ids.Count} mensajes actuales registrados.");
}

Console.WriteLine();
Console.WriteLine("Estabilizando historial visible...");

for (var ronda = 1; ronda <= 3; ronda++)
{
    var mensajesAntes = idsConocidosPorChat.Values.Sum(ids => ids.Count);

    foreach (var chat in idsConocidosPorChat.Keys.ToList())
    {
        if (!await AbrirChat(page, chat))
            continue;

        await EstabilizarMensajesChat(page, idsConocidosPorChat[chat]);
    }

    var mensajesDespues = idsConocidosPorChat.Values.Sum(ids => ids.Count);
    var mensajesAdicionales = mensajesDespues - mensajesAntes;

    Console.WriteLine(
        $"  Ronda {ronda}: {mensajesAdicionales} mensaje(s) adicional(es) absorbido(s).");

    if (mensajesAdicionales == 0)
    {
        Console.WriteLine("  Historial estable; se omiten rondas adicionales.");
        break;
    }
}

Console.WriteLine();
Console.WriteLine("==================================");
Console.WriteLine("          RADAR ACTIVO");
Console.WriteLine("==================================");
if (RadarSettings.ModoSeguroLab)
{
    Console.WriteLine("🧪 MODO SEGURO LAB: detección y matching activos; envío de WhatsApp bloqueado.");
    Console.WriteLine("Las coincidencias se mostrarán únicamente en consola.");
}
else
{
    Console.WriteLine($"Las solicitudes nuevas se enviarán a {AlertSettings.ChatDestino}.");
    Console.WriteLine($"Después del envío Radar volverá al chat origen e intentará marcar {AlertSettings.ChatDestino} como no leído.");
}
Console.WriteLine("CTRL+C para terminar.");
Console.WriteLine();

while (true)
{
    try
    {
        page = await RadarWhatsAppSession.ObtenerPaginaActivaAsync(context, page);
        await RadarWhatsAppChatDiscovery.ActualizarSiCorrespondeAsync(
            page,
            RadarSettings.ConfiguracionAgente);

        await RecuperarProcesamientosDurablesPendientesAsync(
            page,
            idsConocidosPorChat,
            interpreter,
            enviosConfirmadosPorSolicitud,
            entregasLabFalladasUnaVez);
        await RecuperarEntregasDurablesPendientesAsync(
            page,
            idsConocidosPorChat,
            entregasPendientesAlArranque,
            capturarPendientesAlArranque);
        capturarPendientesAlArranque = false;
        await RecuperarWorkflowsDurablesPendientesAsync(
            page,
            idsConocidosPorChat,
            enviosConfirmadosPorSolicitud,
            entregasLabFalladasUnaVez);

        // Tomamos una fotografía estable de la configuración para este barrido.
        // Si el heartbeat cambia la configuración mientras recorremos los chats,
        // el siguiente ciclo aplicará el nuevo conjunto completo sin mezclar estados.
        var chatsCiclo = RadarSettings.ChatsMonitoreados;
        var inicializadosAhora = await ReconciliarEstadoChatsAsync(
            page,
            chatsCiclo,
            idsConocidosPorChat);

        foreach (var chat in chatsCiclo)
        {
            // Un chat recién agregado primero absorbe su historial visible como línea base.
            // Se empieza a detectar demanda nueva a partir del siguiente barrido.
            if (inicializadosAhora.Contains(chat))
                continue;

            if (!await AbrirChat(page, chat))
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] ⚠ No pude abrir {chat}.");
                continue;
            }

            if (!idsConocidosPorChat.TryGetValue(chat, out var idsConocidos))
            {
                idsConocidos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                await EstabilizarMensajesChat(page, idsConocidos);
                idsConocidosPorChat[chat] = idsConocidos;
                Console.WriteLine(
                    $"  ⚙ Fuente inicializada de forma defensiva: {chat} · " +
                    $"{idsConocidos.Count} mensaje(s) usados como historial base.");
                continue;
            }

            var resultado = await ProcesarMensajesNuevos(page, chat, idsConocidos, interpreter, huellasRadar);

            if (resultado.Revisados > 0)
            {
                Console.WriteLine(
                    $"[{DateTime.Now:HH:mm:ss}] {chat}: {resultado.Revisados} mensaje(s) nuevo(s), " +
                    $"{resultado.Solicitudes.Count} solicitud(es).");
            }

            await ProcesarDemandasInterpretadasAsync(
                page,
                idsConocidos,
                chat,
                resultado.DemandasInterpretadas,
                resultado.Solicitudes,
                enviosConfirmadosPorSolicitud,
                entregasLabFalladasUnaVez);
        }
    }
    catch (PlaywrightException ex)
    {
        Console.WriteLine($"[PLAYWRIGHT] {ex.Message}");

        try
        {
            page = await RadarWhatsAppSession.ObtenerPaginaActivaAsync(
                context,
                page,
                mostrarRecuperacion: true);
        }
        catch (Exception recuperacionEx)
        {
            Console.WriteLine($"[RADAR] No pude recuperar WhatsApp Web: {recuperacionEx.Message}");
        }
    }
    catch (Exception ex)
    {
        Console.WriteLine($"[RADAR] {ex.Message}");
    }

    // Blindaje Fase A: salud al final de cada barrido, para el watchdog.
    RadarHealthFile.Escribir(whatsappConectado: true, ultimoBarridoUtc: DateTime.UtcNow);

    await Task.Delay(RadarSettings.IntervaloRevisionMs);
}

static async Task ProcesarDemandasInterpretadasAsync(
    IPage page,
    HashSet<string> idsConocidos,
    string chatOrigen,
    IReadOnlyCollection<string> demandasInterpretadas,
    IReadOnlyList<SolicitudInmobiliaria> solicitudes,
    HashSet<string> enviosConfirmadosPorSolicitud,
    HashSet<string> entregasLabFalladasUnaVez)
{            foreach (var messageId in demandasInterpretadas)
            {
                var solicitudesMensaje = solicitudes
                    .Where(x => string.Equals(x.MessageId, messageId, StringComparison.OrdinalIgnoreCase))
                    .ToList();

                if (solicitudesMensaje.Count == 0)
                {
                    if (!await ConfirmarAckTerminalAsync(chatOrigen, messageId, "SIN_SOLICITUD_ACCIONABLE"))
                    {
                        Console.WriteLine($"  [PENDING] {messageId}: durable terminal ACK is still pending.");
                        continue;
                    }

                    idsConocidos.Add(messageId);
                    Console.WriteLine($"  [ACK DURABLE] {messageId}: Intelligence finished with no actionable requests.");
                    continue;
                }

                var mensajeCompletado = true;
                var decisionesDelivery = new List<RadarDeliveryDecision>();
                var huboDeliveryCompletado = false;
                var bloqueoSafeLab = false;
                bool permitirDeliveryAlternativas =
                    RadarDeliveryFlowDecision.AlternativasDeliveryHabilitadas();

                for (var indice = 0; indice < solicitudesMensaje.Count; indice++)
                {
                    var solicitud = solicitudesMensaje[indice];
                    MostrarSolicitud(solicitud);

                    RadarDeliveryDecision? accionabilidadDecision =
                        RadarDeliveryFlowDecision.EvaluarAntesDeMatching(solicitud);
                    if (accionabilidadDecision is not null)
                    {
                        decisionesDelivery.Add(accionabilidadDecision);
                        if (accionabilidadDecision.Disposicion == RadarDeliveryDisposition.Retry)
                        {
                            mensajeCompletado = false;
                            Console.WriteLine($"  [PENDING] {accionabilidadDecision.Motivo}");
                            break;
                        }

                        Console.WriteLine($"  [NO MATCHING] {accionabilidadDecision.Motivo}");
                        continue;
                    }

                    RadarMatchingClientResult matching =
                        await RsMapsMatchingClient.ConstruirResultadoAsync(solicitud);
                    solicitud.MatchingResumen = matching.Resumen;
                    Console.WriteLine(
                        $"  MATCH RSMAPS: {solicitud.MatchingResumen.Replace("\r", " ").Replace("\n", " | ")}");

                    RadarDeliveryDecision decision =
                        RadarDeliveryFlowDecision.Evaluar(
                            solicitud,
                            matching,
                            permitirDeliveryAlternativas);
                    decisionesDelivery.Add(decision);

                    if (decision.Disposicion == RadarDeliveryDisposition.Retry)
                    {
                        mensajeCompletado = false;
                        Console.WriteLine($"  [PENDING] {decision.Motivo}");
                        break;
                    }

                    if (!decision.DebePrepararDelivery)
                    {
                        Console.WriteLine($"  [NO ALERT] {decision.Motivo}");
                        continue;
                    }

                    var claveEntrega = ClaveEntrega(messageId, indice, solicitud);
                    var payloadEntrega = ConstruirAlerta(solicitud) + Environment.NewLine + Environment.NewLine + MarcaEntrega(claveEntrega);
                    var pruebaEntregaLab = Environment.GetEnvironmentVariable("RADAR_SAFE_LAB_DELIVERY_TEST")?.Trim();
                    var simularFailOnce = RadarSettings.ModoSeguroLab
                        && string.Equals(pruebaEntregaLab, "fail-once", StringComparison.OrdinalIgnoreCase);

                    if (RadarSettings.ModoSeguroLab && !simularFailOnce)
                    {
                        bloqueoSafeLab = true;
                        Console.WriteLine("  [SAFE LAB] Useful match confirmed; WhatsApp delivery blocked by safe mode.");
                        continue;
                    }

                    RadarDeliveryPrepareClientResult? entregaDurable = null;
                    if (RadarDeliveryClient.Habilitada)
                    {
                        entregaDurable = await RadarDeliveryClient.PrepararAsync(
                            solicitud.ChatOrigen,
                            messageId,
                            indice,
                            claveEntrega,
                            solicitud.IdInmuebleCoincidente,
                            solicitud.MejorCoincidencia,
                            payloadEntrega);

                        if (!entregaDurable.Ok)
                        {
                            mensajeCompletado = false;
                            Console.WriteLine(
                                $"  [PENDING] Durable delivery could not be prepared: {entregaDurable.Detalle}. Message will be retried.");
                            break;
                        }

                        if (entregaDurable.YaEnviado)
                        {
                            huboDeliveryCompletado = true;
                            enviosConfirmadosPorSolicitud.Add(claveEntrega);
                            Console.WriteLine(
                                $"  [DEDUP DURABLE] Delivery #{entregaDurable.IdRadarMessageDelivery} was already confirmed by RSMaps; duplicate WhatsApp send skipped.");
                            continue;
                        }

                        Console.WriteLine(
                            $"  [DELIVERY] Durable delivery #{entregaDurable.IdRadarMessageDelivery} prepared - attempt {entregaDurable.IntentosEntrega}.");
                    }

                    if (enviosConfirmadosPorSolicitud.Contains(claveEntrega))
                    {
                        if (entregaDurable is not null && entregaDurable.IdRadarMessageDelivery > 0)
                        {
                            var confirmacionPendiente = await RadarDeliveryClient.CompletarAsync(
                                entregaDurable.IdRadarMessageDelivery,
                                true,
                                null);

                            if (!confirmacionPendiente.Ok)
                            {
                                mensajeCompletado = false;
                                Console.WriteLine(
                                    $"  [PENDING] Alert was already delivered locally, but durable confirmation is still pending: {confirmacionPendiente.Detalle}.");
                                break;
                            }

                            Console.WriteLine(
                                $"  [DEDUP] Previous local delivery confirmed durably as #{entregaDurable.IdRadarMessageDelivery}; duplicate send skipped.");
                            huboDeliveryCompletado = true;
                            continue;
                        }

                        Console.WriteLine("  [DEDUP] This alert was already delivered during a previous retry; skipping duplicate.");
                        huboDeliveryCompletado = true;
                        continue;
                    }

                    (bool Enviada, bool MarcadoNoLeido, string Detalle) envio;

                    if (simularFailOnce)
                    {
                        if (entregasLabFalladasUnaVez.Add(claveEntrega))
                        {
                            envio = (false, false, "SAFE LAB simulated first delivery failure");
                            Console.WriteLine("  [SAFE LAB TEST] First delivery attempt intentionally failed; no WhatsApp message was sent.");
                        }
                        else
                        {
                            envio = (true, true, "SAFE LAB simulated delivery recovery");
                            Console.WriteLine("  [SAFE LAB TEST] Retry delivery intentionally succeeded; no WhatsApp message was sent.");
                        }
                    }
                    else
                    {
                        envio = await EnviarAlertaPayload(page, payloadEntrega, solicitud.ChatOrigen);

                    }

                    if (!envio.Enviada)
                    {
                        if (entregaDurable is not null && entregaDurable.IdRadarMessageDelivery > 0)
                        {
                            var falloDurable = await RadarDeliveryClient.CompletarAsync(
                                entregaDurable.IdRadarMessageDelivery,
                                false,
                                envio.Detalle);

                            if (!falloDurable.Ok)
                            {
                                Console.WriteLine(
                                    $"  [WARN] Could not persist delivery failure: {falloDurable.Detalle}");
                            }
                        }

                        mensajeCompletado = false;
                        Console.WriteLine(
                            $"  [PENDING] Could not deliver alert to {AlertSettings.ChatDestino}. Stage: {envio.Detalle}. Message will be retried.");
                        break;
                    }

                    enviosConfirmadosPorSolicitud.Add(claveEntrega);

                    if (entregaDurable is not null && entregaDurable.IdRadarMessageDelivery > 0)
                    {
                        var confirmacionDurable = await RadarDeliveryClient.CompletarAsync(
                            entregaDurable.IdRadarMessageDelivery,
                            true,
                            null);

                        if (!confirmacionDurable.Ok)
                        {
                            mensajeCompletado = false;
                            Console.WriteLine(
                                $"  [PENDING] WhatsApp delivery succeeded, but durable confirmation failed: {confirmacionDurable.Detalle}. No duplicate will be sent during this process.");
                            break;
                        }

                        Console.WriteLine(
                            $"  [DELIVERY] Durable delivery #{entregaDurable.IdRadarMessageDelivery} confirmed ENVIADO.");
                    }

                    huboDeliveryCompletado = true;

                    if (envio.MarcadoNoLeido)
                    {
                        Console.WriteLine(
                            $"  [SENT] Alert delivered to {AlertSettings.ChatDestino}, returned to origin and marked unread.");
                    }
                    else
                    {
                        Console.WriteLine(
                            $"  [SENT] Alert delivered to {AlertSettings.ChatDestino}. Could not mark it unread.");
                    }
                }

                if (mensajeCompletado)
                {
                    string? disposicion =
                        RadarDeliveryFlowDecision.ResolverDisposicionTerminalGlobal(
                            decisionesDelivery,
                            bloqueoSafeLab,
                            huboDeliveryCompletado);

                    if (string.IsNullOrWhiteSpace(disposicion))
                    {
                        Console.WriteLine(
                            $"  [PENDING] {messageId}: no terminal disposition is available; message will be retried.");
                        continue;
                    }

                    if (!await ConfirmarAckTerminalAsync(chatOrigen, messageId, disposicion))
                    {
                        Console.WriteLine($"  [PENDING] {messageId}: downstream finished but durable terminal ACK is still pending.");
                        continue;
                    }

                    idsConocidos.Add(messageId);
                    var prefijo = messageId + ":";
                    enviosConfirmadosPorSolicitud.RemoveWhere(
                        x => x.StartsWith(prefijo, StringComparison.OrdinalIgnoreCase));
                    Console.WriteLine($"  [ACK DURABLE] {messageId}: terminal workflow completed ({disposicion}).");
                }
                else
                {
                    Console.WriteLine($"  [PENDING] {messageId}: not acknowledged; retry remains enabled.");
                }
            }
}

static async Task RecuperarProcesamientosDurablesPendientesAsync(
    IPage page,
    Dictionary<string, HashSet<string>> idsConocidosPorChat,
    IRadarInterpreter interpreter,
    HashSet<string> enviosConfirmadosPorSolicitud,
    HashSet<string> entregasLabFalladasUnaVez)
{
    if (!RadarCentralIntelligenceClient.Habilitada)
        return;

    RadarPendingProcessingClientResult consulta = await RadarProcessingRecoveryClient.ListarPendientesAsync();
    if (!consulta.Ok)
    {
        Console.WriteLine($"  [PROCESSING RECOVERY] Could not query durable pending processing: {consulta.Detalle}");
        return;
    }

    if (consulta.Items.Count == 0)
        return;

    Console.WriteLine(
        $"  [PROCESSING RECOVERY] {consulta.Items.Count} durable message(s) require central processing recovery.");

    foreach (RadarPendingProcessingClientItem pendiente in consulta.Items)
    {
        try
        {
            Console.WriteLine(
                $"  [PROCESSING RECOVERY] Message {pendiente.MessageId} from {pendiente.ChatOrigen} resumes after attempt {pendiente.IntentosProcesamiento}.");

            var radarMessage = new RadarMessage
            {
                MessageId = pendiente.MessageId,
                ChatOrigen = pendiente.ChatOrigen,
                Autor = pendiente.Autor,
                Telefono = pendiente.Telefono,
                TextoOriginal = pendiente.MensajeOriginal,
                DetectadoEn = pendiente.DetectadoUtc.Kind == DateTimeKind.Utc
                    ? pendiente.DetectadoUtc.ToLocalTime()
                    : pendiente.DetectadoUtc
            };

            RadarInterpretationResult interpretacion = await interpreter.InterpretarAsync(radarMessage);

            Console.WriteLine(
                $"  [PROCESSING RECOVERY] {pendiente.MessageId}: central processing recovered with {interpretacion.Solicitudes.Count} request(s). Motor: {interpretacion.Motor}.");

            if (!idsConocidosPorChat.TryGetValue(pendiente.ChatOrigen, out HashSet<string>? idsConocidos))
            {
                idsConocidos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                idsConocidosPorChat[pendiente.ChatOrigen] = idsConocidos;
            }

            await ProcesarDemandasInterpretadasAsync(
                page,
                idsConocidos,
                pendiente.ChatOrigen,
                new[] { pendiente.MessageId },
                interpretacion.Solicitudes,
                enviosConfirmadosPorSolicitud,
                entregasLabFalladasUnaVez);
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"  [PROCESSING RECOVERY PENDING] {pendiente.MessageId}: {ex.Message}");
        }
    }
}
static async Task<bool> ConfirmarAckTerminalAsync(
    string chatOrigen,
    string messageId,
    string disposicion)
{
    if (!RadarCentralIntelligenceClient.Habilitada)
        return true;

    RadarTerminalAckClientResult ack = await RadarWorkflowClient.ConfirmarTerminalAsync(
        chatOrigen,
        messageId,
        disposicion);

    if (ack.Ok)
        return true;

    Console.WriteLine($"  [ACK DURABLE PENDING] {messageId}: {ack.Detalle}");
    return false;
}

static async Task RecuperarWorkflowsDurablesPendientesAsync(
    IPage page,
    Dictionary<string, HashSet<string>> idsConocidosPorChat,
    HashSet<string> enviosConfirmadosPorSolicitud,
    HashSet<string> entregasLabFalladasUnaVez)
{
    if (!RadarCentralIntelligenceClient.Habilitada)
        return;

    RadarPendingWorkflowClientResult consulta = await RadarWorkflowClient.ListarPendientesAsync();
    if (!consulta.Ok)
    {
        Console.WriteLine($"  [WORKFLOW RECOVERY] Could not query completed messages with pending downstream work: {consulta.Detalle}");
        return;
    }

    if (consulta.Items.Count == 0)
        return;

    Console.WriteLine(
        $"  [WORKFLOW RECOVERY] {consulta.Items.Count} completed central message(s) still require terminal downstream ACK.");

    foreach (RadarPendingWorkflowClientItem pendiente in consulta.Items)
    {
        try
        {
            RadarInterpretationResult? interpretacion = JsonSerializer.Deserialize<RadarInterpretationResult>(
                pendiente.ResultadoCentralJson,
                new JsonSerializerOptions(JsonSerializerDefaults.Web));

            if (interpretacion is null)
            {
                Console.WriteLine(
                    $"  [WORKFLOW RECOVERY PENDING] {pendiente.MessageId}: persisted central result could not be reconstructed.");
                continue;
            }

            Console.WriteLine(
                $"  [WORKFLOW RECOVERY] {pendiente.MessageId}: resuming downstream from persisted central result ({interpretacion.Solicitudes.Count} request(s)).");

            if (!idsConocidosPorChat.TryGetValue(pendiente.ChatOrigen, out HashSet<string>? idsConocidos))
            {
                idsConocidos = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                idsConocidosPorChat[pendiente.ChatOrigen] = idsConocidos;
            }

            await ProcesarDemandasInterpretadasAsync(
                page,
                idsConocidos,
                pendiente.ChatOrigen,
                new[] { pendiente.MessageId },
                interpretacion.Solicitudes,
                enviosConfirmadosPorSolicitud,
                entregasLabFalladasUnaVez);
        }
        catch (Exception ex)
        {
            Console.WriteLine(
                $"  [WORKFLOW RECOVERY PENDING] {pendiente.MessageId}: {ex.Message}");
        }
    }
}
static async Task RecuperarEntregasDurablesPendientesAsync(
    IPage page,
    Dictionary<string, HashSet<string>> idsConocidosPorChat,
    HashSet<long> entregasPendientesAlArranque,
    bool capturarPendientesAlArranque)
{
    if (!RadarDeliveryClient.Habilitada)
        return;

    RadarPendingDeliveryClientResult consulta = await RadarDeliveryRecoveryClient.ListarPendientesAsync();
    if (!consulta.Ok)
    {
        Console.WriteLine($"  [RECOVERY] Could not query durable pending deliveries: {consulta.Detalle}");
        return;
    }

    if (capturarPendientesAlArranque)
    {
        foreach (RadarPendingDeliveryClientItem item in consulta.Items)
            entregasPendientesAlArranque.Add(item.IdRadarMessageDelivery);

        if (entregasPendientesAlArranque.Count > 0)
        {
            Console.WriteLine(
                $"  [RECOVERY] {entregasPendientesAlArranque.Count} durable delivery(ies) from a previous Agent process detected.");
        }
    }

    foreach (RadarPendingDeliveryClientItem pendiente in consulta.Items)
    {
        bool absorbidaComoHistorial =
            idsConocidosPorChat.TryGetValue(pendiente.ChatOrigen, out HashSet<string>? idsChat) &&
            idsChat.Contains(pendiente.MessageId);

        bool perteneceAProcesoAnterior = entregasPendientesAlArranque.Contains(
            pendiente.IdRadarMessageDelivery);

        // Live pending work created by this process remains owned by the ordinary WhatsApp scanner.
        if (!perteneceAProcesoAnterior && !absorbidaComoHistorial)
            continue;

        string? pruebaEntregaLab = Environment.GetEnvironmentVariable(
            "RADAR_SAFE_LAB_DELIVERY_TEST")?.Trim();
        bool simularFailOnce = RadarSettings.ModoSeguroLab &&
            string.Equals(pruebaEntregaLab, "fail-once", StringComparison.OrdinalIgnoreCase);

        if (RadarSettings.ModoSeguroLab && !simularFailOnce)
        {
            Console.WriteLine(
                $"  [RECOVERY SAFE LAB] Delivery #{pendiente.IdRadarMessageDelivery} remains pending; real WhatsApp delivery is blocked.");
            continue;
        }

        if (string.IsNullOrWhiteSpace(pendiente.PayloadAlerta))
        {
            Console.WriteLine(
                $"  [RECOVERY] Delivery #{pendiente.IdRadarMessageDelivery} has no persisted alert payload; it remains pending.");
            continue;
        }

        // The previous Agent process may have pressed Enter successfully and crashed
        // before RSMaps received the ENVIADO confirmation. Reconcile WhatsApp first.
        bool requiereReconciliacionIncierta = string.Equals(
            pendiente.Estado,
            "PENDIENTE",
            StringComparison.OrdinalIgnoreCase);

        if (requiereReconciliacionIncierta)
        {
            var verificacionEntrega = await VerificarEntregaEnDestinoAsync(page, pendiente.ClaveEntrega);
        if (!verificacionEntrega.Consultada)
        {
            Console.WriteLine(
                $"  [RECOVERY UNCERTAIN] Delivery #{pendiente.IdRadarMessageDelivery} could not be verified in WhatsApp; it remains pending and WILL NOT be resent.");
            continue;
        }

        if (verificacionEntrega.Encontrada)
        {
            RadarDeliveryCompleteClientResult reconciliada = await RadarDeliveryClient.CompletarAsync(
                pendiente.IdRadarMessageDelivery,
                true,
                null);

            if (!reconciliada.Ok)
            {
                Console.WriteLine(
                    $"  [RECOVERY UNCERTAIN] Delivery #{pendiente.IdRadarMessageDelivery} is visible in WhatsApp but RSMaps confirmation failed: {reconciliada.Detalle}");
                continue;
            }

            entregasPendientesAlArranque.Remove(pendiente.IdRadarMessageDelivery);

            Console.WriteLine(
                $"  [RECOVERY RECONCILED] Delivery #{pendiente.IdRadarMessageDelivery} already exists in WhatsApp; duplicate send skipped and RSMaps marked ENVIADO.");
            Console.WriteLine(
                $"  [RECOVERY DELIVERY] {pendiente.MessageId}: delivery reconciled; message-level terminal ACK will be evaluated separately.");
            continue;
        }

        }

        RadarDeliveryPrepareClientResult preparada = await RadarDeliveryClient.PrepararAsync(
            pendiente.ChatOrigen,
            pendiente.MessageId,
            pendiente.SolicitudIndice,
            pendiente.ClaveEntrega,
            pendiente.IdInmueble,
            pendiente.Puntuacion.HasValue ? (double?)pendiente.Puntuacion.Value : null,
            pendiente.PayloadAlerta);

        if (!preparada.Ok)
        {
            Console.WriteLine(
                $"  [RECOVERY] Delivery #{pendiente.IdRadarMessageDelivery} could not be reclaimed: {preparada.Detalle}");
            continue;
        }

        if (preparada.YaEnviado)
        {
            entregasPendientesAlArranque.Remove(pendiente.IdRadarMessageDelivery);

            Console.WriteLine(
                $"  [RECOVERY DEDUP] Delivery #{preparada.IdRadarMessageDelivery} was already ENVIADO; duplicate skipped.");
            continue;
        }

        Console.WriteLine(
            $"  [RECOVERY] Durable delivery #{preparada.IdRadarMessageDelivery} resumed - attempt {preparada.IntentosEntrega}.");

        (bool Enviada, bool MarcadoNoLeido, string Detalle) envio;
        if (simularFailOnce)
        {
            // A recovered delivery already had a prior durable attempt. Once it is reclaimed,
            // the attempt number is > 1, so the LAB recovery succeeds even after process memory reset.
            if (preparada.IntentosEntrega <= 1)
            {
                envio = (false, false, "SAFE LAB simulated first delivery failure during recovery");
                Console.WriteLine(
                    "  [SAFE LAB RECOVERY] First durable attempt intentionally failed; no WhatsApp message was sent.");
            }
            else
            {
                envio = (true, true, "SAFE LAB simulated delivery recovery after Agent restart");
                Console.WriteLine(
                    "  [SAFE LAB RECOVERY] Durable retry succeeded after Agent restart; no WhatsApp message was sent.");
            }
        }
        else
        {
            envio = await EnviarAlertaPayload(
                page,
                pendiente.PayloadAlerta,
                pendiente.ChatOrigen);
        }


        RadarDeliveryCompleteClientResult confirmacion = await RadarDeliveryClient.CompletarAsync(
            preparada.IdRadarMessageDelivery,
            envio.Enviada,
            envio.Enviada ? null : envio.Detalle);

        if (!confirmacion.Ok)
        {
            Console.WriteLine(
                $"  [RECOVERY] Delivery #{preparada.IdRadarMessageDelivery} could not persist its result: {confirmacion.Detalle}");
            continue;
        }

        if (!envio.Enviada)
        {
            Console.WriteLine(
                $"  [RECOVERY PENDING] Delivery #{preparada.IdRadarMessageDelivery} failed again: {envio.Detalle}");
            continue;
        }

        entregasPendientesAlArranque.Remove(pendiente.IdRadarMessageDelivery);

        Console.WriteLine(
            $"  [RECOVERY SENT] Durable delivery #{preparada.IdRadarMessageDelivery} confirmed ENVIADO after restart recovery.");
        Console.WriteLine(
            $"  [RECOVERY DELIVERY] {pendiente.MessageId}: delivery recovered; message-level terminal ACK will be evaluated separately.");
    }
}
static async Task<HashSet<string>> ReconciliarEstadoChatsAsync(
    IPage page,
    IReadOnlyCollection<string> chatsConfigurados,
    Dictionary<string, HashSet<string>> idsConocidosPorChat)
{
    var configurados = chatsConfigurados
        .Where(x => !string.IsNullOrWhiteSpace(x))
        .Select(x => x.Trim())
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    var eliminados = idsConocidosPorChat.Keys
        .Where(chat => !configurados.Contains(chat))
        .ToList();

    foreach (var chat in eliminados)
    {
        idsConocidosPorChat.Remove(chat);
        Console.WriteLine($"  ⚙ Fuente retirada: {chat} · estado local eliminado.");
    }

    var nuevos = chatsConfigurados
        .Where(chat => !idsConocidosPorChat.ContainsKey(chat))
        .Distinct(StringComparer.OrdinalIgnoreCase)
        .ToList();

    var inicializadosAhora = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

    foreach (var chat in nuevos)
    {
        if (!await AbrirChat(page, chat))
        {
            Console.WriteLine(
                $"  ⚠ Fuente nueva pendiente de inicializar: {chat}. " +
                "RADAR volverá a intentarlo en el siguiente barrido.");
            continue;
        }

        var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await EstabilizarMensajesChat(page, ids);
        idsConocidosPorChat[chat] = ids;
        inicializadosAhora.Add(chat);

        Console.WriteLine(
            $"  ⚙ Fuente agregada: {chat} · historial base {ids.Count} mensaje(s); " +
            "solo se procesarán mensajes posteriores.");
    }

    if (eliminados.Count > 0 || nuevos.Count > 0)
    {
        Console.WriteLine(
            $"  ⚙ Estado RADAR reconciliado: {idsConocidosPorChat.Count} fuente(s) activas.");
    }

    return inicializadosAhora;
}

static async Task<bool> AbrirChat(IPage page, string nombreChat)
{
    if (await ClickPorTituloVisible(page, nombreChat) && await EsperarChatAbierto(page, nombreChat))
    {
        Console.WriteLine($"  -> {nombreChat}: abierto desde lista visible.");
        return true;
    }

    await LimpiarBusqueda(page);
    var input = await ObtenerInputBusqueda(page);
    if (input is null)
        return false;

    var terminosBusqueda = RadarSettings.ObtenerTerminosBusqueda(nombreChat).ToList();
    if (terminosBusqueda.Count == 0 &&
        string.Equals(nombreChat, AlertSettings.ChatDestino, StringComparison.OrdinalIgnoreCase))
    {
        terminosBusqueda.Add(nombreChat);
    }

    foreach (var termino in terminosBusqueda)
    {
        try
        {
            Console.WriteLine($"  -> Buscando '{nombreChat}' con: {termino}");

            input = await ObtenerInputBusqueda(page) ?? input;
            // Fill already focuses and replaces the current value. Avoid an explicit ClickAsync:
            // WhatsApp occasionally leaves the search input visually ready while click dispatch stalls.
            await input.FillAsync(termino, new LocatorFillOptions { Timeout = 2_000 });

            var resultadoIdentificado = false;
            for (var intento = 0; intento < 6; intento++)
            {
                await Task.Delay(intento == 0
                    ? RadarSettings.EsperaBusquedaMs
                    : 250);

                if (!await ClickPorTituloVisible(page, nombreChat))
                    continue;

                resultadoIdentificado = true;
                break;
            }

            if (!resultadoIdentificado)
            {
                Console.WriteLine("     resultado visible no identificado tras reintentos.");
                await LimpiarBusqueda(page);
                continue;
            }

            if (await EsperarChatAbierto(page, nombreChat))
            {
                Console.WriteLine("     chat confirmado abierto.");
                await LimpiarBusqueda(page);
                return true;
            }

            Console.WriteLine("     resultado identificado, pero el chat no pudo confirmarse abierto.");
            await LimpiarBusqueda(page);
        }
        catch (Exception ex)
        {
            Console.WriteLine($"     fallo de navegacion acotado: {ex.Message}");
            await LimpiarBusqueda(page);
        }
    }

    await LimpiarBusqueda(page);
    return false;
}

static async Task<bool> ClickPorTituloVisible(IPage page, string nombreChat)
{
    foreach (var candidato in CandidatosTitulo(nombreChat))
    {
        var exacto = page.GetByText(candidato, new PageGetByTextOptions { Exact = true });
        var count = await exacto.CountAsync();

        for (var i = 0; i < count; i++)
        {
            var item = exacto.Nth(i);
            try
            {
                if (!await item.IsVisibleAsync())
                    continue;

                await item.ClickAsync(new LocatorClickOptions { Timeout = 2_000 });
                return true;
            }
            catch
            {
                try
                {
                    var contenedor = item.Locator(
                        "xpath=ancestor::*[@tabindex='0' or @tabindex='-1' or @role='button' or @role='listitem' or @role='row'][1]");

                    if (await contenedor.CountAsync() > 0)
                    {
                        await contenedor.First.ClickAsync(new LocatorClickOptions { Timeout = 2_000 });
                        return true;
                    }
                }
                catch { }
            }
        }
    }

    var titulos = page.Locator("[data-testid='cell-frame-title']");
    var total = await titulos.CountAsync();

    for (var i = 0; i < total; i++)
    {
        var titulo = titulos.Nth(i);
        try
        {
            if (!await titulo.IsVisibleAsync())
                continue;

            var texto = (await titulo.InnerTextAsync()).Trim();
            if (!EsMismoChat(texto, nombreChat))
                continue;

            await titulo.ClickAsync(new LocatorClickOptions { Timeout = 2_000 });
            return true;
        }
        catch { }
    }

    return false;
}

static IEnumerable<string> CandidatosTitulo(string nombreChat)
{
    yield return nombreChat;

    if (nombreChat.Contains("(Tú)", StringComparison.OrdinalIgnoreCase))
        yield return nombreChat.Replace("(Tú)", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();

    if (nombreChat.Contains("(Tu)", StringComparison.OrdinalIgnoreCase))
        yield return nombreChat.Replace("(Tu)", string.Empty, StringComparison.OrdinalIgnoreCase).Trim();
}

static async Task<ILocator?> ObtenerInputBusqueda(IPage page)
{
    var searchContainer = page.Locator("[data-testid='chat-list-search-container']");
    if (await searchContainer.CountAsync() == 0)
        return null;

    var input = searchContainer.Locator("[contenteditable='true']").First;
    if (await input.CountAsync() > 0)
        return input;

    input = searchContainer.Locator("[role='textbox']").First;
    return await input.CountAsync() > 0 ? input : null;
}

static async Task LimpiarBusqueda(IPage page)
{
    try
    {
        var input = await ObtenerInputBusqueda(page);
        if (input is not null && await input.IsVisibleAsync())
            await input.FillAsync(string.Empty);

        await page.Keyboard.PressAsync("Escape");
        await Task.Delay(250);
    }
    catch { }
}

static bool EsMismoChat(string tituloActual, string esperado)
{
    static string N(string value) => value
        .Replace("(Tú)", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Replace("(Tu)", string.Empty, StringComparison.OrdinalIgnoreCase)
        .Trim();

    var actual = N(tituloActual);
    var objetivo = N(esperado);

    if (string.Equals(actual, objetivo, StringComparison.OrdinalIgnoreCase))
        return true;

    return actual.StartsWith(objetivo, StringComparison.OrdinalIgnoreCase);
}

static async Task<bool> EsperarChatAbierto(IPage page, string chat)
{
    var title = page.Locator("[data-testid='conversation-info-header-chat-title']");

    try
    {
        await title.WaitForAsync(new LocatorWaitForOptions { Timeout = 6_000 });
    }
    catch
    {
        return false;
    }

    for (var intento = 0; intento < 30; intento++)
    {
        var actual = (await title.InnerTextAsync()).Trim();
        if (EsMismoChat(actual, chat))
            return true;

        await Task.Delay(150);
    }

    return false;
}

static async Task EstabilizarMensajesChat(IPage page, HashSet<string> ids)
{
    var sinCambios = 0;
    var anterior = -1;

    for (var intento = 0; intento < 6 && sinCambios < 2; intento++)
    {
        await AbsorberMensajesActuales(page, ids);

        if (ids.Count == anterior)
            sinCambios++;
        else
            sinCambios = 0;

        anterior = ids.Count;
        await Task.Delay(400);
    }
}

static async Task AbsorberMensajesActuales(IPage page, HashSet<string> knownIds)
{
    var messages = page.Locator("[data-testid^='conv-msg-'][data-id]");
    var count = await messages.CountAsync();

    for (var i = 0; i < count; i++)
    {
        var id = await messages.Nth(i).GetAttributeAsync("data-id");
        if (!string.IsNullOrWhiteSpace(id))
            knownIds.Add(id);
    }
}

static async Task<(int Revisados, List<SolicitudInmobiliaria> Solicitudes, HashSet<string> DemandasInterpretadas)> ProcesarMensajesNuevos(
    IPage page,
    string chat,
    HashSet<string> knownIds,
    IRadarInterpreter interpreter,
    RadarFingerprintStore huellas)
{
    var messages = page.Locator("[data-testid^='conv-msg-'][data-id]");
    var count = await messages.CountAsync();
    var revisados = 0;
    var solicitudes = new List<SolicitudInmobiliaria>();
    var demandasInterpretadas = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
    var capturasNoConfirmadas = 0;

    for (var i = 0; i < count; i++)
    {
        var message = messages.Nth(i);
        var idCandidato = await message.GetAttributeAsync("data-id");

        if (string.IsNullOrWhiteSpace(idCandidato) || knownIds.Contains(idCandidato))
            continue;

        RadarWhatsAppMessageCapture capture =
            await RadarWhatsAppMessageCaptureReader.ReadAsync(message, chat);

        if (!capture.Confirmado)
        {
            capturasNoConfirmadas++;
            Console.WriteLine(
                $"  [CAPTURE PENDING] {idCandidato}: {capture.MotivoNoConfirmado ?? "UNKNOWN"}; retry enabled.");
            continue;
        }

        string id = capture.MessageId!;
        if (knownIds.Contains(id))
            continue;

        RadarWhatsAppCaptureDecision decision =
            RadarWhatsAppCaptureFlowDecision.Evaluar(capture);

        if (decision.Disposicion == RadarWhatsAppCaptureDisposition.Retry)
            continue;

        if (decision.DebeMarcarComoConocido)
        {
            knownIds.Add(id);
            revisados++;
            if (decision.Clasificacion.HasValue)
            {
                Console.WriteLine(
                    $"  ↳ Nuevo mensaje ignorado ({decision.Clasificacion.Value}) en {chat}.");
            }
            continue;
        }

        string text = capture.TextoPropio;
        var (autor, telefono) = await ExtraerRemitente(message, text);

        // Dedup Fase B: mismo contenido + mismo autor en otro grupo
        // es el mismo cross-post, aunque tenga otro MessageId.
        // Fail-open: si la huella falla, la demanda sigue normal.
        try
        {
            string? huella = RadarMessageFingerprint.Calcular(text, telefono);
            if (huella is not null &&
                huellas.TryReclamar(huella, chat, id, DateTime.UtcNow, out string? primerChat))
            {
                RadarHealthFile.RegistrarDuplicado();
                knownIds.Add(id);
                revisados++;
                Console.WriteLine(
                    $"  ↳ Duplicado cross-post omitido (primer chat: {primerChat}) en {chat}.");
                continue;
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"  ⚠ Dedup no disponible, la demanda sigue normal: {ex.Message}");
        }

        var radarMessage = new RadarMessage
        {
            MessageId = id,
            ChatOrigen = chat,
            Autor = autor,
            Telefono = telefono,
            TextoOriginal = text,
            DetectadoEn = DateTime.Now
        };

        // Demand messages are only acknowledged after all terminal downstream work finishes.
        var interpretacion = await interpreter.InterpretarAsync(radarMessage);

        demandasInterpretadas.Add(id);
        revisados++;
        RadarHealthFile.RegistrarMensaje();
        Console.WriteLine(
            $"  ↳ Interpretación {interpretacion.Motor}: {interpretacion.Solicitudes.Count} solicitud(es).");

        solicitudes.AddRange(interpretacion.Solicitudes);
    }

    // Blindaje Fase A: si en un barrido hay muchas capturas no
    // confirmadas, probablemente cambió el DOM de WhatsApp Web.
    // No se marcan como conocidas (ya se hace retry en el siguiente
    // ciclo), solo se registra para salud/watchdog.
    if (capturasNoConfirmadas >= 5)
    {
        RadarHealthFile.RegistrarErrorDom(
            $"{capturasNoConfirmadas} capturas no confirmadas en {chat} en un barrido.");
        Console.WriteLine(
            $"  [SALUD DOM] {capturasNoConfirmadas} capturas no confirmadas en {chat}; " +
            "posible cambio de interfaz de WhatsApp Web.");
    }

    return (revisados, solicitudes, demandasInterpretadas);
}

static string ClaveEntrega(string messageId, int indice, SolicitudInmobiliaria solicitud) =>
    $"{messageId}:{indice}:{solicitud.IdInmuebleCoincidente?.ToString() ?? "-"}";

static string MarcaEntrega(string claveEntrega)
{
    // Mantener una referencia determinÃ­stica dentro del mensaje permite reconciliar
    // un envÃ­o incierto despuÃ©s de una caÃ­da, sin exponer la clave durable completa.
    var hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(claveEntrega));
    var referencia = Convert.ToHexString(hash.AsSpan(0, 8));
    return $"Ref. RADAR: {referencia}";
}

static async Task<(bool Consultada, bool Encontrada)> VerificarEntregaEnDestinoAsync(
    IPage page,
    string claveEntrega)
{
    try
    {
        if (!await AbrirChat(page, AlertSettings.ChatDestino))
            return (false, false);

        await Task.Delay(500);
        string marca = MarcaEntrega(claveEntrega);
        var mensajes = page.Locator("[data-testid^='conv-msg-'][data-id]");
        int total = await mensajes.CountAsync();
        if (total <= 0)
            return (false, false);

        int inicio = Math.Max(0, total - 60);
        for (int i = total - 1; i >= inicio; i--)
        {
            string texto;
            try
            {
                texto = await mensajes.Nth(i).InnerTextAsync();
            }
            catch
            {
                return (false, false);
            }

            if (texto.Contains(marca, StringComparison.Ordinal))
                return (true, true);
        }

        return (true, false);
    }
    catch
    {
        return (false, false);
    }
}

static async Task<(bool Enviada, bool MarcadoNoLeido, string Detalle)> EnviarAlertaPayload(
    IPage page,
    string alerta,
    string chatOrigen)
{
    try
    {
        if (!await AbrirChat(page, AlertSettings.ChatDestino))
            return (false, false, "abrir chat destino");

        var compose = await ObtenerCajaMensaje(page);
        if (compose is null)
            return (false, false, "encontrar caja de mensaje");

        await compose.ClickAsync();

        try
        {
            await compose.FillAsync(alerta);
        }
        catch
        {
            await page.Keyboard.InsertTextAsync(alerta);
        }

        await Task.Delay(AlertSettings.EsperaEnvioMs);
        await page.Keyboard.PressAsync("Enter");
        await Task.Delay(700);

        var regresoOrigen = await AbrirChat(page, chatOrigen);
        if (!regresoOrigen)
            return (true, false, "enviado; no pude regresar al chat origen");

        await Task.Delay(300);
        var marcado = await MarcarChatEnListaComoNoLeido(page, AlertSettings.ChatDestino);

        return (
            true,
            marcado,
            marcado ? "ok" : "enviado; no se pudo marcar no leído desde la lista");
    }
    catch (Exception ex)
    {
        return (false, false, ex.Message);
    }
}
static async Task<ILocator?> ObtenerCajaMensaje(IPage page)
{
    var selectores = new[]
    {
        "footer [contenteditable='true'][role='textbox']",
        "footer div[contenteditable='true']",
        "[data-testid='conversation-compose-box-input'][contenteditable='true']",
        "div[contenteditable='true'][role='textbox'][data-tab]"
    };

    foreach (var selector in selectores)
    {
        var candidatos = page.Locator(selector);
        var total = await candidatos.CountAsync();

        for (var i = total - 1; i >= 0; i--)
        {
            var candidato = candidatos.Nth(i);
            try
            {
                if (await candidato.IsVisibleAsync())
                    return candidato;
            }
            catch { }
        }
    }

    return null;
}

static async Task<bool> MarcarChatEnListaComoNoLeido(IPage page, string nombreChat)
{
    try
    {
        await LimpiarBusqueda(page);

        var titulos = page.Locator("[data-testid='cell-frame-title']");
        ILocator? tituloObjetivo = null;

        async Task<bool> BuscarTituloVisibleAsync()
        {
            for (var i = 0; i < await titulos.CountAsync(); i++)
            {
                var titulo = titulos.Nth(i);
                if (!await titulo.IsVisibleAsync())
                    continue;

                var texto = (await titulo.InnerTextAsync()).Trim();
                if (EsMismoChat(texto, nombreChat))
                {
                    tituloObjetivo = titulo;
                    return true;
                }
            }

            return false;
        }

        if (!await BuscarTituloVisibleAsync())
        {
            var input = await ObtenerInputBusqueda(page);
            if (input is null)
                return false;

            await input.ClickAsync();
            await input.FillAsync(nombreChat);
            await Task.Delay(Math.Max(RadarSettings.EsperaBusquedaMs, 900));

            titulos = page.Locator("[data-testid='cell-frame-title']");
            if (!await BuscarTituloVisibleAsync())
            {
                await LimpiarBusqueda(page);
                return false;
            }
        }

        var fila = tituloObjetivo!.Locator(
            "xpath=ancestor::*[@role='row' or @role='listitem' or @tabindex='-1' or @tabindex='0'][1]");

        if (await fila.CountAsync() == 0)
            fila = tituloObjetivo.Locator("xpath=ancestor::div[6]");

        if (await fila.CountAsync() == 0)
        {
            await LimpiarBusqueda(page);
            return false;
        }

        var filaChat = fila.First;
        var opciones = new[]
        {
            "Marcar como no le\u00EDdo",
            "Marcar como no leido",
            "Mark as unread"
        };

        async Task<bool> ClickOpcionNoLeidoAsync()
        {
            foreach (var texto in opciones)
            {
                var opcion = page.GetByText(texto, new PageGetByTextOptions { Exact = true });
                var total = await opcion.CountAsync();

                for (var i = 0; i < total; i++)
                {
                    var item = opcion.Nth(i);
                    if (!await item.IsVisibleAsync())
                        continue;

                    await item.ClickAsync(new LocatorClickOptions { Timeout = 2_000 });
                    await Task.Delay(350);
                    await LimpiarBusqueda(page);
                    return true;
                }
            }

            return false;
        }

        // Current WhatsApp Web versions reliably expose the chat actions with a
        // context click even when the hover-only dropdown icon changes its DOM.
        try
        {
            await filaChat.ClickAsync(new LocatorClickOptions
            {
                Button = MouseButton.Right,
                Timeout = 2_000
            });
            await Task.Delay(300);

            if (await ClickOpcionNoLeidoAsync())
            {
                Console.WriteLine($"  [UNREAD] {nombreChat}: marcado como no le\u00EDdo mediante men\u00FA contextual.");
                return true;
            }

            await page.Keyboard.PressAsync("Escape");
        }
        catch
        {
            try { await page.Keyboard.PressAsync("Escape"); } catch { }
        }

        // Fallback for older WhatsApp DOMs that still expose a hover dropdown.
        await filaChat.HoverAsync();
        await Task.Delay(250);

        ILocator? botonMenu = null;
        var selectoresMenu = new[]
        {
            "span[data-icon='down-context']",
            "[data-testid='down']",
            "button[aria-label*='men\u00FA' i]",
            "button[aria-label*='menu' i]"
        };

        foreach (var selector in selectoresMenu)
        {
            var candidatos = filaChat.Locator(selector);
            var total = await candidatos.CountAsync();

            for (var i = 0; i < total; i++)
            {
                var candidato = candidatos.Nth(i);
                if (!await candidato.IsVisibleAsync())
                    continue;

                if (selector.StartsWith("span", StringComparison.OrdinalIgnoreCase))
                {
                    var ancestro = candidato.Locator(
                        "xpath=ancestor::*[@role='button' or self::button or @tabindex='0'][1]");
                    botonMenu = await ancestro.CountAsync() > 0 ? ancestro.First : candidato;
                }
                else
                {
                    botonMenu = candidato;
                }
                break;
            }

            if (botonMenu is not null)
                break;
        }

        if (botonMenu is not null)
        {
            await botonMenu.ClickAsync(new LocatorClickOptions { Timeout = 2_000 });
            await Task.Delay(250);

            if (await ClickOpcionNoLeidoAsync())
            {
                Console.WriteLine($"  [UNREAD] {nombreChat}: marcado como no le\u00EDdo mediante men\u00FA desplegable.");
                return true;
            }
        }

        await page.Keyboard.PressAsync("Escape");
        await LimpiarBusqueda(page);
        return false;
    }
    catch
    {
        try { await page.Keyboard.PressAsync("Escape"); } catch { }
        await LimpiarBusqueda(page);
        return false;
    }
}

static string ConstruirAlerta(SolicitudInmobiliaria s)
{
    var sb = new StringBuilder();

    sb.AppendLine(
        RadarAlertPresentation.ConstruirEncabezado(s));

    sb.AppendLine();
    if (!string.IsNullOrWhiteSpace(s.MatchingResumen))
    {
        sb.AppendLine(RadarAlertPresentation.ConstruirTituloResultados(s));

        var lineasMatching = s.MatchingResumen
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(x => !string.Equals(x, "COINCIDENCIAS RSMAPS", StringComparison.OrdinalIgnoreCase))
            .Where(x => !x.StartsWith("Candidatos:", StringComparison.OrdinalIgnoreCase));

        foreach (var linea in lineasMatching)
            sb.AppendLine(linea);

        sb.AppendLine();
    }

    sb.AppendLine("\U0001F50E SOLICITUD DETECTADA");

    if (!string.IsNullOrWhiteSpace(s.Operacion))
        sb.AppendLine($"Operaci\u00F3n: {s.Operacion}");

    if (s.TiposPropiedad.Count > 0)
        sb.AppendLine($"Tipo: {MostrarLista(s.TiposPropiedad)}");

    if (s.SubtiposPropiedad.Count > 0)
        sb.AppendLine($"Subtipo: {MostrarLista(s.SubtiposPropiedad)}");

    if (s.Zonas.Count > 0)
        sb.AppendLine($"Zona: {MostrarLista(s.Zonas)}");

    if (s.PrecioMinimo.HasValue)
        sb.AppendLine($"Precio m\u00EDnimo: {MostrarDinero(s.PrecioMinimo)}");

    if (s.PrecioMaximo.HasValue)
        sb.AppendLine($"Precio m\u00E1ximo: {MostrarDinero(s.PrecioMaximo)}");

    if (s.RecamarasMin.HasValue || s.RecamarasMax.HasValue)
        sb.AppendLine($"Rec\u00E1maras: {MostrarRango(s.RecamarasMin, s.RecamarasMax)}");

    if (s.BanosMin.HasValue || s.BanosMax.HasValue)
        sb.AppendLine($"Ba\u00F1os: {MostrarRango(s.BanosMin, s.BanosMax)}");

    if (s.CocheraMinAutos.HasValue)
        sb.AppendLine($"Cochera m\u00EDnima: {s.CocheraMinAutos}");

    if (s.AceptaMascotas.HasValue)
        sb.AppendLine($"Mascotas: {MostrarBooleano(s.AceptaMascotas)}");

    if (s.ModalidadesPago.Count > 0)
        sb.AppendLine($"Pago/cr\u00E9dito: {MostrarLista(s.ModalidadesPago)}");

    sb.AppendLine();
    sb.AppendLine($"\U0001F4CD Origen: {s.ChatOrigen}");

    if (!string.IsNullOrWhiteSpace(s.Autor))
        sb.AppendLine($"Autor: {s.Autor}");

    if (!string.IsNullOrWhiteSpace(s.Telefono))
        sb.AppendLine($"Tel\u00E9fono: {s.Telefono}");

    sb.AppendLine();
    sb.AppendLine("\U0001F4AC MENSAJE ORIGINAL");
    sb.AppendLine(s.MensajeOriginal.Trim());

    return sb.ToString().Trim();
}

static async Task<(string? Autor, string? Telefono)> ExtraerRemitente(
    ILocator message,
    string textoCompleto)
{
    string? autor = null;
    string? telefono = null;

    try
    {
        var fila = message.Locator("xpath=ancestor::*[@role='row'][1]");

        if (await fila.CountAsync() > 0)
        {
            var perfil = fila.Locator("[data-testid='group-chat-profile-picture']");

            if (await perfil.CountAsync() > 0)
            {
                var aria = await perfil.First.GetAttributeAsync("aria-label") ?? string.Empty;
                var limpio = Regex.Replace(
                    aria,
                    @"^Abrir los detalles del chat para\s+(?:Quizá\s+)?",
                    string.Empty,
                    RegexOptions.IgnoreCase).Trim();

                telefono = ExtraerTelefono(limpio);
                autor = limpio;

                if (!string.IsNullOrWhiteSpace(telefono))
                {
                    autor = autor.Replace(
                        telefono,
                        string.Empty,
                        StringComparison.OrdinalIgnoreCase).Trim();
                }

                autor = Regex.Replace(autor, @"\s+", " ").Trim();
            }
        }
    }
    catch { }

    var lineas = textoCompleto
        .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Where(x => !string.IsNullOrWhiteSpace(x))
        .Take(4)
        .ToList();

    telefono ??= lineas
        .Select(ExtraerTelefono)
        .FirstOrDefault(x => !string.IsNullOrWhiteSpace(x));

    if (string.IsNullOrWhiteSpace(autor) && lineas.Count > 0)
    {
        var primera = lineas[0];

        if (ExtraerTelefono(primera) is null &&
            !PareceContenidoInmobiliario(primera) &&
            !Regex.IsMatch(primera, @"^reenviado$", RegexOptions.IgnoreCase))
        {
            autor = primera.Trim();
        }
    }

    return (
        string.IsNullOrWhiteSpace(autor) ? null : autor,
        telefono);
}

static bool PareceContenidoInmobiliario(string texto)
{
    var t = RadarMessageClassifier.Normalizar(texto);

    return new[]
    {
        "busco", "buscamos", "solicito", "renta", "venta", "casa",
        "departamento", "terreno", "bodega", "local", "presupuesto"
    }.Any(t.Contains);
}

static string? ExtraerTelefono(string texto)
{
    var mexico = Regex.Match(
        texto,
        @"\+52\s*(?:1\s*)?\d{3}\s*\d{3}\s*\d{4}");

    if (mexico.Success)
        return Regex.Replace(mexico.Value, @"\s+", " ").Trim();

    var general = Regex.Match(
        texto,
        @"\+?\d(?:[\s-]*\d){9,14}");

    return general.Success
        ? Regex.Replace(general.Value, @"\s+", " ").Trim()
        : null;
}

static void MostrarSolicitud(SolicitudInmobiliaria s)
{
    Console.WriteLine();
    Console.WriteLine("==============================================");
    Console.WriteLine("🔥 SOLICITUD INMOBILIARIA");
    Console.WriteLine("==============================================");
    Console.WriteLine($"Chat:          {s.ChatOrigen}");
    Console.WriteLine($"Autor:         {s.Autor ?? "-"}");
    Console.WriteLine($"Teléfono:      {s.Telefono ?? "-"}");
    Console.WriteLine($"Operación:     {s.Operacion ?? "No determinada"}");
    Console.WriteLine($"Tipos:         {MostrarLista(s.TiposPropiedad)}");
    Console.WriteLine($"Subtipos:      {MostrarLista(s.SubtiposPropiedad)}");
    Console.WriteLine($"Zonas:         {MostrarLista(s.Zonas)}");
    Console.WriteLine($"Precio mín.:   {MostrarDinero(s.PrecioMinimo)}");
    Console.WriteLine($"Precio máx.:   {MostrarDinero(s.PrecioMaximo)}");
    Console.WriteLine($"Recámaras:     {MostrarRango(s.RecamarasMin, s.RecamarasMax)}");
    Console.WriteLine($"Baños:         {MostrarRango(s.BanosMin, s.BanosMax)}");
    Console.WriteLine($"Terreno mín.:  {MostrarMetros(s.TerrenoMinM2)}");
    Console.WriteLine($"Construcc. mín:{MostrarMetros(s.ConstruccionMinM2, true)}");
    Console.WriteLine($"Mascotas:      {MostrarBooleano(s.AceptaMascotas)}");
    Console.WriteLine($"Amueblado:     {MostrarBooleano(s.Amueblado)}");
    Console.WriteLine($"Una planta:    {MostrarBooleano(s.UnaPlanta)}");
    Console.WriteLine($"Vigilancia:    {MostrarBooleano(s.CasetaVigilancia)}");
    Console.WriteLine($"Cochera mín.:  {s.CocheraMinAutos?.ToString() ?? "-"}");
    Console.WriteLine($"Pago/crédito:  {MostrarLista(s.ModalidadesPago)}");
    Console.WriteLine();
    Console.WriteLine("MENSAJE ORIGINAL:");
    Console.WriteLine(s.MensajeOriginal);
    Console.WriteLine();
    Console.WriteLine($"ID: {s.MessageId}");
    Console.WriteLine("==============================================");
    Console.WriteLine();
}

static string MostrarLista(IEnumerable<string> valores)
{
    var lista = valores.ToList();
    return lista.Count == 0 ? "-" : string.Join(" | ", lista);
}

static string MostrarDinero(decimal? valor) =>
    valor.HasValue ? valor.Value.ToString("C0") : "-";

static string MostrarRango(int? min, int? max)
{
    if (!min.HasValue && !max.HasValue)
        return "-";

    if (min.HasValue && max.HasValue)
    {
        if (min.Value == max.Value)
            return min.Value.ToString();

        return $"{min.Value} a {max.Value}";
    }

    if (min.HasValue)
        return $"m\u00EDnimo {min.Value}";

    return $"m\u00E1ximo {max!.Value}";
}

static string MostrarMetros(decimal? valor, bool espacioInicial = false)
{
    var resultado = valor.HasValue ? $"{valor:0.##} m²" : "-";
    return espacioInicial ? $" {resultado}" : resultado;
}

static string MostrarBooleano(bool? valor) => valor switch
{
    true => "Sí",
    false => "No",
    null => "-"
};
