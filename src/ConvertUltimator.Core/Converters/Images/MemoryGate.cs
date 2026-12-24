namespace ConvertUltimator.Core.Converters.Images;

/// <summary>Lets many small pictures through together but only a few huge ones, so memory never runs out.</summary>
internal sealed class MemoryGate(long capacity)
{
    private const long Unit = 32L << 20;

    private readonly int _total = (int)Math.Max(1, capacity / Unit);
    private readonly SemaphoreSlim _units = new((int)Math.Max(1, capacity / Unit));
    private readonly SemaphoreSlim _turn = new(1);

    public async Task<IDisposable> EnterAsync(long bytes, CancellationToken ct)
    {
        var wanted = (int)Math.Clamp((bytes + Unit - 1) / Unit, 1, _total);

        // One at a time, or two big ones could each hold half and wait for ever.
        await _turn.WaitAsync(ct).ConfigureAwait(false);
        var held = 0;
        try
        {
            for (; held < wanted; held++)
            {
                await _units.WaitAsync(ct).ConfigureAwait(false);
            }

            return new Pass(_units, held);
        }
        catch
        {
            if (held > 0)
            {
                _units.Release(held);
            }

            throw;
        }
        finally
        {
            _turn.Release();
        }
    }

    private sealed class Pass(SemaphoreSlim units, int held) : IDisposable
    {
        private int _held = held;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _held, 0) is > 0 and var n)
            {
                units.Release(n);
            }
        }
    }
}
