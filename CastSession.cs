using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace ScreenCast;

/// <param name="GopSeconds">Intervalo entre keyframes. 0,5 s mediu-se como o melhor na Samsung (arranque mais rápido).</param>
public sealed record CastOptions(Rectangle Screen, int Height, int Fps, int BitrateMbps, bool Audio, bool Cursor,
    double GopSeconds = 0.5);

/// <summary>
/// Uma transmissão ativa: ffmpeg captura o ecrã (+ som) → H.264/AAC em MPEG-TS →
/// servidor HTTP local → a TV vai buscar o stream depois de receber o comando DLNA.
/// </summary>
public sealed class CastSession : IAsyncDisposable
{
    public const string Mime = "video/mp2t";

    // Deteção do encoder feita uma única vez, mesmo com várias sessões em paralelo.
    private static readonly Lazy<Task<string>> EncoderProbe = new(PickEncoderAsync, LazyThreadSafetyMode.ExecutionAndPublication);
    private string? _encoder;
    private volatile bool _disposed;
    private long _lastClientSeenTicks = DateTime.UtcNow.Ticks;
    private long _bytesProduced;

    private readonly CastOptions _opt;
    private readonly DlnaDevice _device;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Channel<byte[]>> _clients = [];
    private readonly Queue<string> _log = new();
    private Process? _ffmpeg;
    private AudioLoopback? _audio;
    private NamedPipeServerStream? _audioPipe;
    private TcpListener? _listener;
    private long _bytesSent;

    public CastSession(DlnaDevice device, CastOptions options)
    {
        _device = device;
        _opt = options;
    }

    public DlnaDevice Device => _device;
    public DateTime StartedAt { get; } = DateTime.Now;
    public int ClientCount { get { lock (_clients) return _clients.Count; } }
    public long BytesSent => Interlocked.Read(ref _bytesSent);
    public DateTime LastClientSeenUtc => new(Interlocked.Read(ref _lastClientSeenTicks), DateTimeKind.Utc);
    private void TouchClient() => Interlocked.Exchange(ref _lastClientSeenTicks, DateTime.UtcNow.Ticks);
    public string EncoderName => _encoder ?? "?";

    private long _firstByteTicks;
    /// <summary>Quando a TV recebeu o primeiro byte do stream (para medir o atraso). MinValue se ainda não.</summary>
    public DateTime FirstByteSentUtc => Interlocked.Read(ref _firstByteTicks) is var t && t > 0 ? new DateTime(t, DateTimeKind.Utc) : DateTime.MinValue;

    /// <summary>Disparado numa thread de fundo — quem subscreve tem de passar para a thread da UI.</summary>
    public event Action<string>? Failed;

    public static string FfmpegPath => Path.Combine(AppContext.BaseDirectory, "tools", "ffmpeg.exe");

    // ---------------- arranque ----------------

    public async Task StartAsync(CancellationToken ct)
    {
        if (!File.Exists(FfmpegPath))
            throw new FileNotFoundException("Falta o ffmpeg.exe na pasta 'tools' da aplicação.");

        _encoder = await EncoderProbe.Value.WaitAsync(ct);

        // 1) servidor HTTP numa porta livre
        _listener = new TcpListener(IPAddress.Any, 0);
        _listener.Start();
        int port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        _ = AcceptLoopAsync(_listener, _cts.Token);

        // 2) ffmpeg
        StartEncoder();

        // 3) espera pelos primeiros bytes do encoder antes de chamar a TV
        var sw = Stopwatch.StartNew();
        while (Interlocked.Read(ref _bytesProduced) == 0)
        {
            if (_ffmpeg!.HasExited) throw new InvalidOperationException("O codificador falhou: " + LastLog());
            if (sw.Elapsed > TimeSpan.FromSeconds(10)) throw new TimeoutException("O codificador não arrancou.");
            await Task.Delay(50, ct);
        }

        // 4) manda a TV reproduzir
        var local = NetUtil.LocalAddressFor(_device.Address);
        var url = $"http://{local}:{port}/screen.ts";
        Log.Write($"Cast → {_device.Name} ({_device.Address}) url={url} encoder={_encoder}");
        await DlnaController.PlayAsync(_device, url, Mime, ct);
        Log.Write("TV aceitou SetAVTransportURI + Play");
        TouchClient();
    }

    private void StartEncoder()
    {
        var o = _opt;
        var inv = CultureInfo.InvariantCulture;
        var args = new StringBuilder("-hide_banner -loglevel warning -nostats ");

        args.Append(inv, $"-thread_queue_size 512 -f gdigrab -framerate {o.Fps} -draw_mouse {(o.Cursor ? 1 : 0)} ");
        args.Append(inv, $"-offset_x {o.Screen.X} -offset_y {o.Screen.Y} -video_size {o.Screen.Width}x{o.Screen.Height} -i desktop ");

        var pipeName = $"screencast_audio_{Environment.ProcessId}_{Environment.TickCount64}";
        if (o.Audio)
        {
            try
            {
                _audio = new AudioLoopback();
                _audioPipe = new NamedPipeServerStream(pipeName, PipeDirection.Out, 1, PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous, 0, 1 << 16);
                var f = _audio.Format;
                args.Append(inv, $"-thread_queue_size 1024 -f {_audio.FfmpegSampleFormat} -ar {f.SampleRate} -ac {f.Channels} -i \\\\.\\pipe\\{pipeName} ");
            }
            catch
            {
                _audio?.Dispose(); _audio = null;
                _audioPipe?.Dispose(); _audioPipe = null;
            }
        }
        if (_audio == null)
            args.Append("-f lavfi -i anullsrc=r=48000:cl=stereo "); // TVs Samsung preferem ter uma faixa de áudio

        args.Append("-map 0:v -map 1:a ");

        int h = Math.Min(o.Height, o.Screen.Height);
        args.Append(inv, $"-vf scale=-2:{h}:flags=bicubic,format=yuv420p ");

        int kbps = o.BitrateMbps * 1000;
        string rate = $"-b:v {kbps}k -maxrate {kbps}k -bufsize {kbps}k ";
        args.Append(_encoder switch
        {
            "h264_nvenc" => "-c:v h264_nvenc -preset p2 -tune ll -rc cbr " + rate,
            "h264_qsv" => "-c:v h264_qsv -preset veryfast " + rate,
            "h264_amf" => "-c:v h264_amf -usage lowlatency -rc cbr " + rate,
            _ => "-c:v libx264 -preset veryfast -tune zerolatency " + rate,
        });
        int gop = Math.Max(1, (int)Math.Round(o.Fps * o.GopSeconds));
        args.Append(inv, $"-g {gop} -bf 0 -profile:v high ");
        args.Append("-c:a aac -b:a 160k -ar 48000 -ac 2 ");
        args.Append("-f mpegts -mpegts_flags resend_headers -muxdelay 0 -muxpreload 0 -flush_packets 1 ");
        args.Append("pipe:1");

        var psi = new ProcessStartInfo(FfmpegPath, args.ToString())
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        Log.Write("ffmpeg " + psi.Arguments);
        _ffmpeg = Process.Start(psi)!;
        ChildProcessKiller.Track(_ffmpeg);

        _ = Task.Run(ReadOutputAsync);
        _ = Task.Run(async () =>
        {
            string? line;
            while ((line = await _ffmpeg.StandardError.ReadLineAsync()) != null)
            {
                Log.Write("ffmpeg: " + line);
                lock (_log) { _log.Enqueue(line); while (_log.Count > 20) _log.Dequeue(); }
            }
        });

        if (_audio != null && _audioPipe != null)
        {
            var audio = _audio;
            var pipe = _audioPipe;
            _ = Task.Run(async () =>
            {
                try
                {
                    await pipe.WaitForConnectionAsync(_cts.Token);
                    audio.Start(pipe);
                }
                catch { }
            });
        }
    }

    private string LastLog() { lock (_log) return string.Join(" | ", _log.TakeLast(3)); }

    private static async Task<string> PickEncoderAsync()
    {
        foreach (var enc in new[] { "h264_nvenc", "h264_qsv", "h264_amf" })
        {
            try
            {
                var p = Process.Start(new ProcessStartInfo(FfmpegPath,
                    $"-hide_banner -loglevel error -f lavfi -i color=c=black:s=1280x720:d=0.2 -c:v {enc} -f null -")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true,
                })!;
                _ = p.StandardError.ReadToEndAsync();
                using var t = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                await p.WaitForExitAsync(t.Token);
                if (p.ExitCode == 0) return enc;
            }
            catch { }
        }
        return "libx264";
    }

    // ---------------- distribuição do stream ----------------

    private async Task ReadOutputAsync()
    {
        var stdout = _ffmpeg!.StandardOutput.BaseStream;
        var buf = new byte[188 * 350]; // múltiplo de pacotes TS
        try
        {
            while (true)
            {
                int n = await stdout.ReadAsync(buf, _cts.Token);
                if (n <= 0) break;
                Interlocked.Add(ref _bytesProduced, n);
                var chunk = buf.AsSpan(0, n).ToArray();
                lock (_clients)
                {
                    for (int i = _clients.Count - 1; i >= 0; i--)
                        if (!_clients[i].Writer.TryWrite(chunk))
                        {
                            _clients[i].Writer.TryComplete(); // cliente demasiado lento
                            _clients.RemoveAt(i);
                        }
                }
            }
        }
        catch { }

        if (!_disposed)
            Failed?.Invoke("O codificador parou. " + LastLog());
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            TcpClient c;
            try { c = await listener.AcceptTcpClientAsync(ct); }
            catch { break; }
            _ = Task.Run(() => HandleClientAsync(c, ct), ct);
        }
    }

    private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
    {
        using (client)
        {
            Channel<byte[]>? ch = null;
            try
            {
                client.NoDelay = true;
                var s = client.GetStream();
                var (method, path) = await ReadRequestAsync(s, ct);
                if (method == null) return;

                if (!path!.StartsWith("/screen.ts"))
                {
                    await s.WriteAsync("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"u8.ToArray(), ct);
                    return;
                }

                TouchClient();
                var header =
                    "HTTP/1.1 200 OK\r\n" +
                    $"Content-Type: {Mime}\r\n" +
                    "transferMode.dlna.org: Streaming\r\n" +
                    $"contentFeatures.dlna.org: DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS={DlnaController.Flags}000000000000000000000000\r\n" +
                    "Cache-Control: no-cache\r\nAccept-Ranges: none\r\nConnection: close\r\n" +
                    $"Date: {DateTime.UtcNow:R}\r\nServer: Windows UPnP/1.0 DLNADOC/1.50 ScreenCast/1.0\r\n\r\n";
                await s.WriteAsync(Encoding.ASCII.GetBytes(header), ct);
                if (method == "HEAD") return;

                ch = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(600) { SingleReader = true });
                lock (_clients) _clients.Add(ch);

                await foreach (var chunk in ch.Reader.ReadAllAsync(ct))
                {
                    using var w = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    w.CancelAfter(TimeSpan.FromSeconds(15));
                    await s.WriteAsync(chunk, w.Token);
                    Interlocked.CompareExchange(ref _firstByteTicks, DateTime.UtcNow.Ticks, 0);
                    Interlocked.Add(ref _bytesSent, chunk.Length);
                    TouchClient();
                }
            }
            catch (Exception ex) { Log.Write("cliente HTTP terminou: " + ex.GetType().Name + " " + ex.Message); }
            finally
            {
                if (ch != null) lock (_clients) _clients.Remove(ch);
            }
        }
    }

    private static async Task<(string? Method, string? Path)> ReadRequestAsync(NetworkStream s, CancellationToken ct)
    {
        using var t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(10));
        var buf = new byte[8192];
        int total = 0;
        while (total < buf.Length)
        {
            int n = await s.ReadAsync(buf.AsMemory(total), t.Token);
            if (n == 0) return (null, null);
            total += n;
            var text = Encoding.ASCII.GetString(buf, 0, total);
            if (text.Contains("\r\n\r\n"))
            {
                Log.Write($"HTTP de {(s.Socket.RemoteEndPoint)}:\n{text.TrimEnd()}");
                var p = text[..text.IndexOf("\r\n", StringComparison.Ordinal)].Split(' ');
                return p.Length >= 2 && (p[0] == "GET" || p[0] == "HEAD") ? (p[0], p[1]) : (null, null);
            }
        }
        return (null, null);
    }

    // ---------------- paragem ----------------

    /// <param name="stopTv">false quando vamos logo reiniciar (evita a TV saltar para o menu).</param>
    public async ValueTask StopAsync(bool stopTv)
    {
        if (_disposed) return;
        _disposed = true;
        Failed = null;
        _cts.Cancel(); // o token continua válido: não fazemos Dispose ao CTS por haver tarefas que o usam

        // Ordem: primeiro corta o encoder (as tarefas de leitura terminam), depois o resto.
        try { if (_ffmpeg is { HasExited: false }) _ffmpeg.Kill(true); } catch { }
        _audio?.Dispose();
        try { _audioPipe?.Dispose(); } catch { }
        try { _listener?.Stop(); } catch { }
        lock (_clients) { foreach (var c in _clients) c.Writer.TryComplete(); _clients.Clear(); }

        if (stopTv)
            try { await DlnaController.StopAsync(_device, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(3)); } catch { }

        _ffmpeg?.Dispose();
    }

    public ValueTask DisposeAsync() => StopAsync(stopTv: true);
}
