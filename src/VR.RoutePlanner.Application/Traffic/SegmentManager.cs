using Microsoft.Extensions.Logging;
using VR.RoutePlanner.Domain.Traffic;

namespace VR.RoutePlanner.Application.Traffic;

/// <summary>
/// Жизненный цикл участка маршрута: создание (<c>PLANNED</c>), резервирование, начало движения,
/// завершение, освобождение и отмена. Переходы проверяются по
/// <see cref="RouteSegmentTransitions"/>: из терминального статуса участок не возвращается.
///
/// Выдача движения участками по горизонту не входит в этот класс: он только ведет строки
/// <c>vrt_RouteSegment</c> и не меняет ни заказ робота, ни <c>vrt_Reservation</c>.
/// </summary>
public sealed class SegmentManager
{
    private readonly IRouteSegmentRepository _repository;
    private readonly TimeProvider _time;
    private readonly ILogger<SegmentManager>? _logger;

    /// <summary>
    /// Создает менеджер участков.
    /// </summary>
    /// <param name="repository">Хранилище <c>vrt_RouteSegment</c>.</param>
    /// <param name="time">Источник времени: все времена в UTC.</param>
    /// <param name="logger">Журнал; необязателен, чтобы менеджер собирался в тестах без логгера.</param>
    public SegmentManager(
        IRouteSegmentRepository repository,
        TimeProvider time,
        ILogger<SegmentManager>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(time);

        _repository = repository;
        _time = time;
        _logger = logger;
    }

    /// <summary>
    /// Создает участок в статусе <see cref="RouteSegmentStatus.Planned"/> либо возвращает уже
    /// созданный с тем же <see cref="RouteSegmentDraft.IdempotencyKey"/>.
    /// </summary>
    /// <param name="draft">Границы участка и ключ выдачи.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Созданный или ранее выданный участок.</returns>
    public async Task<RouteSegmentEntry> CreateAsync(RouteSegmentDraft draft, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.OrderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.RobotId);
        ArgumentException.ThrowIfNullOrWhiteSpace(draft.IdempotencyKey);

        if (draft.Sequence < 1)
        {
            throw new ArgumentOutOfRangeException(
                nameof(draft),
                draft.Sequence,
                "Номер участка в заказе начинается с единицы.");
        }

        if (draft.LastNodeSequenceId < draft.FirstNodeSequenceId)
        {
            throw new ArgumentOutOfRangeException(
                nameof(draft),
                draft.LastNodeSequenceId,
                "Последний узел участка не может быть раньше первого.");
        }

        var existing = await _repository.GetByKeyAsync(draft.IdempotencyKey, ct).ConfigureAwait(false);
        if (existing is not null)
        {
            _logger?.LogDebug(
                "Участок {Key} уже выдан: заказ {OrderId}, участок {Sequence}, статус {Status}",
                draft.IdempotencyKey,
                existing.OrderId,
                existing.Sequence,
                existing.Status);
            return existing;
        }

        var now = _time.GetUtcNow();
        var created = RouteSegmentEntry.Planned(
            Guid.NewGuid(),
            draft.OrderId,
            draft.RobotId,
            draft.Sequence,
            draft.FirstNodeSequenceId,
            draft.LastNodeSequenceId,
            draft.IdempotencyKey,
            now);

        var racer = await _repository.AddAsync(created, ct).ConfigureAwait(false);
        if (racer is not null)
        {
            // Гонка двух выдач с одним ключом: победила другая, второй участок не создается.
            _logger?.LogInformation(
                "Участок {Key} выдан параллельно, второй не создается: заказ {OrderId}, участок {Sequence}",
                draft.IdempotencyKey,
                racer.OrderId,
                racer.Sequence);
            return racer;
        }

        _logger?.LogInformation(
            "Участок {Id} создан: заказ {OrderId}, робот {RobotId}, участок {Sequence}, узлы {First}-{Last}",
            created.Id,
            created.OrderId,
            created.RobotId,
            created.Sequence,
            created.FirstNodeSequenceId,
            created.LastNodeSequenceId);

        return created;
    }

    /// <summary>
    /// Помечает участок зарезервированным: ресурсы участка взяты в <c>vrt_Reservation</c>.
    /// </summary>
    /// <param name="segment">Текущий участок.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участок в статусе <see cref="RouteSegmentStatus.Reserved"/>.</returns>
    public Task<RouteSegmentEntry> MarkReservedAsync(RouteSegmentEntry segment, CancellationToken ct) =>
        TransitionAsync(segment, RouteSegmentStatus.Reserved, start: false, complete: false, ct);

    /// <summary>
    /// Помечает начало движения: робот подтвердил первый узел участка.
    /// </summary>
    /// <param name="segment">Текущий участок.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <param name="startedAt">
    /// Момент начала движения, если он известен до перехода: закрытие завершенного заказа
    /// проставляет время публикации участка, а не время перехода.
    /// </param>
    /// <returns>Участок в статусе <see cref="RouteSegmentStatus.InProgress"/>.</returns>
    public Task<RouteSegmentEntry> MarkInProgressAsync(
        RouteSegmentEntry segment,
        CancellationToken ct,
        DateTimeOffset? startedAt = null) =>
        TransitionAsync(segment, RouteSegmentStatus.InProgress, start: true, complete: false, ct, startedAt: startedAt);

    /// <summary>
    /// Помечает проход последнего узла участка.
    /// </summary>
    /// <param name="segment">Текущий участок.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участок в статусе <see cref="RouteSegmentStatus.Completed"/>.</returns>
    public Task<RouteSegmentEntry> MarkCompletedAsync(RouteSegmentEntry segment, CancellationToken ct) =>
        TransitionAsync(segment, RouteSegmentStatus.Completed, start: false, complete: true, ct);

    /// <summary>
    /// Освобождает участок до начала движения либо по отмене заказа.
    /// </summary>
    /// <param name="segment">Текущий участок.</param>
    /// <param name="reason">Причина освобождения для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участок в статусе <see cref="RouteSegmentStatus.Released"/>.</returns>
    public Task<RouteSegmentEntry> ReleaseAsync(RouteSegmentEntry segment, string reason, CancellationToken ct) =>
        TransitionAsync(segment, RouteSegmentStatus.Released, start: false, complete: false, ct, reason);

    /// <summary>
    /// Отменяет участок вместе с заказом.
    /// </summary>
    /// <param name="segment">Текущий участок.</param>
    /// <param name="reason">Причина отмены для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участок в статусе <see cref="RouteSegmentStatus.Cancelled"/>.</returns>
    public Task<RouteSegmentEntry> CancelAsync(RouteSegmentEntry segment, string reason, CancellationToken ct) =>
        TransitionAsync(segment, RouteSegmentStatus.Cancelled, start: false, complete: false, ct, reason);

    /// <summary>
    /// Помечает провал участка: робот не прошел его по ошибке или таймауту.
    /// </summary>
    /// <param name="segment">Текущий участок.</param>
    /// <param name="reason">Причина провала для журнала.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <returns>Участок в статусе <see cref="RouteSegmentStatus.Failed"/>.</returns>
    public Task<RouteSegmentEntry> FailAsync(RouteSegmentEntry segment, string reason, CancellationToken ct) =>
        TransitionAsync(segment, RouteSegmentStatus.Failed, start: false, complete: false, ct, reason);

    /// <summary>
    /// Переводит участок в новый статус с проверкой допустимости перехода.
    /// </summary>
    /// <param name="segment">Текущий участок.</param>
    /// <param name="target">Целевой статус.</param>
    /// <param name="start">Проставить время начала движения.</param>
    /// <param name="complete">Проставить время завершения.</param>
    /// <param name="ct">Токен отмены.</param>
    /// <param name="reason">Причина перехода для журнала.</param>
    /// <param name="startedAt">Момент начала движения вместо текущего, если он известен заранее.</param>
    /// <returns>Обновленный участок.</returns>
    /// <exception cref="InvalidOperationException">Переход из текущего статуса запрещен.</exception>
    private async Task<RouteSegmentEntry> TransitionAsync(
        RouteSegmentEntry segment,
        RouteSegmentStatus target,
        bool start,
        bool complete,
        CancellationToken ct,
        string? reason = null,
        DateTimeOffset? startedAt = null)
    {
        ArgumentNullException.ThrowIfNull(segment);

        if (!RouteSegmentTransitions.IsAllowed(segment.Status, target))
        {
            _logger?.LogWarning(
                "Участок {Id} заказа {OrderId}: переход {From} -> {To} запрещен",
                segment.Id,
                segment.OrderId,
                segment.Status,
                target);
            throw new InvalidOperationException(
                $"Участок {segment.Id} заказа {segment.OrderId}: переход {segment.Status} -> {target} запрещен.");
        }

        var now = _time.GetUtcNow();
        var updated = segment with
        {
            Status = target,
            StartedAt = start ? startedAt ?? now : segment.StartedAt,
            CompletedAt = complete ? now : segment.CompletedAt,
            UpdatedAt = now,
        };

        var changed = await _repository
            .TryChangeStatusAsync(updated, segment.Status, ct)
            .ConfigureAwait(false);

        if (!changed)
        {
            throw new InvalidOperationException(
                $"Участок {segment.Id} заказа {segment.OrderId}: статус в базе уже не {segment.Status}.");
        }

        _logger?.LogInformation(
            "Участок {Id} заказа {OrderId}: {From} -> {To}{Reason}",
            segment.Id,
            segment.OrderId,
            segment.Status,
            target,
            string.IsNullOrWhiteSpace(reason) ? string.Empty : $", причина: {reason}");

        return updated;
    }
}
