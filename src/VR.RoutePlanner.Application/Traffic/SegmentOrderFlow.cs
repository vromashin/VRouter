using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Положение робота относительно выданных участков заказа: какой участок выдается следующим
/// и на сколько процентов пройден предыдущий. Порядок участков задан
/// <see cref="RouteSegmentEntry.Sequence"/>, границы - номерами узлов плана.
/// </summary>
public static class RouteSegmentProgress
{
    /// <summary>
    /// Следующий участок к выдаче: первый участок в статусе <c>PLANNED</c> по порядку.
    /// Начатый и зарезервированный участки выдавать повторно не нужно.
    /// </summary>
    /// <param name="segments">Участки заказа.</param>
    /// <returns>Участок к выдаче либо <c>null</c>, если все участки выданы.</returns>
    public static RouteSegmentEntry? NextToIssue(IReadOnlyList<RouteSegmentEntry> segments)
    {
        ArgumentNullException.ThrowIfNull(segments);

        return Ordered(segments).FirstOrDefault(segment => segment.Status == RouteSegmentStatus.Planned);
    }

    /// <summary>
    /// Участок перед указанным: по нему считается пройденный процент, потому что продолжение
    /// выдается, когда робот прошел предыдущий участок.
    /// </summary>
    /// <param name="segments">Участки заказа.</param>
    /// <param name="next">Участок, который выдается.</param>
    /// <returns>Предыдущий участок либо <c>null</c>, если указанный первый.</returns>
    public static RouteSegmentEntry? Previous(
        IReadOnlyList<RouteSegmentEntry> segments,
        RouteSegmentEntry next)
    {
        ArgumentNullException.ThrowIfNull(segments);
        ArgumentNullException.ThrowIfNull(next);

        return Ordered(segments).LastOrDefault(segment => segment.Sequence < next.Sequence);
    }

    /// <summary>
    /// Пройдено ли участком не меньше <paramref name="percent"/> процентов.
    /// </summary>
    /// <param name="segment">Участок, который робот проходит.</param>
    /// <param name="reachedNodeSequenceId">Номер последнего достигнутого узла плана.</param>
    /// <param name="percent">Порог из <c>Routing:Segments:ExtendAtPercent</c>.</param>
    /// <returns><c>true</c>, если порог пройден.</returns>
    public static bool IsPassedPercent(
        RouteSegmentEntry segment,
        int reachedNodeSequenceId,
        int percent)
    {
        ArgumentNullException.ThrowIfNull(segment);

        var span = segment.LastNodeSequenceId - segment.FirstNodeSequenceId;
        if (span <= 0)
        {
            return reachedNodeSequenceId >= segment.LastNodeSequenceId;
        }

        var passed = (double)(reachedNodeSequenceId - segment.FirstNodeSequenceId) / span * 100;
        return passed >= percent;
    }

    /// <summary>Участки в порядке выдачи.</summary>
    private static IReadOnlyList<RouteSegmentEntry> Ordered(IReadOnlyList<RouteSegmentEntry> segments) =>
        segments.OrderBy(segment => segment.Sequence).ToList();
}

/// <summary>
/// Ведение участков заказа в <c>vrt_RouteSegment</c>: построение (<c>PLANNED</c>),
/// резерв (<c>RESERVED</c>), начало движения (<c>IN_PROGRESS</c>), проход последнего узла
/// (<c>COMPLETED</c>) и освобождение (<c>RELEASED</c>). Строки ведет <see cref="SegmentManager"/>,
/// класс добавляет к нему привязку к заказу и статусы по сообщениям <c>state</c>.
/// </summary>
public sealed class SegmentOrderFlow
{
    private readonly SegmentManager _manager;
    private readonly IRouteSegmentRepository _repository;
    private readonly IOptions<SegmentOptions> _options;
    private readonly ILogger<SegmentOrderFlow>? _logger;

    /// <summary>
    /// Создает ведение участков заказа.
    /// </summary>
    /// <param name="manager">Жизненный цикл участка.</param>
    /// <param name="repository">Хранилище <c>vrt_RouteSegment</c>.</param>
    /// <param name="options">Параметры <c>Routing:Segments</c>.</param>
    /// <param name="logger">Журнал; необязателен, чтобы класс собирался в тестах без логгера.</param>
    public SegmentOrderFlow(
        SegmentManager manager,
        IRouteSegmentRepository repository,
        IOptions<SegmentOptions> options,
        ILogger<SegmentOrderFlow>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(options);

        _manager = manager;
        _repository = repository;
        _options = options;
        _logger = logger;
    }

    /// <summary>Участки включены: движение выдается участками по горизонту.</summary>
    public bool IsEnabled => _options.Value.Enabled;

    /// <summary>Порог прохождения участка, после которого выдается следующий.</summary>
    public int ExtendAtPercent => _options.Value.ExtendAtPercent;

    /// <summary>
    /// Создает строки участков заказа в статусе <c>PLANNED</c>.
    /// </summary>
    /// <param name="drafts">Границы участков и ключи выдачи.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участки в порядке выдачи; повторный вызов возвращает уже созданные.</returns>
    public async Task<IReadOnlyList<RouteSegmentEntry>> CreateAsync(
        IReadOnlyList<RouteSegmentDraft> drafts,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(drafts);

        var created = new List<RouteSegmentEntry>(drafts.Count);
        foreach (var draft in drafts)
        {
            created.Add(await _manager.CreateAsync(draft, ct).ConfigureAwait(false));
        }

        return created;
    }

    /// <summary>
    /// Участки заказа из хранилища.
    /// </summary>
    /// <param name="orderId">Заказ.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участки заказа в порядке выдачи; пустой список, если их нет.</returns>
    public Task<IReadOnlyList<RouteSegmentEntry>> GetAsync(string orderId, CancellationToken ct) =>
        _repository.GetByOrderAsync(orderId, ct);

    /// <summary>
    /// Помечает участок зарезервированным после успешного резерва его ресурсов.
    /// </summary>
    /// <param name="segment">Участок.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участок в статусе <c>RESERVED</c>.</returns>
    public Task<RouteSegmentEntry> ReserveAsync(RouteSegmentEntry segment, CancellationToken ct) =>
        _manager.MarkReservedAsync(segment, ct);

    /// <summary>
    /// Помечает участок проваленным: резерв его ресурсов не выдан, участок не выдается роботу.
    /// <c>PLANNED</c> на отказе резерва не остается: иначе участок висит без выдачи и следующий
    /// участок заказа не создается. Повторная выдача создает участок со своим номером и ключом.
    /// </summary>
    /// <param name="segment">Участок, чей резерв не выдан.</param>
    /// <param name="reason">Причина провала для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участок в статусе <c>FAILED</c>.</returns>
    public Task<RouteSegmentEntry> FailAsync(RouteSegmentEntry segment, string reason, CancellationToken ct) =>
        _manager.FailAsync(segment, reason, ct);

    /// <summary>
    /// Ведет статусы участков по достигнутому узлу плана: первый пройденный узел участка
    /// переводит его в <c>IN_PROGRESS</c>, последний - в <c>COMPLETED</c>.
    /// </summary>
    /// <param name="segments">Участки заказа.</param>
    /// <param name="reachedNodeSequenceId">Номер последнего достигнутого узла плана.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участки после обновления статусов.</returns>
    public async Task<IReadOnlyList<RouteSegmentEntry>> TrackAsync(
        IReadOnlyList<RouteSegmentEntry> segments,
        int reachedNodeSequenceId,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(segments);

        var result = new List<RouteSegmentEntry>(segments.Count);
        foreach (var segment in segments.OrderBy(item => item.Sequence))
        {
            var updated = segment;

            if (updated.Status == RouteSegmentStatus.Reserved
                && reachedNodeSequenceId > updated.FirstNodeSequenceId)
            {
                updated = await _manager.MarkInProgressAsync(updated, ct).ConfigureAwait(false);
            }

            if (updated.Status == RouteSegmentStatus.InProgress
                && reachedNodeSequenceId >= updated.LastNodeSequenceId)
            {
                updated = await _manager.MarkCompletedAsync(updated, ct).ConfigureAwait(false);
            }

            result.Add(updated);
        }

        return result;
    }

    /// <summary>
    /// Освобождает участки заказа: при отмене, смене плеча и завершении заказа. Резервы участков
    /// снимает диспетчер трафика по тому же заказу: связь участка и резервов идет по
    /// <c>OrderId</c>, потому что отдельной колонки участка в <c>vrt_Reservation</c> нет.
    /// </summary>
    /// <param name="orderId">Заказ.</param>
    /// <param name="reason">Причина освобождения для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Сколько участков освобождено.</returns>
    public async Task<int> ReleaseAsync(string orderId, string reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        var segments = await _repository.GetByOrderAsync(orderId, ct).ConfigureAwait(false);
        var released = 0;

        foreach (var segment in segments)
        {
            if (RouteSegmentTransitions.IsTerminal(segment.Status))
            {
                continue;
            }

            try
            {
                // Начатый участок нельзя освободить до начала движения (автомат статусов):
                // он отменяется вместе с заказом, чтобы не остался в движении.
                if (segment.Status == RouteSegmentStatus.InProgress)
                {
                    await _manager.CancelAsync(segment, reason, ct).ConfigureAwait(false);
                }
                else
                {
                    await _manager.ReleaseAsync(segment, reason, ct).ConfigureAwait(false);
                }

                released++;
            }
            catch (InvalidOperationException error)
            {
                _logger?.LogWarning(
                    "Участок {Id} заказа {OrderId}: освобождение не выполнено, причина: {Error}",
                    segment.Id,
                    orderId,
                    error.Message);
            }
        }

        if (released > 0)
        {
            _logger?.LogInformation(
                "Заказ {OrderId}: освобождено участков {Count}, причина: {Reason}",
                orderId,
                released,
                reason);
        }

        return released;
    }

    /// <summary>
    /// Закрывает участки завершенного заказа: выданные роботу участки (<c>RESERVED</c>,
    /// <c>IN_PROGRESS</c>, а также опубликованные до последнего выданного узла) получают
    /// <c>COMPLETED</c>, невыданные (<c>PLANNED</c>) освобождаются.
    /// Заказ закрывается как <c>Completed</c> только после прохода цели, поэтому выданный участок
    /// пройден: номер последнего узла из <c>state</c> к этому моменту может быть пустым или меньше
    /// границы участка (стенд: TSK:1H699C6F, участки 0..12 и 12..42 остались <c>RELEASED</c>
    /// без <c>StartedAt</c>/<c>CompletedAt</c>). <c>RELEASED</c> остается только невыданному
    /// участку, отмена заказа по-прежнему освобождает участки через <see cref="ReleaseAsync"/>.
    /// </summary>
    /// <param name="orderId">Заказ.</param>
    /// <param name="reason">Причина закрытия для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <param name="reachedNodeSequenceId">
    /// Номер последнего пройденного узла плана. Подтверждает проход участка, если он есть;
    /// при пустом или отставшем номере выданный участок все равно считается пройденным.
    /// </param>
    /// <param name="publishedThroughNodeSequenceId">
    /// Номер последнего опубликованного роботу узла заказа (<c>publishedThrough</c> при продлении).
    /// Участок, последний узел которого не позже этого номера, робот получил, даже если строка не
    /// успела пройти <c>RESERVED</c>/<c>IN_PROGRESS</c> (стенд: TSK:ZV8SWJAAZSNMNB5E8XHTQDA34G, участки 2 и 3
    /// остались <c>PLANNED</c> и ушли в <c>RELEASED</c> без фактических меток, хотя робот их проехал).
    /// </param>
    /// <returns>Сколько участков закрыто.</returns>
    public async Task<int> CompleteAsync(
        string orderId,
        string reason,
        CancellationToken ct,
        int? reachedNodeSequenceId = null,
        int? publishedThroughNodeSequenceId = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        var segments = await _repository.GetByOrderAsync(orderId, ct).ConfigureAwait(false);
        var closed = 0;

        foreach (var segment in segments.OrderBy(item => item.Sequence))
        {
            if (RouteSegmentTransitions.IsTerminal(segment.Status))
            {
                continue;
            }

            try
            {
                // Выданный участок был опубликован роботу: резерв выдается прямо перед публикацией.
                // Участок, созданный под продолжение и целиком попавший в опубликованный диапазон,
                // тоже считается выданным, даже если его строку не успели перевести в
                // RESERVED/IN_PROGRESS. Сравнивается последний узел участка: соседние участки делят
                // граничный узел (продолжение начинается с последнего узла предыдущего), поэтому
                // первый узел следующего участка уже равен publishedThrough, хотя сам участок
                // роботу не приходил.
                var issued = segment.Status is RouteSegmentStatus.Reserved or RouteSegmentStatus.InProgress
                    || (publishedThroughNodeSequenceId is { } publishedThrough
                        && segment.LastNodeSequenceId <= publishedThrough);

                // Пройденным считается выданный участок: завершенный заказ означает, что робот
                // проехал опубликованный план, а номер узла из state может отставать от границы
                // участка. Номер из state дополнительно подтверждает проход невыданного участка.
                var passed = issued
                    || (reachedNodeSequenceId is { } reached && reached >= segment.LastNodeSequenceId);

                // Пройденный участок завершается, а не освобождается: RELEASED с причиной
                // "Completed" терял факт проезда. RESERVED идет через IN_PROGRESS, потому что
                // перехода RESERVED -> COMPLETED в автомате нет. Началом движения берется время
                // публикации участка (последнее изменение строки - выдача резерва), завершением -
                // момент закрытия заказа. Опубликованный, но не переведенный участок проходит
                // ту же цепочку PLANNED -> RESERVED -> IN_PROGRESS -> COMPLETED.
                if (passed && segment.Status == RouteSegmentStatus.Planned)
                {
                    var reserved = await _manager.MarkReservedAsync(segment, ct).ConfigureAwait(false);
                    var started = await _manager
                        .MarkInProgressAsync(reserved, ct, segment.UpdatedAt)
                        .ConfigureAwait(false);
                    await _manager.MarkCompletedAsync(started, ct).ConfigureAwait(false);
                }
                else if (passed && segment.Status == RouteSegmentStatus.Reserved)
                {
                    var started = await _manager
                        .MarkInProgressAsync(segment, ct, segment.UpdatedAt)
                        .ConfigureAwait(false);
                    await _manager.MarkCompletedAsync(started, ct).ConfigureAwait(false);
                }
                else if (passed && segment.Status == RouteSegmentStatus.InProgress)
                {
                    await _manager.MarkCompletedAsync(segment, ct).ConfigureAwait(false);
                }
                else
                {
                    await _manager.ReleaseAsync(segment, reason, ct).ConfigureAwait(false);
                }

                closed++;
            }
            catch (InvalidOperationException error)
            {
                _logger?.LogWarning(
                    "Участок {Id} заказа {OrderId}: закрытие не выполнено, причина: {Error}",
                    segment.Id,
                    orderId,
                    error.Message);
            }
        }

        if (closed > 0)
        {
            _logger?.LogInformation(
                "Заказ {OrderId}: закрыто участков {Count}, причина: {Reason}",
                orderId,
                closed,
                reason);
        }

        return closed;
    }
}
