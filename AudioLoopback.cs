using System.Diagnostics;
using System.IO;
using NAudio.Wave;

namespace ScreenCast;

/// <summary>
/// Captura o som que está a tocar no PC (WASAPI loopback) e escreve-o a ritmo constante
/// num stream. Quando não há som, escreve silêncio, para o ffmpeg nunca ficar à espera.
/// </summary>
public sealed class AudioLoopback : IDisposable
{
    private readonly WasapiLoopbackCapture _capture;
    private readonly BufferedWaveProvider _buffer;
    private CancellationTokenSource? _cts;
    private Task? _pump;

    public AudioLoopback()
    {
        _capture = new WasapiLoopbackCapture();
        _buffer = new BufferedWaveProvider(_capture.WaveFormat)
        {
            BufferDuration = TimeSpan.FromSeconds(2),
            DiscardOnBufferOverflow = true,
            ReadFully = false,
        };
        _capture.DataAvailable += (_, e) => _buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
    }

    public WaveFormat Format => _capture.WaveFormat;

    private static readonly Guid KsDataFormatIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>Formato raw para o ffmpeg (-f), conforme o formato de mistura do Windows.</summary>
    public string FfmpegSampleFormat => Format.Encoding == WaveFormatEncoding.IeeeFloat ||
                                        (Format is WaveFormatExtensible ext && ext.SubFormat == KsDataFormatIeeeFloat)
        ? "f32le"
        : Format.BitsPerSample switch { 16 => "s16le", 24 => "s24le", _ => "s32le" };

    public void Start(Stream output)
    {
        _capture.StartRecording();
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;
        _pump = Task.Run(() => Pump(output, ct), ct);
    }

    private void Pump(Stream output, CancellationToken ct)
    {
        int blockAlign = Format.BlockAlign;
        double bytesPerSec = Format.AverageBytesPerSecond;
        long maxLatencyBytes = (long)(bytesPerSec * 0.15) / blockAlign * blockAlign;
        var chunk = new byte[(int)(bytesPerSec * 0.05) / blockAlign * blockAlign + blockAlign];
        var clock = Stopwatch.StartNew();
        long written = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                // Evita acumular atraso: se o buffer crescer demasiado, descarta o excesso.
                if (_buffer.BufferedBytes > maxLatencyBytes * 2)
                {
                    var discard = new byte[(_buffer.BufferedBytes - maxLatencyBytes) / blockAlign * blockAlign];
                    _buffer.Read(discard, 0, discard.Length);
                }

                long owed = (long)(clock.Elapsed.TotalSeconds * bytesPerSec) / blockAlign * blockAlign - written;
                while (owed > 0)
                {
                    int want = (int)Math.Min(owed, chunk.Length);
                    int got = _buffer.Read(chunk, 0, want);
                    if (got < want) Array.Clear(chunk, got, want - got); // silêncio
                    output.Write(chunk, 0, want);
                    written += want;
                    owed -= want;
                }
                Thread.Sleep(10);
            }
        }
        catch
        {
            // pipe fechado (ffmpeg terminou) → acaba
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { _capture.StopRecording(); } catch { }
        try { _pump?.Wait(1000); } catch { }
        _capture.Dispose();
    }
}
