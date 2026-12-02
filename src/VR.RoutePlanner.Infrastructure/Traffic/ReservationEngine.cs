using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Traffic;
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

    /// <summary>
    /// Создает движок резервов.
    /// </summary>
    /// <param name="contextFactory">Фабрика контекстов базы <c>rms</c>.</param>
    /// <param name="options">Параметры <c>Routing:Reservation</c>.</param>
    /// <param name="timeProvider">Источник времени.</param>
    /// <param name="logger">Логгер.</param>
    public ReservationEngine(
        IDbContextFactory<RoutePlannerDbContext> contextFactory,
        IOptions<ReservationOptions> options,
        TimeProvider timeProvider,
        ILogger<ReservationEngine> logger)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(timeProvider);
        ArgumentNullException.ThrowIfNull(logger);

        _contextFactory = contextFactory;
        _options = options;
        _timeProvider = timeProvider;
        _logger = logger;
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

        // Порядок вставки один для всех процессов: ресурсы по возрастанию идентификатора.
        var windows = ReservationWindows.Sort(request.Windows);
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

        var records = new List<ReservationRecord>(windows.Count);
        foreach (var window in windows)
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
                row.Status,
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
                row.EndTime))
            .OrderBy(reservation => reservation.ResourceId)
            .ThenBy(reservation => reservation.StartTime)
            .ThenBy(reservation => reservation.RobotId, StringComparer.Ordinal)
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
                positions[record.Id],
                record.StartTime,
                record.EndTime))
            .ToList();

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

        var expired = active
            .Where(row =>
                (row.Status == (short)ReservationStatus.Reserved && row.UpdatedAt <= reservedLimit)
                || (row.Status == (short)ReservationStatus.Occupied && row.UpdatedAt <= occupiedLimit))
            .ToList();

        if (expired.Count == 0)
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

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);

        return expired.Count;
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
    private static async Task<Dictionary<Guid, int?>> ResolvePositionsAsync(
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

        var edgeSequences = await context.TrafficResourceEdges
            .AsNoTracking()
            .Where(link => resourceIds.Contains(link.TrafficResourceId))
            .GroupBy(link => link.TrafficResourceId)
            .Select(group => new { ResourceId = group.Key, Sequence = group.Min(link => link.Sequence) })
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

        var edgeByResource = edgeSequences.ToDictionary(row => row.ResourceId, row => row.Sequence);

        var positions = new Dictionary<Guid, int?>(active.Count);
        foreach (var record in active)
        {
            if (nodePositions.TryGetValue((record.OrderId, record.ResourceId), out var nodeSequence))
            {
                positions[record.Id] = nodeSequence;
                continue;
            }

            positions[record.Id] = edgeByResource.TryGetValue(record.ResourceId, out var edgeSequence)
                ? edgeSequence
                : null;
        }

        return positions;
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
