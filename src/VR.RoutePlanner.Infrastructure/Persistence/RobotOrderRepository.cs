using Microsoft.EntityFrameworkCore;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Persistence;

namespace VR.RoutePlanner.Infrastructure.Persistence;

/// <summary>
/// Заказы роботам в <c>vrt_RobotOrder</c> и <c>vrt_RobotOrderNode</c>; узлы пишутся
/// той же транзакцией, что и сам заказ.
/// </summary>
public sealed class RobotOrderRepository : IRobotOrderRepository
{
    private readonly IDbContextFactory<RoutePlannerDbContext> _contextFactory;

    /// <summary>
    /// Создает репозиторий заказов.
    /// </summary>
    /// <param name="contextFactory">Фабрика контекста базы <c>rms</c>.</param>
    public RobotOrderRepository(IDbContextFactory<RoutePlannerDbContext> contextFactory)
    {
        ArgumentNullException.ThrowIfNull(contextFactory);

        _contextFactory = contextFactory;
    }

    /// <inheritdoc />
    public async Task SaveAsync(RobotOrder order, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(order);
        ArgumentException.ThrowIfNullOrWhiteSpace(order.OrderId);
        ArgumentException.ThrowIfNullOrWhiteSpace(order.AgvSerialNumber);

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var row = await context.RobotOrders
            .SingleOrDefaultAsync(item => item.OrderId == order.OrderId, ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            row = new RobotOrderRecord { OrderId = order.OrderId };
            context.RobotOrders.Add(row);
        }
        else if (order.OrderUpdateId < row.OrderUpdateId)
        {
            // Запись устарела: номер обновления в базе больше. Так бывает, когда таймаут или
            // провал работают с копией заказа, снятой до публикации следующего участка.
            // Номер, план и узлы не переписываем, иначе робот уже работает по обновлению N+1,
            // а база откатывается на N и сверка блокирует дальнейшую выдачу.
            // Статус при этом сохраняем: терминальный переход важнее.
            row.Status = order.Status;
            row.CompletedAt = order.CompletedAt ?? row.CompletedAt;
            row.FailureReason = order.FailureReason ?? row.FailureReason;

            await context.SaveChangesAsync(ct).ConfigureAwait(false);
            return;
        }

        row.AgvSerialNumber = order.AgvSerialNumber;
        row.OrderUpdateId = order.OrderUpdateId;
        row.Status = order.Status;
        row.PlanJson = order.PlanJson;
        row.ReleasedNodeCount = order.ReleasedNodeCount;
        row.TargetNodeId = order.TargetNodeId;
        row.ApproachNodeId = order.ApproachNodeId;
        row.CreatedAt = order.CreatedAt;
        row.SentAt = order.SentAt;
        row.AcceptedAt = order.AcceptedAt;
        row.CompletedAt = order.CompletedAt;
        row.FailureReason = order.FailureReason;

        var existingNodes = await context.RobotOrderNodes
            .Where(node => node.OrderId == order.OrderId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        context.RobotOrderNodes.RemoveRange(existingNodes);

        foreach (var node in order.Nodes)
        {
            context.RobotOrderNodes.Add(new RobotOrderNodeRecord
            {
                OrderId = order.OrderId,
                SequenceId = node.SequenceId,
                NodeId = node.NodeId,
                Released = node.Released,
                Reached = node.Reached,
                ActionCount = node.ActionCount,
            });
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string orderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);

        // Узлы удаляются первыми: на vrt_RobotOrder ссылается внешний ключ vrt_RobotOrderNode.
        var nodes = await context.RobotOrderNodes
            .Where(node => node.OrderId == orderId)
            .ToListAsync(ct)
            .ConfigureAwait(false);
        context.RobotOrderNodes.RemoveRange(nodes);

        var row = await context.RobotOrders
            .SingleOrDefaultAsync(item => item.OrderId == orderId, ct)
            .ConfigureAwait(false);
        if (row is not null)
        {
            context.RobotOrders.Remove(row);
        }

        await context.SaveChangesAsync(ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RobotOrder?> GetAsync(string orderId, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(orderId);

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        return await ReadAsync(context, item => item.OrderId == orderId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<RobotOrder?> GetLatestAsync(string agvSerialNumber, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agvSerialNumber);

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var orderId = await context.RobotOrders
            .AsNoTracking()
            .Where(item => item.AgvSerialNumber == agvSerialNumber)
            .OrderByDescending(item => item.CreatedAt)
            .Select(item => item.OrderId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return orderId is null
            ? null
            : await ReadAsync(context, item => item.OrderId == orderId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RobotOrder>> GetActiveAsync(CancellationToken ct)
    {
        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await context.RobotOrders
            .AsNoTracking()
            .Where(row => row.Status == "Draft" || row.Status == "Sent" || row.Status == "Accepted" || row.Status == "Executing")
            .OrderBy(row => row.CreatedAt)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        var allNodes = rows
            .Select(row => row.OrderId)
            .ToHashSet(StringComparer.Ordinal);
        var nodesByOrder = (await context.RobotOrderNodes
                .AsNoTracking()
                .Where(node => allNodes.Contains(node.OrderId))
                .OrderBy(node => node.SequenceId)
                .ToListAsync(ct)
                .ConfigureAwait(false))
            .GroupBy(node => node.OrderId, StringComparer.Ordinal)
            .ToDictionary(
                group => group.Key,
                group => (IReadOnlyList<RobotOrderNode>)group
                    .Select(node => new RobotOrderNode(node.OrderId, node.SequenceId, node.NodeId, node.Released, node.Reached, node.ActionCount))
                    .ToList(),
                StringComparer.Ordinal);

        return rows
            .Select(row => new RobotOrder(
                row.OrderId,
                row.AgvSerialNumber,
                row.OrderUpdateId,
                row.Status,
                row.PlanJson,
                row.ReleasedNodeCount,
                row.TargetNodeId,
                row.ApproachNodeId,
                row.CreatedAt,
                row.SentAt,
                row.AcceptedAt,
                row.CompletedAt,
                row.FailureReason,
                nodesByOrder.TryGetValue(row.OrderId, out var nodes)
                    ? nodes
                    : Array.Empty<RobotOrderNode>()))
            .ToList();
    }

    /// <inheritdoc />
    public async Task<RobotOrder?> GetActiveForRobotAsync(string agvSerialNumber, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(agvSerialNumber);

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var orderId = await context.RobotOrders
            .AsNoTracking()
            .Where(item => item.AgvSerialNumber == agvSerialNumber
                && (item.Status == "Draft"
                    || item.Status == "Sent"
                    || item.Status == "Accepted"
                    || item.Status == "Executing"))
            .OrderByDescending(item => item.CreatedAt)
            .Select(item => item.OrderId)
            .FirstOrDefaultAsync(ct)
            .ConfigureAwait(false);

        return orderId is null
            ? null
            : await ReadAsync(context, item => item.OrderId == orderId, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RobotOrder>> GetNotAcceptedRelocationAsync(
        DateTimeOffset since,
        int limit,
        CancellationToken ct)
    {
        if (limit <= 0)
        {
            return Array.Empty<RobotOrder>();
        }

        await using var context = await _contextFactory.CreateDbContextAsync(ct).ConfigureAwait(false);
        var rows = await context.RobotOrders
            .AsNoTracking()
            .Where(row => row.OrderId.StartsWith("ORD_")
                && row.CreatedAt >= since
                && (row.FailureReason == RobotOrderService.ReasonNoAccept
                    || row.Status == RobotOrderStatuses.Rejected))
            .OrderBy(row => row.CreatedAt)
            .ThenBy(row => row.OrderId)
            .Take(limit)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return rows
            .Select(row => new RobotOrder(
                row.OrderId,
                row.AgvSerialNumber,
                row.OrderUpdateId,
                row.Status,
                row.PlanJson,
                row.ReleasedNodeCount,
                row.TargetNodeId,
                row.ApproachNodeId,
                row.CreatedAt,
                row.SentAt,
                row.AcceptedAt,
                row.CompletedAt,
                row.FailureReason,
                Array.Empty<RobotOrderNode>()))
            .ToList();
    }

    private static async Task<RobotOrder?> ReadAsync(
        RoutePlannerDbContext context,
        System.Linq.Expressions.Expression<Func<RobotOrderRecord, bool>> filter,
        CancellationToken ct)
    {
        var row = await context.RobotOrders
            .AsNoTracking()
            .SingleOrDefaultAsync(filter, ct)
            .ConfigureAwait(false);

        if (row is null)
        {
            return null;
        }

        var nodes = await context.RobotOrderNodes
            .AsNoTracking()
            .Where(node => node.OrderId == row.OrderId)
            .OrderBy(node => node.SequenceId)
            .ToListAsync(ct)
            .ConfigureAwait(false);

        return new RobotOrder(
            row.OrderId,
            row.AgvSerialNumber,
            row.OrderUpdateId,
            row.Status,
            row.PlanJson,
            row.ReleasedNodeCount,
            row.TargetNodeId,
            row.ApproachNodeId,
            row.CreatedAt,
            row.SentAt,
            row.AcceptedAt,
            row.CompletedAt,
            row.FailureReason,
            nodes
                .Select(node => new RobotOrderNode(
                    node.OrderId,
                    node.SequenceId,
                    node.NodeId,
                    node.Released,
                    node.Reached,
                    node.ActionCount))
                .ToList());
    }
}
