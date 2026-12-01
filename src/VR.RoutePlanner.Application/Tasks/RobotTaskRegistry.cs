namespace VR.RoutePlanner.Application.Tasks;

/// <summary>Состояние задачи в реестре диспетчера (О-3, О-10).</summary>
public enum RobotTaskRunState
{
    /// <summary>Задача выдана роботу и исполняется.</summary>
    Running = 0,

    /// <summary>Задача выполнена: робот довез заказ до цели.</summary>
    Finished = 1,

    /// <summary>Задача провалена: ошибка исполнения либо отказ очереди.</summary>
    Failed = 2,

    /// <summary>Задача отменена по событию WMS.</summary>
    Cancelled = 3,
}

/// <summary>
/// Запись реестра: какую задачу исполняет робот, под каким заказом и в каком состоянии.
/// </summary>
/// <param name="TaskId">Идентификатор задачи WMS.</param>
/// <param name="SerialNumber">Робот, которому выдана задача.</param>
/// <param name="StartedAt">Момент выдачи задачи роботу.</param>
public sealed record RobotTaskRun(string TaskId, string SerialNumber, DateTimeOffset StartedAt)
{
    /// <summary>Заказ задачи; заполняется сразу после его создания, до этого <c>null</c>.</summary>
    public string? OrderId { get; init; }

    /// <summary>Состояние задачи.</summary>
    public RobotTaskRunState State { get; init; } = RobotTaskRunState.Running;

    /// <summary>Отмена WMS уже отправлена роботу: повторное событие игнорируется.</summary>
    public bool CancelRequested { get; init; }

    /// <summary>Задача исполняется прямо сейчас.</summary>
    public bool IsRunning => State == RobotTaskRunState.Running;
}

/// <summary>
/// Реестр задач диспетчера: кто из роботов какую задачу исполняет и какие задачи уже
/// завершились. Повторная постановка задачи из реестра отбрасывается как <c>DUPLICATE</c> (О-3),
/// по нему же отмена находит робота и заказ (О-10). Потокобезопасен, регистрируется синглтоном.
/// Размер ограничен: хранятся только последние <see cref="DefaultCapacity"/> завершенных задач,
/// чтобы реестр не рос бесконечно.
/// </summary>
public sealed class RobotTaskRegistry
{
    /// <summary>Сколько завершенных задач помнится по умолчанию.</summary>
    public const int DefaultCapacity = 1000;

    private readonly object _gate = new();
    private readonly Dictionary<string, RobotTaskRun> _runs = new(StringComparer.Ordinal);

    /// <summary>Порядок завершения: по нему вытесняются самые старые записи.</summary>
    private readonly Queue<string> _completed = new();

    /// <summary>
    /// Задачи, о начале исполнения которых уже объявлено в <c>tasks-events</c>. Признак
    /// переживает возврат задачи в очередь (<see cref="Forget"/>): повторная выдача роботу
    /// второй <c>Running</c> не публикует, иначе WMS видит два начала подряд.
    /// </summary>
    private readonly HashSet<string> _runningPublished = new(StringComparer.Ordinal);
    private readonly int _capacity;
    private readonly TimeProvider _time;

    /// <summary>
    /// Создает реестр с предельным числом записей <see cref="DefaultCapacity"/>.
    /// </summary>
    /// <param name="time">Источник времени: по нему ставится <see cref="RobotTaskRun.StartedAt"/>.</param>
    public RobotTaskRegistry(TimeProvider time)
        : this(time, DefaultCapacity)
    {
    }

    /// <summary>
    /// Создает реестр с заданным предельным числом записей.
    /// </summary>
    /// <param name="time">Источник времени: по нему ставится <see cref="RobotTaskRun.StartedAt"/>.</param>
    /// <param name="capacity">Сколько завершенных задач помнить; запущенные не вытесняются.</param>
    public RobotTaskRegistry(TimeProvider time, int capacity)
    {
        ArgumentNullException.ThrowIfNull(time);
        ArgumentOutOfRangeException.ThrowIfLessThan(capacity, 1);

        _time = time;
        _capacity = capacity;
    }

    /// <summary>Число записей реестра.</summary>
    public int Count
    {
        get
        {
            lock (_gate)
            {
                return _runs.Count;
            }
        }
    }

    /// <summary>Задача уже выдавалась: исполняется или завершена (О-3).</summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns><c>true</c>, если задача есть в реестре.</returns>
    public bool Contains(string taskId)
    {
        lock (_gate)
        {
            return _runs.ContainsKey(taskId);
        }
    }

    /// <summary>Запись реестра по задаче.</summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns>Запись либо <c>null</c>, если задача не выдавалась.</returns>
    public RobotTaskRun? Find(string taskId)
    {
        lock (_gate)
        {
            return _runs.GetValueOrDefault(taskId);
        }
    }

    /// <summary>
    /// Регистрирует выдачу задачи роботу. Задача, уже известная реестру, не выдается второй раз.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <param name="serialNumber">Робот, получивший задачу.</param>
    /// <returns><c>true</c>, если запись создана.</returns>
    public bool TryStart(string taskId, string serialNumber)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(serialNumber);

        lock (_gate)
        {
            if (_runs.ContainsKey(taskId))
            {
                return false;
            }

            _runs[taskId] = new RobotTaskRun(taskId, serialNumber, _time.GetUtcNow());
            return true;
        }
    }

    /// <summary>Запоминает заказ задачи: по нему отмена понимает, что отменять (О-10).</summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <param name="orderId">Заказ, созданный под задачу.</param>
    public void SetOrderId(string taskId, string orderId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        lock (_gate)
        {
            if (_runs.TryGetValue(taskId, out var run))
            {
                _runs[taskId] = run with { OrderId = orderId };
            }
        }
    }

    /// <summary>
    /// Помечает, что о начале исполнения задачи уже объявлено в <c>tasks-events</c>.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns><c>true</c>, если <c>Running</c> по этой задаче еще не публиковался.</returns>
    public bool TryMarkRunningPublished(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        lock (_gate)
        {
            return _runningPublished.Add(taskId);
        }
    }

    /// <summary>Помечает, что отмена задачи уже отправлена роботу.</summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns><c>true</c>, если пометка поставлена впервые.</returns>
    public bool TryRequestCancel(string taskId)
    {
        lock (_gate)
        {
            if (!_runs.TryGetValue(taskId, out var run) || run.CancelRequested)
            {
                return false;
            }

            _runs[taskId] = run with { CancelRequested = true };
            return true;
        }
    }

    /// <summary>
    /// Снимает пометку об отправленной отмене: команда роботу не ушла, поэтому повторное
    /// событие отмены должно снова попробовать ее отправить.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    public void ResetCancelRequest(string taskId)
    {
        lock (_gate)
        {
            if (_runs.TryGetValue(taskId, out var run) && run.CancelRequested)
            {
                _runs[taskId] = run with { CancelRequested = false };
            }
        }
    }

    /// <summary>Отмена задачи уже отправлена роботу.</summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns><c>true</c>, если отмена отправлена.</returns>
    public bool IsCancelRequested(string taskId)
    {
        lock (_gate)
        {
            return _runs.TryGetValue(taskId, out var run) && run.CancelRequested;
        }
    }

    /// <summary>
    /// Переводит задачу в терминальное состояние. Завершенные записи вытесняются по одной,
    /// когда их число превышает предел: так реестр не растет бесконечно.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <param name="state">Терминальное состояние задачи.</param>
    public void Finish(string taskId, RobotTaskRunState state)
    {
        if (state == RobotTaskRunState.Running)
        {
            throw new ArgumentOutOfRangeException(
                nameof(state),
                state,
                "Задача переводится только в терминальное состояние.");
        }

        lock (_gate)
        {
            if (!_runs.TryGetValue(taskId, out var run) || !run.IsRunning)
            {
                return;
            }

            _runs[taskId] = run with { State = state };
            _completed.Enqueue(taskId);
            _runningPublished.Remove(taskId);

            while (_completed.Count > _capacity)
            {
                _runs.Remove(_completed.Dequeue());
            }
        }
    }

    /// <summary>
    /// Забывает запись реестра: задача возвращена в очередь и будет выдана заново (О-15).
    /// Терминальное состояние не ставится, иначе повторная выдача считается дублем.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    public void Forget(string taskId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(taskId);

        lock (_gate)
        {
            _runs.Remove(taskId);
        }
    }

    /// <summary>Задачи, исполняемые прямо сейчас: кто какую задачу ведет.</summary>
    /// <returns>Записи в порядке выдачи.</returns>
    public IReadOnlyList<RobotTaskRun> Running()
    {
        lock (_gate)
        {
            return _runs.Values
                .Where(run => run.IsRunning)
                .OrderBy(run => run.StartedAt)
                .ThenBy(run => run.TaskId, StringComparer.Ordinal)
                .ToList();
        }
    }
}
