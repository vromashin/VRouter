using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;

namespace VR.RoutePlanner.Application.Tasks;

/// <summary>Итог постановки задачи в очередь.</summary>
/// <param name="Queued">Задача принята и стоит в очереди.</param>
/// <param name="Reason">Код отказа: <c>QUEUE_FULL</c> либо <c>DUPLICATE</c>; у принятой задачи <c>null</c>.</param>
/// <param name="Item">Элемент в том виде, в котором его видит очередь: у принятой задачи с заполненными <see cref="RobotTaskQueueItem.EnqueuedAt"/> и <see cref="RobotTaskQueueItem.Sequence"/>.</param>
public sealed record RobotTaskEnqueueResult(bool Queued, string? Reason, RobotTaskQueueItem Item)
{
    /// <summary>Задача принята.</summary>
    /// <param name="item">Элемент очереди с заполненными временем и номером постановки.</param>
    /// <returns>Итог приема.</returns>
    public static RobotTaskEnqueueResult Accepted(RobotTaskQueueItem item) => new(true, null, item);

    /// <summary>Задача отклонена.</summary>
    /// <param name="reason">Код отказа.</param>
    /// <param name="item">Отклоненный элемент.</param>
    /// <returns>Итог отказа.</returns>
    public static RobotTaskEnqueueResult Refused(string reason, RobotTaskQueueItem item) => new(false, reason, item);
}

/// <summary>Снятая с очереди задача и причина снятия.</summary>
/// <param name="Item">Снятый элемент.</param>
/// <param name="Reason">Код причины: <c>QUEUE_TIMEOUT</c> либо код отмены, который передал вызывающий.</param>
public sealed record RobotTaskQueueRemoval(RobotTaskQueueItem Item, string Reason);

/// <summary>
/// Очередь задач робота: одна на все источники (О-1), с приоритетом, защитой от голодания,
/// дедупликацией и пределами длины и ожидания. Потокобезопасна, регистрируется синглтоном.
/// Правило порядка задано один раз в <see cref="Compare"/>: снимок и выдача не расходятся (О-2, О-9).
/// </summary>
public sealed class RobotTaskQueue
{
    /// <summary>Код отказа: очередь заполнена (О-5).</summary>
    public const string CodeQueueFull = "QUEUE_FULL";

    /// <summary>Код отказа: задача не дождалась робота (О-5).</summary>
    public const string CodeQueueTimeout = "QUEUE_TIMEOUT";

    /// <summary>Код отказа: такая задача уже стоит в очереди (О-3).</summary>
    public const string CodeDuplicate = "DUPLICATE";

    /// <summary>
    /// Код возврата задачи в очередь: робот на зарядке не снял признак заряда после
    /// <c>stopCharging</c>, заказ не создан (О-14).
    /// </summary>
    public const string CodeChargingNotStopped = "CHARGING_NOT_STOPPED";

    /// <summary>
    /// Код возврата задачи в очередь: свободных кандидатов нет, все коридоры заняты чужими
    /// резервами трафика (<c>TRAFFIC_BLOCKED</c>), заказ не создан.
    /// </summary>
    public const string CodeCapacityBlocked = "CAPACITY_BLOCKED";

    /// <summary>
    /// Код возврата задачи в очередь: очередь направленного ресурса не выдала разрешение проезда
    /// (<c>direction-queue</c>), заказ не создан. Это ожидание, а не провал задачи.
    /// </summary>
    public const string CodeDirectionQueue = "DIRECTION_QUEUE";

    /// <summary>
    /// Код возврата задачи в очередь: узкий коридор занят или робот ждет в очереди коридора
    /// (<c>corridor-queue</c>), заказ не создан. Это ожидание, а не провал задачи, попытка не расходуется.
    /// </summary>
    public const string CodeCorridorQueue = "CORRIDOR_QUEUE";

    /// <summary>
    /// Код возврата задачи в очередь: узел действия задачи занят другим активным заказом или
    /// уже выданной задачей, заказ не создан. Это ожидание, а не провал задачи.
    /// </summary>
    public const string CodeNodeBusy = "NODE_BUSY";

    private readonly object _gate = new();
    private readonly Dictionary<string, RobotTaskQueueItem> _items = new(StringComparer.Ordinal);
    private readonly IOptions<TaskQueueOptions> _options;
    private readonly TimeProvider _time;
    private long _lastSequence;

    /// <summary>
    /// Создает очередь задач.
    /// </summary>
    /// <param name="options">Параметры <c>Routing:TaskQueue</c>.</param>
    /// <param name="time">Источник времени: по нему ставятся <see cref="RobotTaskQueueItem.EnqueuedAt"/>.</param>
    public RobotTaskQueue(IOptions<TaskQueueOptions> options, TimeProvider time)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);

        _options = options;
        _time = time;
    }

    /// <summary>Число задач в очереди.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _items.Count;
            }
        }
    }

    /// <summary>
    /// Ставит задачу в очередь. Повтор с тем же ключом не добавляется (О-3), задача сверх
    /// <see cref="TaskQueueOptions.MaxQueueLength"/> отклоняется (О-5). Время и номер постановки
    /// назначает очередь.
    /// </summary>
    /// <param name="item">Элемент очереди: ключ, источник, приоритет и время создания у источника.</param>
    /// <param name="enqueuedAt">
    /// Момент постановки, который нужно сохранить: возврат задачи в очередь после отказа робота (О-15)
    /// не должен обнулять ее ожидание, иначе <see cref="PurgeExpired"/> никогда не снимет задачу.
    /// </param>
    /// <returns>Итог приема либо отказа с кодом.</returns>
    public RobotTaskEnqueueResult Enqueue(RobotTaskQueueItem item, DateTimeOffset? enqueuedAt = null)
    {
        ArgumentNullException.ThrowIfNull(item);

        lock (_gate)
        {
            if (_items.ContainsKey(item.Key))
            {
                return RobotTaskEnqueueResult.Refused(CodeDuplicate, item);
            }

            if (_items.Count >= _options.Value.MaxQueueLength)
            {
                return RobotTaskEnqueueResult.Refused(CodeQueueFull, item);
            }

            var queued = item with
            {
                EnqueuedAt = enqueuedAt ?? _time.GetUtcNow(),
                Sequence = ++_lastSequence,
            };
            _items.Add(queued.Key, queued);
            return RobotTaskEnqueueResult.Accepted(queued);
        }
    }

    /// <summary>
    /// Снимает задачу с очереди по ключу: отмена оператором либо отказ по таймауту.
    /// </summary>
    /// <param name="key">Ключ дедупликации элемента.</param>
    /// <returns>Снятый элемент либо <c>null</c>, если такой задачи в очереди нет.</returns>
    public RobotTaskQueueItem? Remove(string key)
    {
        ArgumentNullException.ThrowIfNull(key);

        lock (_gate)
        {
            return _items.Remove(key, out var item) ? item : null;
        }
    }

    /// <summary>
    /// Забирает лучшую задачу по правилу О-2 с учетом эффективного приоритета (О-4).
    /// </summary>
    /// <param name="now">Момент решения: от него считается ожидание в очереди.</param>
    /// <returns>Лучший элемент либо <c>null</c>, если очередь пуста.</returns>
    public RobotTaskQueueItem? TryDequeue(DateTimeOffset now)
    {
        lock (_gate)
        {
            if (_items.Count == 0)
            {
                return null;
            }

            RobotTaskQueueItem? best = null;
            foreach (var candidate in _items.Values)
            {
                if (best is null || Compare(candidate, best, now) < 0)
                {
                    best = candidate;
                }
            }

            _items.Remove(best!.Key);
            return best;
        }
    }

    /// <summary>
    /// Отдает задачи в том же порядке, в котором их выдает <see cref="TryDequeue"/> (О-2, О-8).
    /// </summary>
    /// <param name="now">Момент решения: от него считается ожидание в очереди.</param>
    /// <returns>Снимок очереди в порядке выдачи; сам снимок очередь не меняет.</returns>
    public IReadOnlyList<RobotTaskQueueItem> Snapshot(DateTimeOffset now)
    {
        lock (_gate)
        {
            return Ordered(now);
        }
    }

    /// <summary>
    /// Снимает задачи, ожидающие дольше <see cref="TaskQueueOptions.MaxWaitMinutes"/> (О-5).
    /// </summary>
    /// <param name="now">Момент решения: от него считается ожидание в очереди.</param>
    /// <returns>Снятые задачи с причиной <see cref="CodeQueueTimeout"/> в порядке выдачи.</returns>
    public IReadOnlyList<RobotTaskQueueRemoval> PurgeExpired(DateTimeOffset now)
    {
        lock (_gate)
        {
            var timeout = TimeSpan.FromMinutes(_options.Value.MaxWaitMinutes);
            var expired = Ordered(now)
                .Where(item => now - item.EnqueuedAt >= timeout)
                .ToList();

            var removed = new List<RobotTaskQueueRemoval>(expired.Count);
            foreach (var item in expired)
            {
                if (_items.Remove(item.Key))
                {
                    removed.Add(new RobotTaskQueueRemoval(item, CodeQueueTimeout));
                }
            }

            return removed;
        }
    }

    /// <summary>Задачи в порядке выдачи; вызывается под <see cref="_gate"/>.</summary>
    private List<RobotTaskQueueItem> Ordered(DateTimeOffset now)
    {
        var items = _items.Values.ToList();
        items.Sort((left, right) => Compare(left, right, now));
        return items;
    }

    /// <summary>
    /// Единственное правило порядка (О-2, О-4): <c>IsHighestPriority</c> по убыванию,
    /// затем эффективный приоритет, затем <see cref="RobotTaskQueueItem.CreatedAt"/>,
    /// затем номер постановки.
    /// </summary>
    private int Compare(RobotTaskQueueItem left, RobotTaskQueueItem right, DateTimeOffset now)
    {
        if (left.IsHighestPriority != right.IsHighestPriority)
        {
            return left.IsHighestPriority ? -1 : 1;
        }

        var priority = EffectivePriority(left, now).CompareTo(EffectivePriority(right, now));
        if (priority != 0)
        {
            return priority;
        }

        var created = left.CreatedAt.CompareTo(right.CreatedAt);
        return created != 0 ? created : left.Sequence.CompareTo(right.Sequence);
    }

    /// <summary>
    /// Эффективный приоритет (О-4): каждая минута ожидания сверх
    /// <see cref="TaskQueueOptions.AgingAfterMinutes"/> сдвигает число на <see cref="TaskQueueOptions.AgingStep"/>,
    /// но не ниже <see cref="TaskQueueOptions.MinEffectivePriority"/>.
    /// </summary>
    private int EffectivePriority(RobotTaskQueueItem item, DateTimeOffset now)
    {
        var options = _options.Value;
        var waitedMinutes = (now - item.EnqueuedAt).TotalMinutes;
        if (waitedMinutes <= options.AgingAfterMinutes)
        {
            return item.Priority;
        }

        var shift = Math.Floor(waitedMinutes - options.AgingAfterMinutes) * options.AgingStep;
        var effective = item.Priority - shift;
        return effective <= options.MinEffectivePriority ? options.MinEffectivePriority : (int)effective;
    }
}
