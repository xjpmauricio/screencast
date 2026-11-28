namespace ScreenCast;

/// <summary>
/// Guarda o frame JPEG mais recente e acorda quem está à espera de um novo (thread-safe).
/// Clientes lentos saltam frames em vez de acumular atraso.
/// </summary>
public sealed class FrameHub
{
    private byte[]? _frame;
    private long _seq;
    private TaskCompletionSource _next = NewTcs();

    private static TaskCompletionSource NewTcs() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public byte[]? Latest => Volatile.Read(ref _frame);
    public long Sequence => Interlocked.Read(ref _seq);

    public void Publish(byte[] frame)
    {
        Volatile.Write(ref _frame, frame);
        Interlocked.Increment(ref _seq);
        Interlocked.Exchange(ref _next, NewTcs()).TrySetResult();
    }

    public void Clear() => Volatile.Write(ref _frame, null);

    public async Task<(byte[] Frame, long Seq)> WaitNextAsync(long lastSeq, CancellationToken ct)
    {
        while (true)
        {
            var waiter = Volatile.Read(ref _next); // ler antes de verificar, para não perder um Publish
            var seq = Sequence;
            var frame = Latest;
            if (seq != lastSeq && frame != null)
                return (frame, seq);
            await waiter.Task.WaitAsync(ct).ConfigureAwait(false);
        }
    }
}
