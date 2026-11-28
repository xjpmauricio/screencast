using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;

namespace ScreenCast;

public sealed record CaptureSettings(Rectangle Bounds, int MaxHeight, int Fps, int Quality, bool ShowCursor);

/// <summary>Captura o ecrã numa thread dedicada, codifica em JPEG e publica no FrameHub.</summary>
public sealed class ScreenCapturer
{
    private readonly FrameHub _hub;
    private CancellationTokenSource? _cts;
    private Thread? _thread;
    private volatile CaptureSettings _settings;
    private double _actualFps;
    private long _avgFrameBytes;
    private long _outputSize; // largura << 32 | altura, para ler/escrever de forma atómica

    public ScreenCapturer(FrameHub hub, CaptureSettings initial)
    {
        _hub = hub;
        _settings = initial;
    }

    /// <summary>Pode ser alterado a qualquer momento, a partir de qualquer thread; aplica-se no frame seguinte.</summary>
    public CaptureSettings Settings
    {
        get => _settings;
        set => _settings = value;
    }

    public double ActualFps => Volatile.Read(ref _actualFps);
    public long AvgFrameBytes => Interlocked.Read(ref _avgFrameBytes);
    public Size OutputSize
    {
        get { long v = Interlocked.Read(ref _outputSize); return new Size((int)(v >> 32), (int)(v & 0xFFFFFFFF)); }
    }

    public void Start()
    {
        if (_thread != null) return;
        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _thread = new Thread(() => Run(token)) { IsBackground = true, Name = "ScreenCapture", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
    }

    /// <summary>Bloqueia até a thread terminar (máx. 2 s) — chamar fora da thread da UI.</summary>
    public void Stop()
    {
        var t = _thread;
        if (t == null) return;
        _cts!.Cancel();
        t.Join(2000);
        _thread = null;
        _cts.Dispose();
        _cts = null;
        Volatile.Write(ref _actualFps, 0);
        Interlocked.Exchange(ref _avgFrameBytes, 0);
    }

    private void Run(CancellationToken ct)
    {
        Native.timeBeginPeriod(1);
        Bitmap? full = null, scaled = null;
        Graphics? gFull = null, gScaled = null;
        var codec = ImageCodecInfo.GetImageEncoders().First(c => c.FormatID == ImageFormat.Jpeg.Guid);
        using var encParams = new EncoderParameters(1);
        using var ms = new MemoryStream(1 << 20);
        var clock = Stopwatch.StartNew();
        var statClock = Stopwatch.StartNew();
        int frames = 0;
        long bytes = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var s = _settings;
                var frameStart = clock.Elapsed;
                try
                {
                    var b = s.Bounds;
                    if (full == null || full.Width != b.Width || full.Height != b.Height)
                    {
                        gFull?.Dispose(); full?.Dispose();
                        full = new Bitmap(b.Width, b.Height, PixelFormat.Format24bppRgb);
                        gFull = Graphics.FromImage(full);
                    }

                    gFull!.CopyFromScreen(b.X, b.Y, 0, 0, b.Size, CopyPixelOperation.SourceCopy);
                    if (s.ShowCursor) DrawCursor(gFull, b);

                    Bitmap output = full;
                    if (s.MaxHeight > 0 && b.Height > s.MaxHeight)
                    {
                        int h = s.MaxHeight;
                        int w = (int)Math.Round(b.Width * (double)h / b.Height) & ~1;
                        if (scaled == null || scaled.Width != w || scaled.Height != h)
                        {
                            gScaled?.Dispose(); scaled?.Dispose();
                            scaled = new Bitmap(w, h, PixelFormat.Format24bppRgb);
                            gScaled = Graphics.FromImage(scaled);
                            gScaled.InterpolationMode = InterpolationMode.Bilinear;
                            gScaled.PixelOffsetMode = PixelOffsetMode.HighSpeed;
                            gScaled.CompositingQuality = CompositingQuality.HighSpeed;
                        }
                        gScaled!.DrawImage(full, new Rectangle(0, 0, w, h));
                        output = scaled;
                    }

                    ms.SetLength(0);
                    encParams.Param[0] = new EncoderParameter(Encoder.Quality, (long)s.Quality);
                    output.Save(ms, codec, encParams);
                    var frame = ms.ToArray();
                    _hub.Publish(frame);
                    Interlocked.Exchange(ref _outputSize, ((long)output.Width << 32) | (uint)output.Height);
                    frames++;
                    bytes += frame.Length;
                }
                catch (Exception)
                {
                    // Ex.: ecrã de UAC/bloqueio ativo — tenta de novo daqui a pouco.
                    Thread.Sleep(200);
                }

                if (statClock.ElapsedMilliseconds >= 1000)
                {
                    Volatile.Write(ref _actualFps, frames * 1000.0 / statClock.ElapsedMilliseconds);
                    Interlocked.Exchange(ref _avgFrameBytes, frames > 0 ? bytes / frames : 0);
                    frames = 0; bytes = 0;
                    statClock.Restart();
                }

                var remaining = TimeSpan.FromSeconds(1.0 / Math.Max(1, s.Fps)) - (clock.Elapsed - frameStart);
                if (remaining > TimeSpan.Zero) ct.WaitHandle.WaitOne(remaining);
            }
        }
        finally
        {
            gFull?.Dispose(); full?.Dispose();
            gScaled?.Dispose(); scaled?.Dispose();
            Native.timeEndPeriod(1);
        }
    }

    private static void DrawCursor(Graphics g, Rectangle bounds)
    {
        var ci = new Native.CURSORINFO { cbSize = Marshal.SizeOf<Native.CURSORINFO>() };
        if (!Native.GetCursorInfo(ref ci) || ci.flags != Native.CURSOR_SHOWING) return;
        if (!bounds.Contains(ci.ptScreenPos.X, ci.ptScreenPos.Y)) return;

        int hx = 0, hy = 0;
        if (Native.GetIconInfo(ci.hCursor, out var ii))
        {
            hx = ii.xHotspot; hy = ii.yHotspot;
            if (ii.hbmMask != IntPtr.Zero) Native.DeleteObject(ii.hbmMask);
            if (ii.hbmColor != IntPtr.Zero) Native.DeleteObject(ii.hbmColor);
        }

        var hdc = g.GetHdc();
        try
        {
            Native.DrawIconEx(hdc, ci.ptScreenPos.X - bounds.X - hx, ci.ptScreenPos.Y - bounds.Y - hy,
                ci.hCursor, 0, 0, 0, IntPtr.Zero, Native.DI_NORMAL);
        }
        finally { g.ReleaseHdc(hdc); }
    }
}
