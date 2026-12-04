using System.Collections.Concurrent;
using System.Threading.Channels;

namespace VR.RoutePlanner.Application.Robots;

/// <summary>
/// Очередь обработки состояния роботов: сообщения одного робота обрабатываются строго
/// по одному и в порядке поступления, разные роботы идут параллельно.
///
/// Зачем: раньше каждое сообщение <c>state</c> запускалось отдельной задачей, и порядок
/// не гарантировался. Более старый снимок мог лечь в базу последним и откатить прогресс
/// резервов (<c>MarkOccupiedAsync</c>) и узлы заказа.
/// </summary>
/// <typeparam name="T">Тип сообщения.</typeparam>
public sealed class RobotStateQueue<T> : IAsyncDisposable
{
    private readonly Func<T, string> _key;
    private readonly Func<T, CancellationToken, Task> _handler;
    private readonly CancellationToken _stopping;
    private readonly ConcurrentDictionary<string, Consumer> _consumers = new(StringComparer.Ordinal);

    /// <summary>
    /// Создает очередь обработки.
    /// </summary>
    /// <param name="key">Как получить ключ робота из сообщения.</param>
    /// <param name="handler">Обработчик одного сообщения.</param>
    /// <param name="stopping">Токен остановки сервиса.</param>
    public RobotStateQueue(
        Func<T, string> key,
        Func<T, CancellationToken, Task> handler,
        CancellationToken stopping)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(handler);

        _key = key;
        _handler = handler;
        _stopping = stopping;
    }

    /// <summary>Сколько роботов сейчас имеет активного обработчика.</summary>
    public int ActiveRobots => _consumers.Count;

    /// <summary>
    /// Ставит сообщение в очередь робота. Обработчик запускается при первом сообщении
    /// и работает, пока есть сообщения либо пока не вызван <see cref="DisposeAsync"/>.
    /// </summary>
    /// <param name="message">Сообщение.</param>
    public void Enqueue(T message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var key = _key(message);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        var consumer = _consumers.GetOrAdd(key, _ => Start(key));
        if (!consumer.Writer.TryWrite(message))
        {
            // Канал закрыт: сервис останавливается, сообщение уже некому обрабатывать.
            consumer.Writer.TryComplete();
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        foreach (var consumer in _consumers.Values)
        {
            consumer.Writer.TryComplete();
        }

        foreach (var consumer in _consumers.Values)
        {
            await consumer.Completed.ConfigureAwait(false);
        }

        _consumers.Clear();
    }

    private Consumer Start(string key)
    {
        var channel = Channel.CreateUnbounded<T>(
            new UnboundedChannelOptions
            {
                SingleReader = true,
                SingleWriter = false,
            });

        var consumer = new Consumer(channel.Writer);
        consumer.Completed = Task.Run(() => ConsumeAsync(key, channel.Reader, consumer), CancellationToken.None);

        return consumer;
    }

    private async Task ConsumeAsync(string key, ChannelReader<T> reader, Consumer consumer)
    {
        try
        {
            await foreach (var message in reader.ReadAllAsync(_stopping).ConfigureAwait(false))
            {
                try
                {
                    await _handler(message, _stopping).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception)
                {
                    // Ошибку одного сообщения не пробрасываем: иначе очередь робота умирает
                    // и все следующие состояния теряются. Диагностику пишет обработчик.
                }
            }
        }
        catch (OperationCanceledException)
        {
            // штатная остановка
        }
        finally
        {
            _consumers.TryRemove(key, out _);
        }
    }

    private sealed class Consumer(ChannelWriter<T> writer)
    {
        public ChannelWriter<T> Writer { get; } = writer;

        public Task Completed { get; set; } = Task.CompletedTask;
    }
}
