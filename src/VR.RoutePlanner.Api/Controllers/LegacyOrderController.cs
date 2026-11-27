using Microsoft.AspNetCore.Mvc;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Domain.Robots;

namespace VR.RoutePlanner.Api.Controllers;

/// <summary>
/// Совместимость с AGVControl для админки: те же пути и форма ответа, что у старого сервиса.
/// Заказы и команды уходят в наш сервис заказов; заказы оператора идут через очередь (О-1):
/// свободный робот получает заказ сразу, занятый — элемент очереди с признаком <c>queued</c>.
/// </summary>
[ApiController]
public sealed class LegacyOrderController(
    RobotOrderService orders,
    OperatorTaskService operatorTasks)
    : ControllerBase
{
    /// <summary>Карта по умолчанию для операторских запросов очереди.</summary>
    private const string DefaultMapId = "801";

    /// <summary>
    /// Заказ на узел: <c>POST /api/Order/move-to-node/{serial}/{nodeId}/{dir}</c>. Занятый робот
    /// получает запрос в очередь, ответ при этом успешный с <c>queued: true</c>.
    /// </summary>
    [HttpPost("api/Order/move-to-node/{serial}/{nodeId}/{direction}")]
    [HttpPost("api/Order/move-to-node/{serial}/{nodeId}")]
    public async Task<IActionResult> MoveToNodeAsync(
        string serial,
        string nodeId,
        string? direction,
        [FromQuery] string mapId = "801",
        CancellationToken ct = default)
    {
        try
        {
            var result = await operatorTasks
                .MoveToNodeAsync(mapId, serial, nodeId, ct)
                .ConfigureAwait(false);
            return OperatorResponse(serial, result);
        }
        catch (OrderRejectedException exception)
        {
            return Ok(Failure($"{exception.Reason}: {exception.Message}"));
        }
    }

    /// <summary>
    /// Заказ на зарядку: <c>POST /api/Order/move-to-charge/{serial}</c> — до ближайшего свободного
    /// узла <c>CHARGING</c>; <c>POST /api/Order/move-to-charge/{serial}/{nodeId}</c> — до указанного.
    /// Робот, уже стоящий на узле зарядки, заказа не получает: уходит мгновенное действие
    /// <c>startCharging</c> (Д-8). Занятый робот получает запрос в очередь.
    /// </summary>
    [HttpPost("api/Order/move-to-charge/{serial}")]
    [HttpPost("api/Order/move-to-charge/{serial}/{nodeId}")]
    public async Task<IActionResult> MoveToChargeAsync(
        string serial,
        string? nodeId,
        CancellationToken ct = default)
    {
        var result = await operatorTasks
            .MoveToChargeAsync(DefaultMapId, serial, nodeId, ct)
            .ConfigureAwait(false);
        return OperatorResponse(serial, result);
    }

    /// <summary>
    /// Заказ на парковку: <c>POST /api/Order/move-to-parking/{serial}</c> — до ближайшего
    /// свободного узла <c>PARKING</c>; <c>POST /api/Order/move-to-parking/{serial}/{nodeId}</c> —
    /// до указанного. Робот, уже стоящий на узле парковки, заказа не получает (Д-8).
    /// Занятый робот получает запрос в очередь.
    /// </summary>
    [HttpPost("api/Order/move-to-parking/{serial}")]
    [HttpPost("api/Order/move-to-parking/{serial}/{nodeId}")]
    public async Task<IActionResult> MoveToParkingAsync(
        string serial,
        string? nodeId,
        CancellationToken ct = default)
    {
        var result = await operatorTasks
            .MoveToParkingAsync(DefaultMapId, serial, nodeId, ct)
            .ConfigureAwait(false);
        return OperatorResponse(serial, result);
    }

    /// <summary>Команда роботу: <c>POST /api/AgvCommand/{serial}/{command}</c>.</summary>
    [HttpPost("api/AgvCommand/{serial}/{command}")]
    public async Task<IActionResult> CommandAsync(string serial, string command, CancellationToken ct)
    {
        var actionType = command switch
        {
            "cancel" or "cancelOrder" => "cancelOrder",
            "pause" => "pause",
            "resume" => "resume",
            "stateRequest" => "stateRequest",
            "startCharging" => "startCharging",
            "stopCharging" => "stopCharging",
            _ => null,
        };

        if (actionType is null)
        {
            return Ok(Failure($"UNKNOWN_COMMAND: {command}"));
        }

        try
        {
            var actionId = await orders
                .SendInstantActionAsync(serial, actionType, Guid.NewGuid().ToString("N"), ct)
                .ConfigureAwait(false);
            return Ok(new { success = true, actionId, agvSerialNumber = serial, message = actionType });
        }
        catch (OrderRejectedException exception)
        {
            return Ok(Failure($"{exception.Reason}: {exception.Message}"));
        }
    }

    /// <summary>
    /// Ответ операторского запроса: форма заказа при немедленном исполнении, форма постановки
    /// в очередь с <c>queued: true</c> либо прежний отказ.
    /// </summary>
    private IActionResult OperatorResponse(string serial, OperatorTaskResult result) => result.Status switch
    {
        OperatorTaskStatus.Queued => Ok(Queued(serial, result)),
        OperatorTaskStatus.Failed => Ok(Failure(result.Message ?? "REQUEST_REJECTED")),
        _ when result.Relocation is not null => Ok(RelocationResponse(serial, result.Relocation)),
        _ when result.Order is not null => Ok(ApiResponse(result.Order)),
        _ => Ok(Failure(result.Message ?? "REQUEST_REJECTED")),
    };

    private static object ApiResponse(RobotOrder order) => new
    {
        success = true,
        orderId = order.OrderId,
        orderUpdateId = order.OrderUpdateId,
        sequenceId = 0,
        agvSerialNumber = order.AgvSerialNumber,
        actionId = (string?)null,
        message = $"Заказ {order.TargetNodeId ?? "-"} принят",
        queued = false,
        taskKey = (string?)null,
    };

    /// <summary>
    /// Ответ автопереезда: объединение формы заказа и мгновенного действия. <c>orderId</c>
    /// заполнен для заказа, <c>actionId</c> — для мгновенного действия, второе поле <c>null</c>.
    /// </summary>
    private static object RelocationResponse(string serial, RobotRelocationResult result) => new
    {
        success = result.Success,
        orderId = result.OrderId,
        orderUpdateId = result.OrderUpdateId,
        sequenceId = 0,
        agvSerialNumber = (string?)serial,
        actionId = result.ActionId,
        message = result.Message,
        queued = false,
        taskKey = (string?)null,
    };

    /// <summary>
    /// Робот занят: запрос поставлен в очередь. Для админки это успех, ошибки нет.
    /// </summary>
    private static object Queued(string serial, OperatorTaskResult result) => new
    {
        success = true,
        orderId = (string?)null,
        orderUpdateId = 0,
        sequenceId = 0,
        agvSerialNumber = (string?)serial,
        actionId = (string?)null,
        message = result.Message ?? "Запрос поставлен в очередь",
        queued = true,
        taskKey = result.QueueKey,
    };

    private static object Failure(string message) => new
    {
        success = false,
        orderId = (string?)null,
        orderUpdateId = 0,
        sequenceId = 0,
        agvSerialNumber = (string?)null,
        actionId = (string?)null,
        message,
        queued = false,
        taskKey = (string?)null,
    };
}
