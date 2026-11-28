using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;

namespace ScreenCast;

/// <summary>
/// API de controlo remoto das TVs Samsung (Tizen, 2016+): WebSocket seguro na porta 8002.
/// Usada para mandar a TV abrir o browser já no endereço do stream.
/// Na primeira ligação a TV pede autorização ("Permitir"); depois devolve um token que guardamos.
/// </summary>
public static partial class SamsungRemote
{
    public sealed record Result(bool Ok, string? Token, string Message);

    private const string AppName = "ScreenCast";
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };

    /// <summary>true se a TV responde à API remota da Samsung (porta 8001).</summary>
    public static async Task<bool> IsAvailableAsync(IPAddress tv, CancellationToken ct)
    {
        try
        {
            var json = await Http.GetStringAsync($"http://{tv}:8001/api/v2/", ct);
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.TryGetProperty("device", out var d)
                   && (d.TryGetProperty("OS", out var os) && os.GetString() == "Tizen");
        }
        catch { return false; }
    }

    /// <param name="onWaitingForUser">Chamado (thread de fundo) se a TV estiver a pedir autorização.</param>
    public static async Task<Result> OpenBrowserAsync(IPAddress tv, string url, string? token,
        Action? onWaitingForUser, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        // A TV usa um certificado autoassinado: aceitamos só para este endereço.
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        var name = Convert.ToBase64String(Encoding.UTF8.GetBytes(AppName));
        var uri = $"wss://{tv}:8002/api/v2/channels/samsung.remote.control?name={name}"
                  + (string.IsNullOrEmpty(token) ? "" : "&token=" + Uri.EscapeDataString(token));

        try
        {
            using (var c = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                c.CancelAfter(TimeSpan.FromSeconds(5));
                await ws.ConnectAsync(new Uri(uri), c.Token);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return new Result(false, null, "A TV não aceitou a ligação de controlo (está ligada?).");
        }

        // Espera pela autorização. Sem token, a TV mostra o pedido "Permitir" — damos tempo para responder.
        string? newToken = token;
        bool waitingNotified = false;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(string.IsNullOrEmpty(token) ? 40 : 8);
        while (true)
        {
            var left = deadline - DateTime.UtcNow;
            if (left <= TimeSpan.Zero)
                return new Result(false, null, "A TV não respondeu ao pedido de autorização.");
            if (!waitingNotified && string.IsNullOrEmpty(token))
            {
                waitingNotified = true;
                onWaitingForUser?.Invoke();
            }

            string? msg;
            using (var c = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                c.CancelAfter(left);
                try { msg = await ReceiveAsync(ws, c.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { continue; }
            }
            if (msg == null) return new Result(false, null, "A TV fechou a ligação (pedido recusado?).");
            Log.Write("Samsung remote ← " + TokenRx().Replace(msg, "\"token\":\"***\"")); // nunca guardar o token no log

            using var doc = JsonDocument.Parse(msg);
            var ev = doc.RootElement.TryGetProperty("event", out var e) ? e.GetString() : null;
            if (ev == "ms.channel.unauthorized")
                return new Result(false, null, "A TV recusou o pedido. Para voltar a pedir, permite o ScreenCast em Definições → Geral → Gestor de Dispositivos Externos.");
            if (ev == "ms.channel.connect")
            {
                if (doc.RootElement.TryGetProperty("data", out var data) && data.TryGetProperty("token", out var t))
                    newToken = t.GetString() ?? newToken;
                break;
            }
            // outros eventos (ex.: ms.channel.ready) → continua à espera
        }

        // Abre o browser da TV no endereço do stream.
        var launch = JsonSerializer.Serialize(new
        {
            method = "ms.channel.emit",
            @params = new
            {
                @event = "ed.apps.launch",
                to = "host",
                data = new { appId = "org.tizen.browser", action_type = "NATIVE_LAUNCH", metaTag = url },
            },
        });
        await ws.SendAsync(Encoding.UTF8.GetBytes(launch), WebSocketMessageType.Text, true, ct);
        Log.Write("Samsung remote → abrir browser em " + url);

        // A resposta (ed.apps.launch) nem sempre vem; espera um pouco por ela.
        using (var c = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            c.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                while (await ReceiveAsync(ws, c.Token) is string r)
                {
                    Log.Write("Samsung remote ← " + r);
                    if (r.Contains("ed.apps.launch")) break;
                }
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }

        try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
        return new Result(true, newToken, "Browser aberto na TV.");
    }

    /// <summary>
    /// Carrega numa tecla do comando (ex.: KEY_ENTER, KEY_EXIT). Precisa de um token já autorizado
    /// — não mostra o pedido "Permitir" (se não houver autorização, falha em silêncio).
    /// </summary>
    public static async Task<bool> SendKeyAsync(IPAddress tv, string token, string key, CancellationToken ct)
    {
        using var ws = new ClientWebSocket();
        ws.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        var name = Convert.ToBase64String(Encoding.UTF8.GetBytes(AppName));
        var uri = $"wss://{tv}:8002/api/v2/channels/samsung.remote.control?name={name}&token={Uri.EscapeDataString(token)}";
        try
        {
            using var c = CancellationTokenSource.CreateLinkedTokenSource(ct);
            c.CancelAfter(TimeSpan.FromSeconds(6));
            await ws.ConnectAsync(new Uri(uri), c.Token);
            while (await ReceiveAsync(ws, c.Token) is string msg)
            {
                if (msg.Contains("ms.channel.unauthorized")) return false;
                if (msg.Contains("ms.channel.connect")) break;
            }
            var cmd = JsonSerializer.Serialize(new
            {
                method = "ms.remote.control",
                @params = new { Cmd = "Click", DataOfCmd = key, Option = "false", TypeOfRemote = "SendRemoteKey" },
            });
            await ws.SendAsync(Encoding.UTF8.GetBytes(cmd), WebSocketMessageType.Text, true, c.Token);
            Log.Write("Samsung remote → tecla " + key);
            await Task.Delay(300, ct); // dá tempo à TV de processar antes de fechar
            try { await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "", CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)); } catch { }
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            Log.Write($"Samsung remote: tecla {key} falhou: {ex.Message}");
            return false;
        }
    }

    [System.Text.RegularExpressions.GeneratedRegex("\"token\"\\s*:\\s*\"[^\"]*\"")]
    private static partial System.Text.RegularExpressions.Regex TokenRx();

    private static async Task<string?> ReceiveAsync(ClientWebSocket ws, CancellationToken ct)
    {
        var buf = new byte[16 * 1024];
        using var ms = new MemoryStream();
        while (true)
        {
            var r = await ws.ReceiveAsync(buf, ct);
            if (r.MessageType == WebSocketMessageType.Close) return null;
            ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage) return Encoding.UTF8.GetString(ms.ToArray());
        }
    }
}
