using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Domain.Traffic;
using VR.RoutePlanner.Infrastructure.Persistence;

namespace VR.RoutePlanner.Infrastructure.Traffic;

/// <summary>
/// Резервы в PostgreSQL: вставка окон одной транзакцией, конфликт ловится ограничением
/// <c>EX_vrt_Reservation_Resource_Time</c>, история пишется в той же транзакции.
/// </summary>
public sealed class ReservationEngine : IReservationEngine
{
    private const int HistoryReasonLength = 128;

    private readonly IDbContextFactory<RoutePlannerDbContext> _contextFactory;
    private readonly IOptions<ReservationOptions> _options;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<ReservationEngine> _logger;
    private readonly TrafficOptions _traffic;
    private readonly INarrowCorridorCatalog? _corridors;

    /// <summary>Время последнего предупреждения о ребре без позиции в плане: ключ «заказ:ресурс».</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _unknownEdgeWarnings = new(StringComparer.Ordinal);

    /// <summary>Интервал ограничения частоты предупреждений о ребре без позиции в плане.</summary>
    private static readonly TimeSpan UnknownEdgeWarningInterval = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Создает движок резервов.
    /// </summary>
    /// <param name="contextFactory">Фабрика контекстов базы <c>rms</c>.</param>
    /// <param name="options">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="timeProvider">Источник времени.</param>
    /// <param name="logger">Логгер.</param>
    /// <param name="traffic">Параметры <c>Routing:Traffic</c>; необязателен для тестов.</param>
    /// <param name="corridors">Каталог групп узких коридоров; необязателен для тестов.</param>
    public ReservationEngine(
        IDbContextFactory<RoutePlannerDbContext> contextFactory,
        IOptions<ReservationOptions> options,
        TimeProvider timeProvider,
        ILogger<ReservationEngine> logger,
        IOptions<TrafficOptions>? traffic = null,
        INarrowCorridorCatalog? corridors = null)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _contextFactory = contextFactory;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
        _traffic = traffic?.Value ?? new TrafficOptions();
        _corridors = corridors;
    }

    /// <inheritdoc />
    public async Task<ReservationResult> TryReserveAsync(ReservationRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RobotId);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.OrderId);

        if (request.Windows.Count == 0)
        {
            return ReservationResult.Reserved();
        }

        // Окно синтетического ресурса узкого коридора добавляется в ту же транзакцию,
        // что и окна ребер/узлов группы. Стоянка HOLD коридор не захватывает.
        var expanded = request.OrderId.StartsWith(TrafficHold.OrderIdPrefix, StringComparison.Ordinal)
            ? request.Windows
            : NarrowCorridorWindows.Expand(
                request.MapVersionId,
                request.Windows,
                _corridors,
                _traffic.CorridorMarginSeconds);

        // Порядок вставки один для всех процессов: ресурсы по возрастанию идентификатора.
        var windows = ReservationWindows.Sort(expanded);
        var options = _options.Value;
        var attempts = options.DeadlockRetryCount > 0 ? options.DeadlockRetryCount : 1;

        for (var attempt = 1; ; attempt++)
        {
            var outcome = await TryReserveOnceAsync(request, windows, ct).ConfigureAwait(false);

            if (outcome.Kind == ReservationAttemptKind.Reserved)
            {
                return ReservationResult.Reserved();
            }

            if (outcome.Kind == ReservationAttemptKind.Blocked)
            {
                return outcome.Result!;
            }

            // Deadlock: транзакция откачена сервером, ресурс мог освободиться. Повторяем
            // с нарастающей паузой, а исчерпав попытки - отдаем конфликт как при 23P01.
            if (attempt >= attempts)
            {
                return await BlockedByDeadlockAsync(request, windows, attempt, ct).ConfigureAwait(false);
            }

            var delay = TimeSpan.FromMilliseconds((double)options.DeadlockRetryDelayMs * attempt);
            _logger.LogWarning(
                "Резерв роботу {RobotId} по заказу {OrderId} прерван взаимной блокировкой, попытка {Attempt} "
                + "из {Attempts}, повтор через {DelayMs} мс.",
                request.RobotId,
                request.OrderId,
                attempt,
                attempts,
                delay.TotalMilliseconds);

            if (delay > TimeSpan.Zero)
            {
                await Task.Delay(delay, _timeProvider, ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Одна попытка вставки окон одной транзакцией.
    /// </summary>
    /// <returns>Итог попытки; <see cref="ReservationAttemptKind.Deadlocked"/> требует повтора.</returns>
    /// <exception cref="DbUpdateException">Нарушено ограничение расписания, а владельца найти не удалось.</exception>
    private async Task<ReservationAttempt> TryReserveOnceAsync(
        ReservationRequest request,
        IReadOnlyList<ReservationWindow> windows,
        CancellationToken ct)
    {
        var now = _timeProvider.GetUtcNow();

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        await using var transaction = await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        // Все окна проверяются в транзакции: строки ресурса и его соседей по матрице конфликтов
        // блокируются, чтобы два процесса не выдали встречные окна, проезд через занятое
        // пересечение или стоянку внутри зоны разворота одновременно.
        var guarded = windows.ToList();

        if (guarded.Count > 0)
        {
            // Соседи известны до блокировки: матрица vrt_TrafficConflict меняется только при
            // построении карты, а не во время выдачи резервов.
            var related = await FindRelatedResourcesAsync(context, guarded, ct).ConfigureAwait(false);
            await LockResourcesAsync(context, related, ct).ConfigureAwait(false);

            // Стоянка робота на узле снимается перед выдачей резервов: иначе ограничение базы
            // (ресурс + время) увидит свой же резерв HOLD и откажет роботу в его же узле.
            await ReleaseHoldsAsync(context, request.RobotId, now, ct).ConfigureAwait(false);

            var conflict = await FindRuleConflictAsync(context, request, guarded, ct).ConfigureAwait(false);
            if (conflict is not null)
            {
                context.ChangeTracker.Clear();
                await RollbackQuietlyAsync(transaction, ct).ConfigureAwait(false);
                LogBlocked(request, conflict.Owner);

                return new ReservationAttempt(
                    ReservationAttemptKind.Blocked,
                    ReservationResult.Blocked(
                        conflict.Owner.ResourceId,
                        conflict.Owner.RobotId,
                        conflict.Owner.OrderId,
                        conflict.Owner.StartTime,
                        conflict.Owner.EndTime,
                        conflict.IsCorridor ? ReservationResult.ReasonCorridorQueue : null));
            }
        }

        // Новый расчет заказа заменяет прежние резервы этого же заказа: горизонт продолжения
        // может снова включать уже зарезервированные узлы и ребра. Если не снять их в этой же
        // транзакции, ограничение базы (ресурс + время) отвергнет вставку своего же резерва.
        if (!request.OrderId.StartsWith(TrafficHold.OrderIdPrefix, StringComparison.Ordinal))
        {
            await ReleaseOrderReservationsAsync(context, request.RobotId, request.OrderId, now, ct)
                .ConfigureAwait(false);
        }

        // Физически занятый роботом ресурс (Occupied) не снимается: новый расчет не может
        // заменить его будущим Reserved. Пересекающуюся часть окна не вставляем, иначе
        // ограничение базы отвергнет свой же резерв; остаток после занятого интервала сохраняем.
        var occupiedOwn = await context.Reservations
            .AsNoTracking()
            .Where(row => row.RobotId == request.RobotId
                && row.OrderId == request.OrderId
                && row.Status == (short)ReservationStatus.Occupied)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        var insertable = new List<ReservationWindow>(windows.Count);
        foreach (var window in windows)
        {
            var start = window.StartTime;
            var end = window.EndTime;
            foreach (var occupied in occupiedOwn.Where(row => row.ResourceId == window.ResourceId))
            {
                if (occupied.EndTime <= start || occupied.StartTime >= end)
                {
                    continue;
                }

                if (occupied.StartTime <= start)
                {
                    start = occupied.EndTime;
                }
                else
                {
                    end = occupied.StartTime;
                }
            }

            if (start < end)
            {
                insertable.Add(window with { StartTime = start, EndTime = end });
            }
        }

        var records = new List<ReservationRecord>(insertable.Count);
        foreach (var window in insertable)
        {
            var record = new ReservationRecord
            {
                Id = Guid.NewGuid(),
                RobotId = request.RobotId,
                OrderId = request.OrderId,
                MapVersionId = request.MapVersionId,
                ResourceId = window.ResourceId,
                StartTime = window.StartTime,
                EndTime = window.EndTime,
                Direction = window.Direction,
                Kind = (short)window.Kind,
                Status = (short)ReservationStatus.Reserved,
                CreatedAt = now,
                UpdatedAt = now,
            };

            records.Add(record);
            context.Reservations.Add(record);
        }

        try
        {
            await context.SaveChangesAsync(ct).ConfigureAwait(false);

            if (_options.Value.HistoryEnabled)
            {
                foreach (var record in records)
                {
                    AppendHistory(context, record, null, record.Status, ReservationReasons.Reserved, now);
                }

                await context.SaveChangesAsync(ct).ConfigureAwait(false);
            }

            await transaction.CommitAsync(ct).ConfigureAwait(false);
            return new ReservationAttempt(ReservationAttemptKind.Reserved, null);
        }
        catch (DbUpdateException exception) when (ReservationConflictDetector.IsScheduleConflict(exception))
        {
            // Транзакция уже прервана ограничением: откат и чтение владельца отдельным контекстом.
            context.ChangeTracker.Clear();
            await RollbackQuietlyAsync(transaction, ct).ConfigureAwait(false);

            var conflict = await FindConflictAsync(request, windows, ct).ConfigureAwait(false);
            if (conflict is null)
            {
                throw;
            }

            LogBlocked(request, conflict);

            var blocked = ReservationResult.Blocked(
                conflict.ResourceId,
                conflict.RobotId,
                conflict.OrderId,
                conflict.StartTime,
                conflict.EndTime);

            return new ReservationAttempt(ReservationAttemptKind.Blocked, blocked);
        }
        catch (Exception exception) when (ReservationConflictDetector.IsRetryableConflict(exception))
        {
            // Взаимная блокировка или сбой сериализации: сервер уже откатил транзакцию,
            // повторяет вызывающий цикл.
            context.ChangeTracker.Clear();
            await RollbackQuietlyAsync(transaction, ct).ConfigureAwait(false);
            return new ReservationAttempt(ReservationAttemptKind.Deadlocked, null);
        }
    }

    /// <summary>
    /// Берет транзакционные advisory-блокировки по ресурсам до конца транзакции: правила вида
    /// ресурса проверяются на одном снимке у всех процессов. Порядок блокировки - по возрастанию
    /// идентификатора, чтобы процессы не вставали во встречную блокировку.
    ///
    /// Блокировка именно advisory, а не <c>SELECT ... FOR UPDATE</c> по строке ресурса: строка
    /// может отсутствовать в <c>vrt_TrafficResource</c> (новый ресурс, ручной тест), и тогда
    /// построчная блокировка молча ничего не блокирует. SQLite блокировок строк не имеет, там
    /// проверка идет без них.
    /// </summary>
    /// <param name="context">Контекст транзакции выдачи.</param>
    /// <param name="resourceIds">Ресурсы запроса вместе с соседями по матрице конфликтов.</param>
    /// <param name="ct">Токен отмены.</param>
    private static async Task LockResourcesAsync(
        RoutePlannerDbContext context,
        IReadOnlyList<Guid> resourceIds,
        CancellationToken ct)
    {
        if (context.Database.ProviderName?.Contains("Npgsql", StringComparison.Ordinal) != true)
        {
            return;
        }

        var ids = resourceIds
            .Distinct()
            .OrderBy(id => id)
            .ToList();

        foreach (var id in ids)
        {
            await context.Database
                .ExecuteSqlAsync(
                    $"SELECT pg_advisory_xact_lock(hashtextextended('vrt-reservation:' || {id}::text, 0))",
                    ct)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Ресурсы, которые надо заблокировать перед проверкой правил: сами окна плюс их соседи
    /// из <c>vrt_TrafficConflict</c>. Без соседей проверка «занят ли соседний ресурс» видит
    /// только зафиксированные окна и пропускает одновременную выдачу через пересечение (TOCTOU).
    /// </summary>
    /// <param name="context">Контекст транзакции выдачи.</param>
    /// <param name="windows">Направленные и параллельные окна запроса.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Идентификаторы ресурсов в произвольном порядке.</returns>
    private static async Task<IReadOnlyList<Guid>> FindRelatedResourcesAsync(
        RoutePlannerDbContext context,
        IReadOnlyList<ReservationWindow> windows,
        CancellationToken ct)
    {
        var resourceIds = windows
            .Select(window => window.ResourceId)
            .Distinct()
            .ToList();

        var conflicts = await context.TrafficConflicts
            .AsNoTracking()
            .Where(row => resourceIds.Contains(row.FirstResourceId)
                || resourceIds.Contains(row.SecondResourceId))
            .Select(row => new { row.FirstResourceId, row.SecondResourceId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var related = new List<Guid>(resourceIds);
        foreach (var conflict in conflicts)
        {
            related.Add(conflict.FirstResourceId);
            related.Add(conflict.SecondResourceId);
        }

        return related;
    }

    /// <summary>
    /// Активный резерв, мешающий хотя бы одному окну по правилам вида ресурса:
    /// встречное направление, занятая вместимость или занятый конфликтующий ресурс.
    /// </summary>
    private async Task<RuleConflict?> FindRuleConflictAsync(
        RoutePlannerDbContext context,
        ReservationRequest request,
        IReadOnlyList<ReservationWindow> windows,
        CancellationToken ct)
    {
        var resourceIds = windows.Select(window => window.ResourceId).Distinct().ToList();

        var conflicts = await context.TrafficConflicts
            .AsNoTracking()
            .Where(row => resourceIds.Contains(row.FirstResourceId)
                || resourceIds.Contains(row.SecondResourceId))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Матрица добавляет к проверке соседние ресурсы: их резервы тоже мешают проезду.
        var related = new HashSet<Guid>(resourceIds);
        foreach (var conflict in conflicts)
        {
            related.Add(conflict.FirstResourceId);
            related.Add(conflict.SecondResourceId);
        }

        var ids = related.ToList();

        // Сравнение интервалов идет в памяти: SQLite не транслирует DateTimeOffset.
        var active = await context.Reservations
            .AsNoTracking()
            .Where(row => ids.Contains(row.ResourceId)
                && (row.Status == (short)ReservationStatus.Reserved
                    || row.Status == (short)ReservationStatus.Occupied))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Диагностика выдачи: сколько активных резервов видит проверка и по каким ресурсам.
        // Нужна, чтобы понять, почему занятый коридор не блокирует второй запрос.
        _logger.LogInformation(
            "Робот {Robot}: проверка правил, окон {Windows}, активных резервов к проверке {Active}, чужих {Foreign}",
            request.RobotId,
            windows.Count,
            active.Count,
            active.Count(row => !string.Equals(row.RobotId, request.RobotId, StringComparison.Ordinal)));

        // Окна коридора проверяются первыми: отказ должен вернуть владельца активного окна
        // ресурса коридора и причину corridor-queue, даже если раньше в списке стоит ребро.
        foreach (var window in windows.OrderBy(item => item.Kind == TrafficResourceKind.NARROW_CORRIDOR ? 0 : 1))
        {
            var owner = ReservationRules.Evaluate(window, active, conflicts, request.RobotId, request.OrderId);
            if (owner is not null)
            {
                return new RuleConflict(owner, IsCorridorConflict(request, window, windows));
            }
        }

        return null;
    }

    private bool IsCorridorConflict(
        ReservationRequest request,
        ReservationWindow window,
        IReadOnlyList<ReservationWindow> windows)
    {
        if (window.Kind == TrafficResourceKind.NARROW_CORRIDOR)
        {
            return true;
        }

        if (_corridors is null)
        {
            return false;
        }

        var group = _corridors.FindByMember(request.MapVersionId, window.ResourceId);
        return group is not null
            && windows.Any(item =>
                item.Kind == TrafficResourceKind.NARROW_CORRIDOR
                && item.ResourceId == group.ResourceId);
    }

    private sealed record RuleConflict(ReservationRecord Owner, bool IsCorridor);

    /// <summary>
    /// Итог отказа после исчерпания повторов: ресурс и владелец, как при нарушении ограничения.
    /// </summary>
    private async Task<ReservationResult> BlockedByDeadlockAsync(
        ReservationRequest request,
        IReadOnlyList<ReservationWindow> windows,
        int attempts,
        CancellationToken ct)
    {
        var conflict = await FindConflictAsync(request, windows, ct).ConfigureAwait(false);

        if (conflict is null)
        {
            var first = windows[0];

            _logger.LogWarning(
                "Резерв роботу {RobotId} по заказу {OrderId} не выдан: взаимная блокировка повторилась "
                + "{Attempts} раз, свободного владельца на ресурсе {ResourceId} нет.",
                request.RobotId,
                request.OrderId,
                attempts,
                first.ResourceId);

            return ReservationResult.Blocked(
                first.ResourceId,
                null,
                null,
                first.StartTime,
                first.EndTime,
                ReservationResult.ReasonDeadlock);
        }

        LogBlocked(request, conflict);

        return ReservationResult.Blocked(
            conflict.ResourceId,
            conflict.RobotId,
            conflict.OrderId,
            conflict.StartTime,
            conflict.EndTime,
            ReservationResult.ReasonDeadlock);
    }

    private void LogBlocked(ReservationRequest request, ReservationRecord conflict)
    {
        _logger.LogWarning(
            "Резерв роботу {RobotId} по заказу {OrderId} заблокирован: ресурс {ResourceId} занят роботом "
            + "{OwnerRobotId} по заказу {OwnerOrderId} с {StartTime:O} по {EndTime:O}.",
            request.RobotId,
            request.OrderId,
            conflict.ResourceId,
            conflict.RobotId,
            conflict.OrderId,
            conflict.StartTime,
            conflict.EndTime);
    }

    private static async Task RollbackQuietlyAsync(
        Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction transaction,
        CancellationToken ct)
    {
        try
        {
            await transaction.RollbackAsync(ct).ConfigureAwait(false);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Соединение уже закрыло транзакцию после ошибки сервера: откатывать нечего.
        }
    }

    /// <summary>Итог одной попытки резерва.</summary>
    private enum ReservationAttemptKind
    {
        /// <summary>Резервы выданы.</summary>
        Reserved,

        /// <summary>Конфликт расписания: ресурс занят другим владельцем.</summary>
        Blocked,

        /// <summary>Взаимная блокировка или сбой сериализации: нужен повтор.</summary>
        Deadlocked,
    }

    /// <summary>Результат одной попытки: код и готовый ответ для <c>Blocked</c>.</summary>
    /// <param name="Kind">Итог попытки.</param>
    /// <param name="Result">Ответ для <see cref="ReservationAttemptKind.Blocked"/>.</param>
    private readonly record struct ReservationAttempt(ReservationAttemptKind Kind, ReservationResult? Result);

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActiveReservation>> GetActiveAsync(
        ActiveReservationQuery query,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(query);

        if (!query.HasResources)
        {
            return [];
        }

        var ids = query.ResourceIds.ToList();

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Отбор по карте, ресурсам и статусу идет в SQL; сравнение времени - в памяти,
        // как в SweepExpiredAsync: SQLite не транслирует сравнение DateTimeOffset.
        var rows = await context.Reservations
            .AsNoTracking()
            .Where(row => row.MapVersionId == query.MapVersionId
                && ids.Contains(row.ResourceId)
                && (row.Status == (short)ReservationStatus.Reserved
                    || row.Status == (short)ReservationStatus.Occupied))
            .Select(row => new
            {
                row.ResourceId,
                row.RobotId,
                row.OrderId,
                row.Status,
                row.Kind,
                row.Direction,
                row.StartTime,
                row.EndTime,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Where(row => query.Overlaps(row.StartTime, row.EndTime))
            .Select(row => new ActiveReservation(
                row.ResourceId,
                row.RobotId,
                (ReservationStatus)row.Status,
                row.StartTime,
                row.EndTime,
                (TrafficResourceKind)row.Kind,
                Direction: row.Direction,
                OrderId: row.OrderId))
            .OrderBy(reservation => reservation.ResourceId)
            .ThenBy(reservation => reservation.StartTime)
            .ThenBy(reservation => reservation.RobotId, StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<ActiveReservation>> GetAllActiveAsync(CancellationToken ct)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var rows = await context.Reservations
            .AsNoTracking()
            .Where(row => row.Status == (short)ReservationStatus.Reserved
                || row.Status == (short)ReservationStatus.Occupied)
            .Select(row => new
            {
                row.ResourceId,
                row.RobotId,
                row.OrderId,
                row.Status,
                row.Kind,
                row.Direction,
                row.StartTime,
                row.EndTime,
            })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Select(row => new ActiveReservation(
                row.ResourceId,
                row.RobotId,
                (ReservationStatus)row.Status,
                row.StartTime,
                row.EndTime,
                (TrafficResourceKind)row.Kind,
                Direction: row.Direction,
                OrderId: row.OrderId))
            .OrderBy(reservation => reservation.RobotId, StringComparer.Ordinal)
            .ThenBy(reservation => reservation.ResourceId)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> GetActiveRobotIdsAsync(CancellationToken ct)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var robots = await context.Reservations
            .AsNoTracking()
            .Where(row => row.Status == (short)ReservationStatus.Reserved
                || row.Status == (short)ReservationStatus.Occupied)
            .Select(row => row.RobotId)
            .Distinct()
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return robots
            .Where(robot => !string.IsNullOrWhiteSpace(robot))
            .OrderBy(robot => robot, StringComparer.Ordinal)
            .ToList();
    }

    /// <inheritdoc />
    public async Task<int> MarkOccupiedAsync(string robotId, int lastNodeSequenceId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);

        var now = _timeProvider.GetUtcNow();

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var active = await LoadActiveAsync(context, robotId, ct).ConfigureAwait(false);
        if (active.Count == 0)
        {
            return 0;
        }

        var positions = await ResolvePositionsAsync(context, active, ct).ConfigureAwait(false);
        var items = active
            .Select(record => new ReservationProgressItem(
                record.Id,
                positions[record.Id].Position,
                record.StartTime,
                record.EndTime,
                positions[record.Id].IsEdge))
            .ToList();
        var edgeResourceIds = positions.Where(pair => pair.Value.IsEdge).Select(pair => pair.Key).ToHashSet();

        var decisions = ReservationProgress.Resolve(items, lastNodeSequenceId, now);
        if (decisions.Count == 0)
        {
            return 0;
        }

        var byId = active.ToDictionary(record => record.Id);

        await using var transaction = await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        foreach (var decision in decisions)
        {
            var record = byId[decision.ReservationId];
            if (edgeResourceIds.Contains(record.Id))
            {
                _logger.LogDebug(
                    "Решение по реберному резерву {ReservationId}, ресурс {ResourceId}: позиция {Position}, lastNodeSequenceId {LastNodeSequenceId}, статус {Status}",
                    record.Id,
                    record.ResourceId,
                    positions[record.Id].Position,
                    lastNodeSequenceId,
                    decision.Status);
            }

            var from = record.Status;
            record.Status = (short)decision.Status;
            record.UpdatedAt = now;
            AppendHistory(context, record, from, record.Status, decision.Reason, now);
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return decisions.Count;
    }

    /// <inheritdoc />
    public async Task<int> ReleaseAsync(string robotId, ReservationReleaseReason reason, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(robotId);

        var now = _timeProvider.GetUtcNow();

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var active = await LoadActiveAsync(context, robotId, ct).ConfigureAwait(false);
        if (active.Count == 0)
        {
            return 0;
        }

        var text = ReservationReasons.Describe(reason);

        await using var transaction = await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        foreach (var record in active)
        {
            var from = record.Status;
            record.Status = (short)ReservationStatus.Released;
            record.UpdatedAt = now;
            AppendHistory(context, record, from, record.Status, text, now);
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return active.Count;
    }

    /// <inheritdoc />
    public async Task<int> SweepExpiredAsync(DateTimeOffset now, CancellationToken ct)
    {
        var options = _options.Value;
        var reservedLimit = now - TimeSpan.FromSeconds(options.ReservedExpirySeconds);
        var occupiedLimit = now - TimeSpan.FromSeconds(options.OccupiedExpirySeconds);

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Время сравнивается в памяти: SQLite не транслирует сравнение DateTimeOffset, а строк
        // в этих статусах немного - активные резервы ограничены горизонтом и роботами.
        var active = await context.Reservations
            .Where(row =>
                row.Status == (short)ReservationStatus.Reserved
                || row.Status == (short)ReservationStatus.Occupied)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Истечение по времени применяется только к узловым резервам. Рёберный резерв
        // освобождается исключительно по факту проезда: робот может стоять в коридоре долго
        // (ожидание, затор), и снятие резерва по таймеру пускает туда встречного.
        var expired = active
            .Where(row => row.Kind == (short)TrafficResourceKind.EXCLUSIVE)
            .Where(row =>
                (row.Status == (short)ReservationStatus.Reserved && row.UpdatedAt <= reservedLimit)
                || (row.Status == (short)ReservationStatus.Occupied && row.UpdatedAt <= occupiedLimit))
            .ToList();

        // Окно ресурса коридора не истекает по времени: его снимает прогресс, отмена или
        // освобождение при терминальном статусе заказа. Заказ без строки в vrt_RobotOrder
        // считается мертвым, чтобы рестарт не оставил коридор занятым навсегда.
        var corridorRows = active
            .Where(row => row.Kind == (short)TrafficResourceKind.NARROW_CORRIDOR)
            .ToList();
        var deadCorridor = new List<ReservationRecord>();
        if (corridorRows.Count > 0)
        {
            var orderIds = corridorRows.Select(row => row.OrderId).Distinct(StringComparer.Ordinal).ToList();
            var orders = await context.RobotOrders
                .AsNoTracking()
                .Where(order => orderIds.Contains(order.OrderId))
                .Select(order => new { order.OrderId, order.Status })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var statusByOrder = orders
                .GroupBy(order => order.OrderId, StringComparer.Ordinal)
                .ToDictionary(group => group.Key, group => group.First().Status, StringComparer.Ordinal);

            deadCorridor = corridorRows
                .Where(row => !statusByOrder.TryGetValue(row.OrderId, out var status)
                    || !RobotOrderStatuses.IsActive(status))
                .ToList();
        }

        if (expired.Count == 0 && deadCorridor.Count == 0)
        {
            return 0;
        }

        await using var transaction = await context.Database.BeginTransactionAsync(ct).ConfigureAwait(false);

        foreach (var record in expired)
        {
            var from = record.Status;
            var updatedAt = record.UpdatedAt;

            record.Status = (short)ReservationStatus.Expired;
            record.UpdatedAt = now;
            AppendHistory(context, record, from, record.Status, ReservationReasons.Expired, now);

            _logger.LogWarning(
                "Резерв {ReservationId} робота {RobotId} на ресурсе {ResourceId} истёк: статус {FromStatus} "
                + "без подтверждения с {UpdatedAt:O}, требуется разбор.",
                record.Id,
                record.RobotId,
                record.ResourceId,
                from,
                updatedAt);
        }

        foreach (var record in deadCorridor)
        {
            var from = record.Status;

            record.Status = (short)ReservationStatus.Released;
            record.UpdatedAt = now;
            AppendHistory(context, record, from, record.Status, "заказ не активен, резерв коридора освобождён", now);

            _logger.LogWarning(
                "Резерв {ReservationId} робота {RobotId} на ресурсе коридора {ResourceId} освобожден: "
                + "заказ {OrderId} завершен или не найден.",
                record.Id,
                record.RobotId,
                record.ResourceId,
                record.OrderId);
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return expired.Count + deadCorridor.Count;
    }

    /// <summary>
    /// Снимает активные резервы заказа робота в текущей транзакции перед выдачей нового расчета.
    /// Откат транзакции вернет их, если новый резерв не удастся сохранить.
    /// </summary>
    /// <param name="context">Контекст транзакции.</param>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="orderId">Заказ, чей расчет обновляется.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="ct">Токен отмены.</param>
    private async Task ReleaseOrderReservationsAsync(
        RoutePlannerDbContext context,
        string robotId,
        string orderId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var own = await context.Reservations
            .Where(row => row.RobotId == robotId
                && row.Status == (short)ReservationStatus.Reserved
                && (row.OrderId == orderId || row.OrderId.StartsWith("HOLD:")))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (own.Count == 0)
        {
            return;
        }

        foreach (var record in own)
        {
            var from = record.Status;
            record.Status = (short)ReservationStatus.Released;
            record.UpdatedAt = now;
            AppendHistory(context, record, from, record.Status, "резерв заменен новым расчетом заказа", now);
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Снимает стоянку робота, чтобы свой же резерв не мешал выдать горизонт заказа:
    /// ограничение базы проверяет ресурс и время независимо от робота.
    /// </summary>
    /// <param name="context">Контекст транзакции.</param>
    /// <param name="robotId">Серийный номер робота.</param>
    /// <param name="now">Текущий момент.</param>
    /// <param name="ct">Токен отмены.</param>
    private async Task ReleaseHoldsAsync(
        RoutePlannerDbContext context,
        string robotId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var holds = await context.Reservations
            .Where(row => row.RobotId == robotId
                && row.OrderId.StartsWith(TrafficHold.OrderIdPrefix)
                && (row.Status == (short)ReservationStatus.Reserved
                    || row.Status == (short)ReservationStatus.Occupied))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (holds.Count == 0)
        {
            return;
        }

        foreach (var record in holds)
        {
            var from = record.Status;
            record.Status = (short)ReservationStatus.Released;
            record.UpdatedAt = now;
            AppendHistory(context, record, from, record.Status, "стоянка снята: робот получил заказ", now);
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<int> RefreshHoldsAsync(DateTimeOffset now, CancellationToken ct)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var holds = await context.Reservations
            .Where(row => row.OrderId.StartsWith(TrafficHold.OrderIdPrefix)
                && (row.Status == (short)ReservationStatus.Reserved
                    || row.Status == (short)ReservationStatus.Occupied))
            .ToListAsync(ct)
            .ConfigureAwait(false);

        if (holds.Count == 0)
        {
            return 0;
        }

        foreach (var record in holds)
        {
            record.UpdatedAt = now;
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        return holds.Count;
    }

    private static Task<List<ReservationRecord>> LoadActiveAsync(
        RoutePlannerDbContext context,
        string robotId,
        CancellationToken ct) =>
        context.Reservations
            .Where(row => row.RobotId == robotId
                && (row.Status == (short)ReservationStatus.Reserved
                    || row.Status == (short)ReservationStatus.Occupied))
            .ToListAsync(ct);

    private async Task<ReservationRecord?> FindConflictAsync(
        ReservationRequest request,
        IReadOnlyList<ReservationWindow> windows,
        CancellationToken ct)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        var candidates = await context.Reservations
            .AsNoTracking()
            .Where(row =>
                row.Status == (short)ReservationStatus.Reserved
                || row.Status == (short)ReservationStatus.Occupied)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        foreach (var requested in windows)
        {
            var found = candidates
                .Where(row => row.ResourceId == requested.ResourceId
                    && requested.Overlaps(row.StartTime, row.EndTime)
                    && !(row.RobotId == request.RobotId && row.OrderId == request.OrderId))
                .OrderBy(row => row.StartTime)
                .FirstOrDefault();

            if (found is not null)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>
    /// Порядок ресурса в плане заказа: номер узла из <c>vrt_RobotOrderNode</c> для ресурса-узла,
    /// иначе <c>Sequence</c> ребра из <c>vrt_TrafficResourceEdge</c>. <c>null</c>, если порядка нет.
    /// </summary>
    private async Task<Dictionary<Guid, (int? Position, bool IsEdge)>> ResolvePositionsAsync(
        RoutePlannerDbContext context,
        IReadOnlyList<ReservationRecord> active,
        CancellationToken ct)
    {
        var orderIds = active.Select(row => row.OrderId).Distinct(StringComparer.Ordinal).ToList();
        var resourceIds = active.Select(row => row.ResourceId).Distinct().ToList();

        var orderNodes = await context.RobotOrderNodes
            .AsNoTracking()
            .Where(node => orderIds.Contains(node.OrderId))
            .Select(node => new { node.OrderId, node.NodeId, node.SequenceId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var nodeIds = orderNodes.Select(node => node.NodeId).Distinct(StringComparer.Ordinal).ToList();

        var nodeLinks = await context.TrafficResourceNodes
            .AsNoTracking()
            .Where(link => resourceIds.Contains(link.TrafficResourceId))
            .Select(link => new { link.TrafficResourceId, link.NodeId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var edgeLinks = await context.TrafficResourceEdges
            .AsNoTracking()
            .Where(link => resourceIds.Contains(link.TrafficResourceId))
            .Select(link => new { link.TrafficResourceId, link.EdgeId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        // Узел плана заказа хранит строковый NodeId, а ресурс ссылается на Nodes.Id: мост - таблица Nodes.
        var graphNodes = await context.Nodes
            .AsNoTracking()
            .Where(node => nodeIds.Contains(node.NodeId))
            .Select(node => new { node.Id, node.NodeId })
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var nodePositions = (from orderNode in orderNodes
                             join graphNode in graphNodes on orderNode.NodeId equals graphNode.NodeId
                             join link in nodeLinks on graphNode.Id equals link.NodeId
                             select new { orderNode.OrderId, link.TrafficResourceId, orderNode.SequenceId })
            .GroupBy(row => (row.OrderId, row.TrafficResourceId))
            .ToDictionary(group => group.Key, group => group.Min(row => row.SequenceId));

        var positions = new Dictionary<Guid, (int? Position, bool IsEdge)>(active.Count);
        var edgeRecords = active.Where(record => !nodePositions.ContainsKey((record.OrderId, record.ResourceId))).ToList();
        if (edgeRecords.Count > 0)
        {
            // Ресурс коридора не имеет собственных связей с ребрами: его позиция считается
            // по ребрам группы. Освобождение идет после выхода из группы (максимальный номер ребра).
            var corridorMembers = new Dictionary<Guid, IReadOnlySet<Guid>>();
            foreach (var record in edgeRecords.Where(record =>
                record.Kind == (short)TrafficResourceKind.NARROW_CORRIDOR))
            {
                var group = _corridors?.FindByResource(record.MapVersionId, record.ResourceId);
                if (group is not null)
                {
                    corridorMembers[record.Id] = group.MemberResourceIds;
                }
            }

            var edgeResourceIds = edgeRecords
                .Select(record => record.ResourceId)
                .Concat(corridorMembers.Values.SelectMany(members => members))
                .Distinct()
                .ToList();
            var edgeLinksForActive = await context.TrafficResourceEdges
                .AsNoTracking()
                .Where(link => edgeResourceIds.Contains(link.TrafficResourceId))
                .Select(link => new { link.TrafficResourceId, link.EdgeId })
                .ToListAsync(ct)
                .ConfigureAwait(false);
            var ids = edgeLinksForActive.Select(link => link.EdgeId).Distinct().ToList();
            var graphEdges = await context.Edges.AsNoTracking()
                .Where(edge => ids.Contains(edge.Id))
                .Select(edge => new { edge.Id, edge.EdgeId })
                .ToListAsync(ct).ConfigureAwait(false);
            var orderPlans = await context.RobotOrders.AsNoTracking()
                .Where(order => edgeRecords.Select(record => record.OrderId).Distinct().Contains(order.OrderId))
                .Select(order => new { order.OrderId, order.PlanJson })
                .ToListAsync(ct).ConfigureAwait(false);
            var graphEdgeIds = graphEdges.ToDictionary(edge => edge.Id, edge => edge.EdgeId);
            var planEdgeSequences = orderPlans.ToDictionary(order => order.OrderId, order => ParsePlanEdgeSequences(order.PlanJson));
            foreach (var record in edgeRecords)
            {
                var isCorridor = corridorMembers.TryGetValue(record.Id, out var members);
                var matchingIds = edgeLinksForActive
                    .Where(link => isCorridor
                        ? members!.Contains(link.TrafficResourceId)
                        : link.TrafficResourceId == record.ResourceId)
                    .Select(link => link.EdgeId)
                    .Where(graphEdgeIds.ContainsKey)
                    .ToList();
                int? sequence = null;
                if (planEdgeSequences.TryGetValue(record.OrderId, out var planSequences))
                {
                    var sequences = matchingIds.Where(id => planSequences.ContainsKey(graphEdgeIds[id]))
                        .Select(id => planSequences[graphEdgeIds[id]]).ToList();
                    if (sequences.Count > 0)
                    {
                        sequence = isCorridor ? sequences.Max() : sequences.Min();
                    }
                }

                if (!sequence.HasValue)
                {
                    // Fail-closed: ReservationProgress не освобождает ребро с неизвестной позицией.
                    // Предупреждение с ограничением частоты, чтобы не залить журнал на каждом state.
                    var warnKey = $"{record.OrderId}:{record.ResourceId:N}";
                    var nowUtc = _timeProvider.GetUtcNow();
                    if (!_unknownEdgeWarnings.TryGetValue(warnKey, out var lastWarned)
                        || nowUtc - lastWarned >= UnknownEdgeWarningInterval)
                    {
                        _unknownEdgeWarnings[warnKey] = nowUtc;
                        _logger.LogWarning(
                            "Не найдена позиция реберного ресурса {ResourceId} в плане заказа {OrderId}; резерв удерживается (fail-closed) до отмены или завершения заказа.",
                            record.ResourceId,
                            record.OrderId);
                    }
                }

                positions[record.Id] = (sequence, true);
            }
        }

        foreach (var record in active)
        {
            // Найденная выше реберная позиция с признаком IsEdge = true не перезаписывается.
            if (positions.ContainsKey(record.Id))
            {
                continue;
            }

            if (nodePositions.TryGetValue((record.OrderId, record.ResourceId), out var nodeSequence))
            {
                positions[record.Id] = (nodeSequence, false);
                continue;
            }

            positions[record.Id] = (null, false);
        }

        return positions;
    }

    private static Dictionary<string, int> ParsePlanEdgeSequences(string? planJson)
    {
        var result = new Dictionary<string, int>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(planJson))
        {
            return result;
        }

        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(planJson);
            if (!document.RootElement.TryGetProperty("edges", out var edges)
                || edges.ValueKind != System.Text.Json.JsonValueKind.Array)
            {
                return result;
            }

            foreach (var edge in edges.EnumerateArray())
            {
                if (edge.TryGetProperty("edgeId", out var edgeId)
                    && edgeId.ValueKind == System.Text.Json.JsonValueKind.String
                    && edge.TryGetProperty("sequenceId", out var sequenceId)
                    && sequenceId.TryGetInt32(out var sequence))
                {
                    result[edgeId.GetString()!] = sequence;
                }
            }
        }
        catch (System.Text.Json.JsonException)
        {
        }

        return result;
    }

    private void AppendHistory(
        RoutePlannerDbContext context,
        ReservationRecord record,
        short? fromStatus,
        short toStatus,
        string reason,
        DateTimeOffset changedAt)
    {
        if (!_options.Value.HistoryEnabled)
        {
            return;
        }

        var text = reason.Length > HistoryReasonLength ? reason[..HistoryReasonLength] : reason;

        context.ReservationHistory.Add(new ReservationHistoryRecord
        {
            Id = Guid.NewGuid(),
            ReservationId = record.Id,
            RobotId = record.RobotId,
            ResourceId = record.ResourceId,
            FromStatus = fromStatus,
            ToStatus = toStatus,
            Reason = text,
            ChangedAt = changedAt,
        });
    }
}
