using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace ScreenCast;

/// <summary>
/// Servidor HTTP mínimo para o modo "browser da TV" (não precisa de administrador):
///   /           → página de visualização
///   /stream     → MJPEG (multipart/x-mixed-replace)
///   /frame.jpg  → frame único (modo de compatibilidade para TVs antigas)
/// </summary>
public sealed class BrowserServer
{
    private readonly FrameHub _hub;
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private readonly ConcurrentDictionary<string, DateTime> _viewers = new();

    public BrowserServer(FrameHub hub) => _hub = hub;

    public int Port { get; private set; }
    public bool IsRunning => Volatile.Read(ref _listener) != null;

    /// <summary>Espetadores vistos nos últimos 3 s (por IP).</summary>
    public int ViewerCount
    {
        get
        {
            var cutoff = DateTime.UtcNow.AddSeconds(-3);
            foreach (var kv in _viewers)
                if (kv.Value < cutoff) _viewers.TryRemove(kv.Key, out _);
            return _viewers.Count;
        }
    }

    /// <summary>Tenta a porta pedida e as 20 seguintes. Devolve a porta usada.</summary>
    public int Start(int preferredPort)
    {
        if (_listener != null) return Port;
        for (int port = preferredPort; port < preferredPort + 20 && port <= 65535; port++)
        {
            try
            {
                var listener = new TcpListener(IPAddress.Any, port);
                listener.Start();
                Port = port;
                _cts = new CancellationTokenSource();
                Volatile.Write(ref _listener, listener);
                _ = AcceptLoopAsync(listener, _cts.Token);
                return port;
            }
            catch (SocketException) { }
        }
        throw new InvalidOperationException($"Não há nenhuma porta livre entre {preferredPort} e {preferredPort + 19}.");
    }

    public void Stop()
    {
        var l = Interlocked.Exchange(ref _listener, null);
        if (l == null) return;
        _cts!.Cancel(); // não fazemos Dispose: há tarefas de clientes que ainda usam o token
        try { l.Stop(); } catch { }
        _viewers.Clear();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(client, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            try
            {
                client.NoDelay = true;
                client.SendBufferSize = 1 << 20;
                var stream = client.GetStream();
                var path = await ReadRequestPathAsync(stream, ct).ConfigureAwait(false);
                if (path == null) return;
                var ip = (client.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "?";

                switch (path)
                {
                    case "/":
                    case "/index.html":
                        await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", Encoding.UTF8.GetBytes(ViewerPage), ct);
                        break;
                    case "/stream":
                        await StreamMjpegAsync(stream, ip, ct);
                        break;
                    case "/frame.jpg":
                        var frame = _hub.Latest;
                        if (frame == null)
                            await WriteResponseAsync(stream, "503 Service Unavailable", "text/plain", "sem imagem"u8.ToArray(), ct);
                        else
                        {
                            _viewers[ip] = DateTime.UtcNow;
                            await WriteResponseAsync(stream, "200 OK", "image/jpeg", frame, ct);
                        }
                        break;
                    default:
                        await WriteResponseAsync(stream, "404 Not Found", "text/plain", "404"u8.ToArray(), ct);
                        break;
                }
            }
            catch
            {
                // Cliente desligou-se ou servidor parou.
            }
        }
    }

    private static async Task<string?> ReadRequestPathAsync(NetworkStream stream, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var buf = new byte[8192];
        int total = 0;
        while (total < buf.Length)
        {
            int n = await stream.ReadAsync(buf.AsMemory(total), timeout.Token).ConfigureAwait(false);
            if (n == 0) return null;
            total += n;
            var text = Encoding.ASCII.GetString(buf, 0, total);
            if (text.Contains("\r\n\r\n"))
            {
                var parts = text[..text.IndexOf("\r\n", StringComparison.Ordinal)].Split(' ');
                if (parts.Length < 2 || parts[0] != "GET") return null;
                var path = parts[1];
                int q = path.IndexOf('?');
                return q >= 0 ? path[..q] : path;
            }
        }
        return null;
    }

    private static async Task WriteResponseAsync(NetworkStream s, string status, string contentType, byte[] body, CancellationToken ct)
    {
        var header = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\n" +
                     "Cache-Control: no-cache, no-store, must-revalidate\r\nPragma: no-cache\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
        await s.WriteAsync(body, ct).ConfigureAwait(false);
        await s.FlushAsync(ct).ConfigureAwait(false);
    }

    private async Task StreamMjpegAsync(NetworkStream s, string ip, CancellationToken ct)
    {
        const string header = "HTTP/1.1 200 OK\r\nContent-Type: multipart/x-mixed-replace; boundary=frame\r\n" +
                              "Cache-Control: no-cache, no-store, must-revalidate\r\nPragma: no-cache\r\nConnection: close\r\n\r\n";
        await s.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);

        long lastSeq = -1;
        while (!ct.IsCancellationRequested)
        {
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
            wait.CancelAfter(TimeSpan.FromSeconds(15));
            var (frame, seq) = await _hub.WaitNextAsync(lastSeq, wait.Token).ConfigureAwait(false);
            lastSeq = seq;

            var partHeader = Encoding.ASCII.GetBytes($"--frame\r\nContent-Type: image/jpeg\r\nContent-Length: {frame.Length}\r\n\r\n");
            using var write = CancellationTokenSource.CreateLinkedTokenSource(ct);
            write.CancelAfter(TimeSpan.FromSeconds(10)); // cliente "pendurado" → desliga
            await s.WriteAsync(partHeader, write.Token).ConfigureAwait(false);
            await s.WriteAsync(frame, write.Token).ConfigureAwait(false);
            await s.WriteAsync("\r\n"u8.ToArray(), write.Token).ConfigureAwait(false);
            _viewers[ip] = DateTime.UtcNow;
        }
    }

    // ES5 de propósito: os browsers das TVs costumam ser antigos.
    private const string ViewerPage = """
<!DOCTYPE html>
<html lang="pt"><head><meta charset="utf-8">
<meta name="viewport" content="width=device-width,initial-scale=1">
<title>ScreenCast</title>
<style>
html,body{margin:0;height:100%;background:#000;overflow:hidden;cursor:none}
#v{position:absolute;top:0;left:0;width:100%;height:100%;object-fit:contain}
#m{position:absolute;top:50%;left:0;right:0;text-align:center;color:#8a93a6;font:24px sans-serif;margin-top:-14px}
</style></head>
<body><div id="m">A ligar ao PC&hellip;</div><img id="v" alt="">
<script>
var v=document.getElementById('v'),m=document.getElementById('m');
var poll=location.search.indexOf('poll')>=0;
function t(){return new Date().getTime();}
function next(){v.src='/frame.jpg?t='+t();}
function startPoll(){poll=true;v.onload=function(){m.style.display='none';setTimeout(next,10);};
 v.onerror=function(){m.style.display='block';setTimeout(next,1000);};next();}
if(poll){startPoll();}else{
 v.onload=function(){m.style.display='none';};
 v.onerror=function(){startPoll();};
 v.src='/stream?t='+t();
 // Se o MJPEG não arrancar em 5 s, muda para modo compatível
 setTimeout(function(){if(!v.naturalWidth){startPoll();}},5000);
}
function fs(){var e=document.documentElement;
 if(document.fullscreenElement||document.webkitFullscreenElement){return;}
 var f=e.requestFullscreen||e.webkitRequestFullscreen||e.webkitRequestFullScreen||e.mozRequestFullScreen;
 if(f){try{f.call(e);}catch(x){}}}
// Ecrã inteiro precisa de um gesto: clique, ou a tecla OK do comando (a app do PC carrega-a sozinha).
document.body.onclick=fs;
document.onkeydown=function(ev){var k=ev.keyCode||ev.which;if(k===13||k===32){fs();if(ev.preventDefault){ev.preventDefault();}}};
</script></body></html>
""";
}
