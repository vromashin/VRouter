using System.Collections.Concurrent;

namespace VR.RoutePlanner.Application.Robots;

/// <summary>
/// Блокировка эксклюзивной работы с роботом: по семафору на серийный номер. Потокобезопасна,
/// регистрируется синглтоном, поэтому диспетчер задач и планировщик автопереездов ждут друг
/// друга, а не создают роботу два заказа.
/// </summary>
public sealed class RobotOperationLock : IRobotOperationLock
{
    /// <summary>Замки по роботам: серийный номер → семафор на одну операцию.</summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public async Task<IAsyncDisposable?> TryEnterAsync(string serialNumber, TimeSpan wait, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        // Запись живет столько же, сколько робот в работе: число роботов ограничено парком.
        var gate = _gates.GetOrAdd(serialNumber, _ => new SemaphoreSlim(1, 1));
        var entered = wait > TimeSpan.Zero
            ? await gate.WaitAsync(wait, ct).ConfigureAwait(false)
            : gate.Wait(0);

        return entered ? new Handle(gate) : null;
    }

    /// <summary>Освобождение блокировки ровно один раз, даже если его вызовут дважды.</summary>
    private sealed class Handle : IAsyncDisposable, IDisposable
    {
        private readonly SemaphoreSlim _gate;
        private int _released;

        /// <summary>Создает освобождение для семафора робота.</summary>
        /// <param name="gate">Семафор робота.</param>
        public Handle(SemaphoreSlim gate) => _gate = gate;

        /// <inheritdoc />
        public ValueTask DisposeAsync()
        {
            Release();
            return ValueTask.CompletedTask;
        }

        /// <inheritdoc />
        public void Dispose() => Release();

        private void Release()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0)
            {
                _gate.Release();
            }
        }
    }
}
