using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Traffic;

namespace VR.RoutePlanner.Infrastructure.Evacuation;

/// <summary>
/// Шлюз заказа-эвакуации через <see cref="RobotOrderService"/>: один участок до стоянки,
/// без груза, с <c>allowQuarantined</c> и явным <c>orderIdOverride</c> для аудита.
/// </summary>
public sealed class EvacuationOrderGateway : IEvacuationOrderGateway
{
    private readonly RobotOrderService _orders;

    /// <summary>Создает шлюз.</summary>
    /// <param name="orders">Сервис заказов роботам.</param>
    public EvacuationOrderGateway(RobotOrderService orders)
    {
        ArgumentNullException.ThrowIfNull(orders);
        _orders = orders;
    }

    /// <inheritdoc />
    public async Task<EvacuationOrderOutcome> CreateAsync(EvacuationOrderRequest request, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);

        try
        {
            var order = await _orders.CreateTaskOrderAsync(
                request.MapId,
                request.RobotId,
                request.TargetNodeId,
                hasLoad: false,
                finalTargetNodeId: request.TargetNodeId,
                targetActionType: null,
                ct,
                orderIdOverride: request.OrderId,
                priority: null,
                // Автоматическая эвакуация карантинного робота запрещена; допуск проверяется
                // повторно под блокировкой робота, а здесь for defense in depth остается запрет.
                allowQuarantined: false).ConfigureAwait(false);
            return order is null
                ? EvacuationOrderOutcome.Failed(EvacuationReasonCodes.OrderRejected, "заказ не создан")
                : EvacuationOrderOutcome.Ok();
        }
        catch (OrderInProgressException exception)
        {
            return EvacuationOrderOutcome.Failed(EvacuationReasonCodes.RobotHasOrder, exception.Message);
        }
        catch (OrderRejectedException exception)
        {
            var reason = exception.Reason switch
            {
                TrafficReservationResult.ReasonBlocked => EvacuationReasonCodes.ReservationBlocked,
                TrafficReservationResult.ReasonDirectionQueue => EvacuationReasonCodes.ReservationBlocked,
                TrafficReservationResult.ReasonCorridorQueue => EvacuationReasonCodes.CorridorQueue,
                RobotOrderService.ReasonRobotQuarantined => EvacuationReasonCodes.RobotQuarantined,
                _ => EvacuationReasonCodes.OrderRejected,
            };
            return EvacuationOrderOutcome.Failed(
                reason,
                exception.Reason is null ? null : exception.Reason + ": " + exception.Message);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            return EvacuationOrderOutcome.Failed(EvacuationReasonCodes.OrderRejected, exception.Message);
        }
    }
}
