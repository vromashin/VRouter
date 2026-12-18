namespace VR.RoutePlanner.Application.Evacuation;

/// <summary>
/// Хранилище инцидентов эвакуации в таблице <c>vrt_EvacuationIncident</c>.
/// </summary>
public interface IEvacuationIncidentStore
{
    /// <summary>Загружает активные (не терминальные) инциденты карты.</summary>
    /// <param name="mapId">Карта.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Активные инциденты.</returns>
    Task<IReadOnlyList<EvacuationIncident>> LoadActiveAsync(string mapId, CancellationToken ct);

    /// <summary>Загружает заказы-эвакуации, ожидающие подтвержденного прибытия.</summary>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Инциденты в статусе <see cref="EvacuationIncidentStatuses.Ordered"/>.</returns>
    Task<IReadOnlyList<EvacuationIncident>> LoadAwaitingArrivalAsync(CancellationToken ct);

    /// <summary>Ищет инцидент по устойчивому ключу.</summary>
    /// <param name="incidentKey">Ключ инцидента.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Инцидент либо <c>null</c>.</returns>
    Task<EvacuationIncident?> FindAsync(string incidentKey, CancellationToken ct);

    /// <summary>Вставляет либо обновляет инцидент по ключу.</summary>
    /// <param name="incident">Инцидент.</param>
    /// <param name="ct">Токен отмены.</param>
    Task SaveAsync(EvacuationIncident incident, CancellationToken ct);
}

/// <summary>
/// Шлюз создания заказа-эвакуации (автопереезд без карантинного запрета).
/// </summary>
public interface IEvacuationOrderGateway
{
    /// <summary>Создает и публикует заказ на один узел.</summary>
    /// <param name="request">Параметры заказа.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Итог: заказ создан либо причина отказа.</returns>
    Task<EvacuationOrderOutcome> CreateAsync(EvacuationOrderRequest request, CancellationToken ct);
}

/// <summary>
/// Параметры заказа-эвакуации.
/// </summary>
/// <param name="MapId">Карта.</param>
/// <param name="RobotId">Серийный номер робота.</param>
/// <param name="TargetNodeId">Целевой узел <c>PARKING</c>.</param>
/// <param name="OrderId">Идентификатор заказа с префиксом <c>EVAC_</c>.</param>
/// <param name="FromNodeId">Исходный узел.</param>
public sealed record EvacuationOrderRequest(
    string MapId,
    string RobotId,
    string TargetNodeId,
    string OrderId,
    string FromNodeId);

/// <summary>
/// Итог создания заказа-эвакуации.
/// </summary>
/// <param name="Created">Заказ создан и опубликован.</param>
/// <param name="Reason">Код причины отказа.</param>
/// <param name="Detail">Подробность отказа.</param>
public sealed record EvacuationOrderOutcome(bool Created, string? Reason = null, string? Detail = null)
{
    /// <summary>Заказ создан.</summary>
    public static EvacuationOrderOutcome Ok() => new(true);

    /// <summary>Заказ отклонен.</summary>
    public static EvacuationOrderOutcome Failed(string reason, string? detail = null) => new(false, reason, detail);
}

/// <summary>
/// Признак груза на роботе для допуска к эвакуации (легаси-таблица <c>Agvs</c> только на чтение).
/// </summary>
public interface IEvacuationLoadReader
{
    /// <summary>Читает признаки груза по серийным номерам.</summary>
    /// <param name="now">Текущий момент.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Серийные номера роботов с грузом.</returns>
    Task<IReadOnlySet<string>> GetLoadedRobotsAsync(DateTimeOffset now, CancellationToken ct);
}

/// <summary>
/// Метрики эвакуации: циклы, кандидаты, заказы, паузы, эскалации, прибытия.
/// </summary>
public sealed class EvacuationMetrics
{
    private long _cycles;
    private long _candidates;
    private long _orders;
    private long _paused;
    private long _escalated;
    private long _arrived;
    private long _diagnostics;

    /// <summary>Снимок счетчиков.</summary>
    /// <returns>Накопленные значения.</returns>
    public EvacuationTickResult Snapshot() => new(
        (int)Interlocked.Read(ref _cycles),
        (int)Interlocked.Read(ref _candidates),
        (int)Interlocked.Read(ref _orders),
        (int)Interlocked.Read(ref _paused),
        (int)Interlocked.Read(ref _escalated),
        (int)Interlocked.Read(ref _arrived),
        (int)Interlocked.Read(ref _diagnostics));

    /// <summary>Учитывает итог тика.</summary>
    /// <param name="result">Итог тика.</param>
    public void Record(EvacuationTickResult result)
    {
        Interlocked.Add(ref _cycles, result.CyclesFound);
        Interlocked.Add(ref _candidates, result.CandidatesChecked);
        Interlocked.Add(ref _orders, result.OrdersCreated);
        Interlocked.Add(ref _paused, result.Paused);
        Interlocked.Add(ref _escalated, result.Escalated);
        Interlocked.Add(ref _arrived, result.Arrived);
        Interlocked.Add(ref _diagnostics, result.Diagnostics);
    }
}
