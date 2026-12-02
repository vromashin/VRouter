using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Robots;

namespace VR.RoutePlanner.Application.Telemetry;

/// <summary>
/// Участок заказа в телеметрии: границы плана, плановые метки и число ресурсов.
/// </summary>
/// <param name="Sequence">Номер участка в заказе, начиная с единицы.</param>
/// <param name="FirstNodeSequenceId">Номер первого узла участка в плане заказа.</param>
/// <param name="LastNodeSequenceId">Номер последнего узла участка в плане заказа.</param>
/// <param name="PlannedStart">Плановое начало участка, UTC.</param>
/// <param name="PlannedEnd">Плановое окончание участка, UTC.</param>
/// <param name="ResourceCount">Число ресурсов участка: узлы и ребра по индексам плана.</param>
/// <param name="PlannedWaitingSeconds">Плановое ожидание на участке, секунды.</param>
public sealed record OrderTelemetrySegment(
    int Sequence,
    int FirstNodeSequenceId,
    int LastNodeSequenceId,
    DateTimeOffset PlannedStart,
    DateTimeOffset PlannedEnd,
    int ResourceCount,
    double PlannedWaitingSeconds);

/// <summary>
/// Данные расчета маршрута, которые попадают в телеметрию при создании заказа.
/// </summary>
/// <param name="OrderId">Заказ.</param>
/// <param name="TaskId">Задача WMS, если заказ выдан по задаче.</param>
/// <param name="RobotId">Робот.</param>
/// <param name="MapVersionId">Версия карты.</param>
/// <param name="StartNodeId">Начальный узел.</param>
/// <param name="TargetNodeId">Целевой узел.</param>
/// <param name="PlannedDistanceMeters">Длина по плану, метры.</param>
/// <param name="PlannedDurationSeconds">Время по плану, секунды.</param>
/// <param name="PlannedWaitingSeconds">Ожидание по плану, секунды.</param>
/// <param name="CalculationTimeMs">Время расчета маршрута, миллисекунды.</param>
/// <param name="CreatedAt">Момент создания заказа, UTC.</param>
/// <param name="Segments">Участки заказа по порядку.</param>
/// <param name="Alternatives">Рассмотренные варианты маршрута; выбранный помечен.</param>
public sealed record OrderTelemetryPlan(
    string OrderId,
    string? TaskId,
    string RobotId,
    Guid MapVersionId,
    string StartNodeId,
    string TargetNodeId,
    double PlannedDistanceMeters,
    double PlannedDurationSeconds,
    double PlannedWaitingSeconds,
    int CalculationTimeMs,
    DateTimeOffset CreatedAt,
    IReadOnlyList<OrderTelemetrySegment> Segments,
    IReadOnlyList<RouteVariantOption> Alternatives);

/// <summary>
/// Состояние склада на расчет маршрута. Показатели, которых в этом слое нет, передаются нулями.
/// </summary>
/// <param name="OrderId">Заказ, на расчете которого снят снимок.</param>
/// <param name="RobotId">Робот.</param>
/// <param name="TakenAt">Момент снимка, UTC.</param>
/// <param name="ActiveRobots">Число активных роботов.</param>
/// <param name="OccupiedResources">Число занятых ресурсов.</param>
/// <param name="ReservedResources">Число зарезервированных ресурсов.</param>
/// <param name="QueuedTasks">Глубина очереди задач.</param>
/// <param name="NarrowSections">
/// Число узких секций на маршруте; ноль до этапа 6, где узкие секции появятся в модели карты.
/// </param>
/// <param name="OppositeFlows">
/// Число встречных потоков; ноль до этапа 6, где встречные потоки появятся в модели карты.
/// </param>
/// <param name="TaskRate">Интенсивность поступления задач, задач в минуту; ноль до этапа 6.</param>
public sealed record OrderTelemetrySnapshot(
    string OrderId,
    string RobotId,
    DateTimeOffset TakenAt,
    int ActiveRobots,
    int OccupiedResources,
    int ReservedResources,
    int QueuedTasks,
    int NarrowSections,
    int OppositeFlows,
    double TaskRate);

/// <summary>
/// Наполнение телеметрии из потока заказа: плановые показатели при создании, фактические
/// при завершении, участки, альтернативы и снимок склада на расчет маршрута.
///
/// Записи ставятся только в <see cref="ITelemetrySink"/>: контекст базы <c>vrp_telemetry</c>
/// из доменных сервисов не виден, а ошибка телеметрии не покидает этот класс. Ключ строки заказа
/// выводится из <c>OrderId</c>, поэтому плановая и фактическая записи обновляют одну строку
/// и после рестарта сервиса. Фактические ожидание и пробег считаются по потоку <c>state</c>:
/// простой при <c>driving = false</c> и сумма смещений позиции между сообщениями.
/// </summary>
public sealed class OrderTelemetryRecorder
{
    /// <summary>Предел одного наблюдения: разрыв между <c>state</c> больше не считается простоем.</summary>
    private static readonly TimeSpan MaxObservationGap = TimeSpan.FromMinutes(10);

    private static readonly string AlgorithmVersion =
        typeof(OrderTelemetryRecorder).Assembly.GetName().Version?.ToString() ?? "unknown";

    private readonly ITelemetrySink _sink;
    private readonly IOptions<TelemetryOptions> _options;
    private readonly TimeProvider _time;
    private readonly ILogger<OrderTelemetryRecorder>? _logger;
    private readonly ITelemetryWarehouseState? _warehouse;
    private readonly IRouteSegmentRepository? _segments;
    private readonly IOptions<RoutePlannerOptions>? _routing;
    private readonly IOptions<ReservationOptions>? _reservation;
    private readonly ConcurrentDictionary<string, OrderState> _states = new(StringComparer.Ordinal);

    /// <summary>Создает наполнитель телеметрии потока заказа.</summary>
    /// <param name="sink">Очередь фонового писателя.</param>
    /// <param name="options">Параметры <c>Telemetry</c>.</param>
    /// <param name="time">Источник времени.</param>
    /// <param name="logger">Журнал; необязателен, чтобы сервис собирался в тестах без логгера.</param>
    /// <param name="warehouse">
    /// Счетчики склада для снимка; <c>null</c> — снимок пишется нулями.
    /// </param>
    /// <param name="segments">
    /// Участки заказа <c>vrt_RouteSegment</c> для фактических меток; <c>null</c> — метки плановые.
    /// </param>
    /// <param name="routing">
    /// Параметры <c>Routing</c> для хеша <c>ParametersHash</c>; <c>null</c> — значения по умолчанию.
    /// </param>
    /// <param name="reservation">
    /// Параметры <c>Routing:Reservation</c> для хеша <c>ParametersHash</c>; <c>null</c> — значения по умолчанию.
    /// </param>
    public OrderTelemetryRecorder(
        ITelemetrySink sink,
        IOptions<TelemetryOptions> options,
        TimeProvider time,
        ILogger<OrderTelemetryRecorder>? logger = null,
        ITelemetryWarehouseState? warehouse = null,
        IRouteSegmentRepository? segments = null,
        IOptions<RoutePlannerOptions>? routing = null,
        IOptions<ReservationOptions>? reservation = null)
    {
        ArgumentNullException.ThrowIfNull(sink);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(time);

        _sink = sink;
        _options = options;
        _time = time;
        _logger = logger;
        _warehouse = warehouse;
        _segments = segments;
        _routing = routing;
        _reservation = reservation;
    }

    /// <summary>
    /// Наполнитель выключенной телеметрии: собирается сервисом, когда писатель не зарегистрирован
    /// (например, в тестах потока заказа). Записи не принимаются, ошибок нет.
    /// </summary>
    public static OrderTelemetryRecorder Disabled { get; } =
        new(new NullTelemetrySink(), Options.Create(new TelemetryOptions()), TimeProvider.System);

    /// <summary>
    /// Записывает заказ с плановыми показателями, его участки и рассмотренные варианты маршрута.
    /// </summary>
    /// <param name="plan">Данные расчета маршрута.</param>
    /// <returns><c>true</c>, если заказ принят в очередь писателя.</returns>
    public bool RecordOrderPlanned(OrderTelemetryPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);

        try
        {
            var scenarioId = _options.Value.ScenarioId;
            var parametersHash = ParametersHash();
            var order = new TelemetryOrderRecord
            {
                Id = OrderRowId(plan.OrderId),
                OrderId = plan.OrderId,
                TaskId = plan.TaskId,
                RobotId = plan.RobotId,
                ScenarioId = scenarioId,
                MapVersionId = plan.MapVersionId,
                StartNodeId = plan.StartNodeId,
                TargetNodeId = plan.TargetNodeId,
                PlannedDistanceMeters = plan.PlannedDistanceMeters,
                PlannedDurationSeconds = plan.PlannedDurationSeconds,
                PlannedWaitingSeconds = plan.PlannedWaitingSeconds,
                CalculationTimeMs = plan.CalculationTimeMs,
                Replans = 0,
                Conflicts = 0,
                Status = "Planned",
                AlgorithmVersion = AlgorithmVersion,
                ParametersHash = parametersHash,
                CreatedAt = plan.CreatedAt,
            };

            var segments = new List<(int Sequence, Guid Id, TelemetrySegmentRecord Record)>();
            foreach (var segment in plan.Segments)
            {
                var record = new TelemetrySegmentRecord
                {
                    // Ключ участка выводится из OrderId и номера участка: строка переживает
                    // рестарт сервиса, а повторная запись обновляет её, а не вставляет вторую.
                    Id = SegmentRowId(plan.OrderId, segment.Sequence),
                    OrderId = plan.OrderId,
                    RobotId = plan.RobotId,
                    Sequence = segment.Sequence,
                    FirstNodeSequenceId = segment.FirstNodeSequenceId,
                    LastNodeSequenceId = segment.LastNodeSequenceId,
                    PlannedStart = segment.PlannedStart,
                    PlannedEnd = segment.PlannedEnd,
                    WaitSeconds = segment.PlannedWaitingSeconds,
                    ResourceCount = segment.ResourceCount,
                    Status = "Planned",
                    Reason = null,
                };

                segments.Add((segment.Sequence, record.Id, record));
                _sink.EnqueueSegment(record);
            }

            var state = new OrderState(order, segments);
            _states[plan.OrderId] = state;

            EnqueueAlternatives(plan);

            return _sink.EnqueueOrder(order);
        }
        catch (Exception exception)
        {
            Skip("плановые показатели заказа", plan.OrderId, exception);
            return false;
        }
    }

    /// <summary>
    /// Снимает счетчики склада через <see cref="ITelemetryWarehouseState"/> и пишет снимок.
    /// Ошибка источника не покидает наполнитель: снимок пишется нулями, поток заказа продолжается.
    /// Узкие секции, встречные потоки и интенсивность задач остаются нулями до этапа 6.
    /// </summary>
    /// <param name="orderId">Заказ, на расчете которого снят снимок.</param>
    /// <param name="robotId">Робот.</param>
    /// <param name="query">Версия карты, ресурсы маршрута и интервал интереса.</param>
    /// <param name="takenAt">Момент снимка, UTC.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если снимок принят в очередь писателя.</returns>
    public async Task<bool> RecordSnapshotAsync(
        string orderId,
        string robotId,
        TelemetryWarehouseQuery query,
        DateTimeOffset takenAt,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        var counts = TelemetryWarehouseCounts.Empty;
        try
        {
            if (_warehouse is not null)
            {
                counts = await _warehouse.GetAsync(query, ct).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            Skip("снимок склада", orderId, exception);
        }

        return RecordSnapshot(new OrderTelemetrySnapshot(
            orderId,
            robotId,
            takenAt,
            counts.ActiveRobots,
            counts.OccupiedResources,
            counts.ReservedResources,
            counts.QueuedTasks,
            NarrowSections: 0,
            OppositeFlows: 0,
            TaskRate: 0));
    }

    /// <summary>Записывает снимок состояния склада на расчет маршрута.</summary>
    /// <param name="snapshot">Показатели склада.</param>
    /// <returns><c>true</c>, если снимок принят в очередь писателя.</returns>
    public bool RecordSnapshot(OrderTelemetrySnapshot snapshot)

    {
        ArgumentNullException.ThrowIfNull(snapshot);

        try
        {
            return _sink.EnqueueSnapshot(new TelemetrySnapshotRecord
            {
                Id = Guid.NewGuid(),
                OrderId = snapshot.OrderId,
                RobotId = snapshot.RobotId,
                TakenAt = snapshot.TakenAt,
                ActiveRobots = snapshot.ActiveRobots,
                OccupiedResources = snapshot.OccupiedResources,
                ReservedResources = snapshot.ReservedResources,
                QueuedTasks = snapshot.QueuedTasks,
                NarrowSections = snapshot.NarrowSections,
                OppositeFlows = snapshot.OppositeFlows,
                TaskRate = snapshot.TaskRate,
            });
        }
        catch (Exception exception)
        {
            Skip("снимок склада", snapshot.OrderId, exception);
            return false;
        }
    }

    /// <summary>
    /// Копит фактические показатели по сообщению <c>state</c>: простой при <c>driving = false</c>,
    /// число остановок и пройденную дистанцию по смещениям позиции.
    /// </summary>
    /// <param name="order">Активный заказ робота.</param>
    /// <param name="snapshot">Сообщение <c>state</c>.</param>
    public void ObserveOrderState(RobotOrder order, RobotSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentNullException.ThrowIfNull(snapshot);

        try
        {
            if (!_states.TryGetValue(order.OrderId, out var state))
            {
                return;
            }

            var now = snapshot.ReceivedAt;
            if (state.LastObservedAt is { } previous && now > previous)
            {
                var gap = now - previous;
                if (gap <= MaxObservationGap)
                {
                    if (!state.LastDriving)
                    {
                        state.WaitingSeconds += gap.TotalSeconds;
                    }

                    state.DistanceMeters += Math.Sqrt(
                        Math.Pow(snapshot.PositionX - state.LastPositionX, 2)
                        + Math.Pow(snapshot.PositionY - state.LastPositionY, 2));
                }
            }

            if (state.LastObservedAt is not null && state.LastDriving && !snapshot.Driving)
            {
                state.Stops++;
            }

            state.LastObservedAt = now;
            state.LastDriving = snapshot.Driving;
            state.LastPositionX = snapshot.PositionX;
            state.LastPositionY = snapshot.PositionY;
        }
        catch (Exception exception)
        {
            Skip("наблюдение заказа", order.OrderId, exception);
        }
    }

    /// <summary>
    /// Дописывает фактические показатели заказа и статус участков, читая фактические метки
    /// участков из <c>vrt_RouteSegment</c>. Строка заказа пишется с тем же ключом, что и при
    /// создании: ключ выводится из <c>OrderId</c>, поэтому писатель обновляет ее, а не вставляет
    /// вторую, и после рестарта сервиса.
    ///
    /// Фактическое ожидание и остановки взяты из потока <c>state</c>. Участки получают
    /// <c>StartedAt</c>/<c>CompletedAt</c> и статус из <c>vrt_RouteSegment</c>, а ожидание
    /// участка считается как разница между плановым и фактическим концом. Если планового
    /// комплекта в памяти нет (заказ создан до рестарта сервиса), строки участков создаются
    /// заново по ключу <c>OrderId + Sequence</c> с теми полями, что известны из
    /// <c>vrt_RouteSegment</c>.
    /// Ошибка чтения участков не мешает записи заказа: метки остаются плановыми.
    /// </summary>
    /// <param name="order">Заказ в терминальном статусе.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns><c>true</c>, если строка заказа принята в очередь писателя.</returns>
    public async Task<bool> RecordOrderFinishedAsync(RobotOrder order, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(order);

        var segments = await LoadSegmentsAsync(order.OrderId, ct).ConfigureAwait(false);
        return RecordOrderFinished(order, segments);
    }

    /// <summary>
    /// Дописывает фактические показатели заказа и статус участков. Строка заказа пишется
    /// с тем же ключом, что и при создании: ключ выводится из <c>OrderId</c>, поэтому писатель
    /// обновляет ее, а не вставляет вторую. Если плановой записи нет (заказ создан до рестарта
    /// сервиса или при выключенной телеметрии), строка создается с тем, что известно из заказа.
    ///
    /// Фактическое ожидание и остановки взяты из потока <c>state</c>. Участки получают статус
    /// и причину заказа, а плановые метки остаются как есть: фактические метки берет
    /// <see cref="RecordOrderFinishedAsync"/> из <c>vrt_RouteSegment</c>. Без участков заказа
    /// этот путь пишет только те, что были в плановом комплекте в памяти: строки участков
    /// по <c>vrt_RouteSegment</c> создает <see cref="RecordOrderFinishedAsync"/>.
    /// </summary>
    /// <param name="order">Заказ в терминальном статусе.</param>
    /// <returns><c>true</c>, если строка заказа принята в очередь писателя.</returns>
    public bool RecordOrderFinished(RobotOrder order) => RecordOrderFinished(order, segments: null);

    /// <summary>
    /// Дописывает фактические показатели заказа и участков по уже прочитанным участкам заказа.
    /// </summary>
    /// <param name="order">Заказ в терминальном статусе.</param>
    /// <param name="segments">
    /// Участки <c>vrt_RouteSegment</c> по номеру участка; <c>null</c> — фактических меток нет.
    /// </param>
    /// <returns><c>true</c>, если строка заказа принята в очередь писателя.</returns>
    private bool RecordOrderFinished(RobotOrder order, IReadOnlyList<RouteSegmentEntry>? segments)

    {
        ArgumentNullException.ThrowIfNull(order);

        try
        {
            // Ключ строки заказа выводится из OrderId, поэтому он не зависит от памяти процесса:
            // заказ, начатый до рестарта сервиса, дописывается в ту же строку, что и при создании.
            _states.TryRemove(order.OrderId, out var state);

            var finishedAt = order.CompletedAt ?? _time.GetUtcNow();
            var record = state is null ? BaseRecord(order) : CopyOf(state.Order);
            record.ActualDurationSeconds = Math.Max(0, (finishedAt - record.CreatedAt).TotalSeconds);
            record.ActualWaitingSeconds = state?.WaitingSeconds ?? 0;
            record.ActualDistanceMeters = state?.DistanceMeters ?? 0;
            record.Stops = state?.Stops ?? 0;
            record.Replans = order.OrderUpdateId;
            record.Conflicts = state?.Conflicts ?? 0;
            record.Status = TerminalStatus(order.Status);
            record.FailureReason = Shorten(order.FailureReason, 64);
            record.CompletedAt = finishedAt;

            foreach (var segment in state?.Segments ?? new List<(int Sequence, Guid Id, TelemetrySegmentRecord Record)>())
            {
                var updated = CopyOf(segment.Record);
                updated.Status = record.Status;
                updated.Reason = record.FailureReason;

                if (FindSegment(segments, segment.Sequence) is { } actual)
                {
                    // Фактические метки участка из vrt_RouteSegment: когда робот вошел в участок
                    // и когда прошел его последний узел.
                    updated.ActualStart = actual.StartedAt;
                    updated.ActualEnd = actual.CompletedAt;
                    updated.Status = actual.Status.ToString();
                    updated.WaitSeconds = SegmentWaitSeconds(segment.Record, actual);
                }

                _sink.EnqueueSegment(updated);
            }

            // Планового комплекта в памяти нет: заказ создан до рестарта сервиса или телеметрия
            // была выключена. Строки участков создаются заново по ключу OrderId + Sequence,
            // поэтому повторное завершение обновляет их, а не вставляет вторые.
            foreach (var actual in segments ?? Array.Empty<RouteSegmentEntry>())
            {
                if (state is not null && HasSequence(state.Segments, actual.Sequence))
                {
                    continue;
                }

                _sink.EnqueueSegment(SegmentRecordOf(actual, record.FailureReason));
            }

            return _sink.EnqueueOrder(record);
        }
        catch (Exception exception)
        {
            Skip("фактические показатели заказа", order.OrderId, exception);
            return false;
        }
    }

    /// <summary>
    /// Строка заказа без плановых показателей: собирается при завершении, когда плановой записи
    /// нет (заказ создан до рестарта сервиса или при выключенной телеметрии). Плановые величины
    /// остаются нулями, ключ строки тот же, что у плановой записи.
    /// </summary>
    /// <param name="order">Заказ в терминальном статусе.</param>
    /// <returns>Строка заказа с тем, что известно из <c>vrt_RobotOrder</c>.</returns>
    private TelemetryOrderRecord BaseRecord(RobotOrder order) => new()
    {
        Id = OrderRowId(order.OrderId),
        OrderId = order.OrderId,
        TaskId = order.OrderId.StartsWith("TSK:", StringComparison.Ordinal) ? order.OrderId : null,
        RobotId = order.AgvSerialNumber,
        ScenarioId = _options.Value.ScenarioId,
        MapVersionId = Guid.Empty,
        StartNodeId = order.Nodes.Count > 0 ? order.Nodes[0].NodeId : string.Empty,
        TargetNodeId = order.TargetNodeId ?? string.Empty,
        PlannedDistanceMeters = 0,
        PlannedDurationSeconds = 0,
        PlannedWaitingSeconds = 0,
        CalculationTimeMs = 0,
        Replans = 0,
        Conflicts = 0,
        Status = "Planned",
        AlgorithmVersion = AlgorithmVersion,
        ParametersHash = ParametersHash(),
        CreatedAt = order.CreatedAt,
    };

    /// <summary>
    /// Ключ строки заказа: <c>Guid</c> из SHA-256 строки <c>OrderId</c>. Один и тот же заказ
    /// всегда дает один и тот же ключ, поэтому плановая и фактическая записи обновляют одну
    /// строку и после рестарта сервиса.
    /// </summary>
    /// <param name="orderId">Идентификатор заказа.</param>
    /// <returns>Ключ строки <c>vrt_TelemetryOrder</c>.</returns>
    private static Guid OrderRowId(string orderId) =>
        DeterministicId($"vrp:telemetry:order:{orderId}");

    /// <summary>
    /// Ключ строки участка: <c>Guid</c> из SHA-256 от <c>OrderId</c> и номера участка. Один и тот же
    /// участок всегда дает один и тот же ключ, поэтому строки участков не дублируются ни при
    /// повторном завершении, ни после рестарта сервиса.
    /// </summary>
    /// <param name="orderId">Идентификатор заказа.</param>
    /// <param name="sequence">Номер участка в заказе.</param>
    /// <returns>Ключ строки <c>vrt_TelemetrySegment</c>.</returns>
    private static Guid SegmentRowId(string orderId, int sequence) =>
        DeterministicId($"vrp:telemetry:segment:{orderId}:{sequence}");

    /// <summary>
    /// Стабильный <c>Guid</c> из SHA-256 текстового ключа: один и тот же текст всегда дает один
    /// и тот же ключ, поэтому записи телеметрии обновляют строку, а не вставляют вторую,
    /// в том числе в новом процессе сервиса.
    /// </summary>
    /// <param name="key">Текст ключа.</param>
    /// <returns>Ключ строки телеметрии.</returns>
    private static Guid DeterministicId(string key)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var bytes = new byte[16];
        Array.Copy(hash, bytes, bytes.Length);

        // Версия 5 и вариант RFC 4122: ключ выглядит как UUID и остается стабильным.
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x50);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    /// <summary>
    /// Статус заказа для телеметрии: только <c>Completed</c>, <c>Failed</c> и <c>Cancelled</c>.
    /// </summary>
    /// <param name="status">Статус заказа из <c>vrt_RobotOrder</c>.</param>
    /// <returns>Статус телеметрии.</returns>
    public static string TerminalStatus(string? status) => status switch
    {
        RobotOrderStatuses.Completed => RobotOrderStatuses.Completed,
        RobotOrderStatuses.Cancelled => RobotOrderStatuses.Cancelled,
        _ => RobotOrderStatuses.Failed,
    };

    /// <summary>Ставит в очередь до <c>Telemetry:AlternativesLimit</c> рассмотренных вариантов.</summary>
    private void EnqueueAlternatives(OrderTelemetryPlan plan)
    {
        var limit = Math.Max(1, _options.Value.AlternativesLimit);
        var rank = 0;

        foreach (var option in plan.Alternatives)
        {
            if (rank >= limit)
            {
                return;
            }

            rank++;
            _sink.EnqueueAlternative(new TelemetryAlternativeRecord
            {
                Id = Guid.NewGuid(),
                OrderId = plan.OrderId,
                Rank = (short)rank,
                DistanceMeters = option.DistanceMeters,
                DurationSeconds = option.DurationSeconds,
                WaitingSeconds = option.WaitingSeconds,
                Score = option.Score,
                Chosen = option.Chosen,
                Reason = Shorten(option.Reason, 64),
            });
        }
    }

    /// <summary>
    /// Хеш параметров маршрутизации и версии сборки. Параметры телеметрии в хеш не входят:
    /// он отвечает на вопрос, какими параметрами посчитан маршрут, а не как записана телеметрия.
    /// </summary>
    /// <returns>Шестнадцатеричный SHA-256, 64 символа.</returns>
    private string ParametersHash() =>
        RoutingParametersFingerprint.Compute(_routing?.Value, _reservation?.Value, AlgorithmVersion);

    private static TelemetryOrderRecord CopyOf(TelemetryOrderRecord source) => new()
    {
        Id = source.Id,
        OrderId = source.OrderId,
        TaskId = source.TaskId,
        RobotId = source.RobotId,
        ScenarioId = source.ScenarioId,
        MapVersionId = source.MapVersionId,
        StartNodeId = source.StartNodeId,
        TargetNodeId = source.TargetNodeId,
        PlannedDistanceMeters = source.PlannedDistanceMeters,
        PlannedDurationSeconds = source.PlannedDurationSeconds,
        PlannedWaitingSeconds = source.PlannedWaitingSeconds,
        CalculationTimeMs = source.CalculationTimeMs,
        ActualDurationSeconds = source.ActualDurationSeconds,
        ActualWaitingSeconds = source.ActualWaitingSeconds,
        ActualDistanceMeters = source.ActualDistanceMeters,
        Stops = source.Stops,
        Replans = source.Replans,
        Conflicts = source.Conflicts,
        Status = source.Status,
        FailureReason = source.FailureReason,
        AlgorithmVersion = source.AlgorithmVersion,
        ParametersHash = source.ParametersHash,
        CreatedAt = source.CreatedAt,
        CompletedAt = source.CompletedAt,
    };

    private static TelemetrySegmentRecord CopyOf(TelemetrySegmentRecord source) => new()
    {
        Id = source.Id,
        OrderId = source.OrderId,
        RobotId = source.RobotId,
        Sequence = source.Sequence,
        FirstNodeSequenceId = source.FirstNodeSequenceId,
        LastNodeSequenceId = source.LastNodeSequenceId,
        PlannedStart = source.PlannedStart,
        PlannedEnd = source.PlannedEnd,
        ActualStart = source.ActualStart,
        ActualEnd = source.ActualEnd,
        WaitSeconds = source.WaitSeconds,
        ResourceCount = source.ResourceCount,
        Status = source.Status,
        Reason = source.Reason,
    };

    private static string? Shorten(string? text, int length) =>
        text is null || text.Length <= length ? text : text[..length];

    /// <summary>Читает участки заказа; ошибка источника не мешает записи заказа.</summary>
    /// <param name="orderId">Заказ.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участки заказа либо <c>null</c>, если источник не подключен или не ответил.</returns>
    private async Task<IReadOnlyList<RouteSegmentEntry>?> LoadSegmentsAsync(string orderId, CancellationToken ct)
    {
        if (_segments is null)
        {
            return null;
        }

        try
        {
            return await _segments.GetByOrderAsync(orderId, ct).ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            Skip("фактические метки участков", orderId, exception);
            return null;
        }
    }

    /// <summary>Участок с тем же номером в заказе.</summary>
    private static RouteSegmentEntry? FindSegment(
        IReadOnlyList<RouteSegmentEntry>? segments,
        int sequence)
    {
        if (segments is null)
        {
            return null;
        }

        foreach (var segment in segments)
        {
            if (segment.Sequence == sequence)
            {
                return segment;
            }
        }

        return null;
    }

    /// <summary>Есть ли участок с таким номером в плановом комплекте в памяти.</summary>
    private static bool HasSequence(
        List<(int Sequence, Guid Id, TelemetrySegmentRecord Record)> segments,
        int sequence)
    {
        foreach (var segment in segments)
        {
            if (segment.Sequence == sequence)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Строка участка по данным <c>vrt_RouteSegment</c>, когда планового комплекта в памяти нет:
    /// заказ создан до рестарта сервиса или телеметрия была выключена. Заполняются заказ, участок,
    /// границы узлов, известное плановое время, фактические метки и статус. Планового окончания
    /// и числа ресурсов участка в <c>vrt_RouteSegment</c> нет: плановое окончание равно плановому
    /// началу, плановое ожидание нулевое. Ключ строки выводится из <c>OrderId</c> и номера
    /// участка, поэтому повторное завершение обновляет ту же строку.
    /// </summary>
    /// <param name="actual">Участок из <c>vrt_RouteSegment</c>.</param>
    /// <param name="reason">Причина завершения заказа.</param>
    /// <returns>Строка <c>vrt_TelemetrySegment</c>.</returns>
    private static TelemetrySegmentRecord SegmentRecordOf(RouteSegmentEntry actual, string? reason) => new()
    {
        Id = SegmentRowId(actual.OrderId, actual.Sequence),
        OrderId = actual.OrderId,
        RobotId = actual.RobotId,
        Sequence = actual.Sequence,
        FirstNodeSequenceId = actual.FirstNodeSequenceId,
        LastNodeSequenceId = actual.LastNodeSequenceId,
        PlannedStart = actual.PlannedAt,
        PlannedEnd = actual.PlannedAt,
        ActualStart = actual.StartedAt,
        ActualEnd = actual.CompletedAt,
        WaitSeconds = 0,
        ResourceCount = 0,
        Status = actual.Status.ToString(),
        Reason = reason,
    };

    /// <summary>
    /// Ожидание участка: разница между плановым и фактическим концом. Пока фактического конца
    /// нет, остается плановое ожидание участка.
    /// </summary>
    /// <param name="planned">Строка участка, заведенная при создании заказа.</param>
    /// <param name="actual">Участок из <c>vrt_RouteSegment</c>.</param>
    /// <returns>Ожидание участка, секунды.</returns>
    private static double SegmentWaitSeconds(TelemetrySegmentRecord planned, RouteSegmentEntry actual) =>
        actual.CompletedAt is { } completedAt
            ? Math.Max(0, (completedAt - planned.PlannedEnd).TotalSeconds)
            : planned.WaitSeconds;


    private void Skip(string what, string orderId, Exception exception) =>
        _logger?.LogWarning(
            exception,
            "Телеметрия: {What} заказа {OrderId} не записаны, поток заказа продолжается",
            what,
            orderId);

    /// <summary>Плановые показатели заказа, участки и накопленные фактические величины.</summary>
    private sealed class OrderState
    {
        public OrderState(TelemetryOrderRecord order, List<(int Sequence, Guid Id, TelemetrySegmentRecord Record)> segments)
        {
            Order = order;
            Segments = segments;
        }

        public TelemetryOrderRecord Order { get; }

        public List<(int Sequence, Guid Id, TelemetrySegmentRecord Record)> Segments { get; }

        public double WaitingSeconds { get; set; }

        public double DistanceMeters { get; set; }

        public int Stops { get; set; }

        public int Conflicts { get; set; }

        public DateTimeOffset? LastObservedAt { get; set; }

        public bool LastDriving { get; set; }

        public double LastPositionX { get; set; }

        public double LastPositionY { get; set; }
    }
}
