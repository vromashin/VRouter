using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Infrastructure.Tasks;

namespace VR.RoutePlanner.Api.Controllers;

/// <summary>
/// Ответ, когда снимок очереди недоступен: очередь и реестр диспетчера живут в процессе Workers.
/// </summary>
/// <param name="Code">Признак причины для админки.</param>
/// <param name="Message">Понятный текст: где живет очередь и что делать.</param>
/// <param name="QueueOwner">Процесс-владелец очереди.</param>
/// <param name="Port">Порт прослушивателя воркеров, с которого забирается снимок.</param>
public sealed record TaskQueueUnavailableView(string Code, string Message, string QueueOwner, int Port);

/// <summary>
/// Смотрелка очереди задач: <c>GET /api/tasks/queue</c> отдает снимок в порядке выдачи и то,
/// кто из роботов какую задачу исполняет (О-8). Очередь и реестр живут в процессе Workers,
/// поэтому Api забирает готовый JSON по HTTP на <c>127.0.0.1</c> и отдает его как есть.
/// </summary>
[ApiController]
public sealed class TaskQueueController(
    IHttpClientFactory httpClientFactory,
    IOptions<TaskQueueOptions> options,
    ILogger<TaskQueueController> logger)
    : ControllerBase
{
    /// <summary>Имя HttpClient, которым Api ходит в процесс Workers.</summary>
    public const string HttpClientName = "task-queue-snapshot";

    /// <summary>Признак недоступности очереди в ответе.</summary>
    public const string UnavailableCode = "TASK_QUEUE_UNAVAILABLE";

    /// <summary>Владелец очереди: снимок собирается в процессе Workers.</summary>
    public const string QueueOwner = "vrp-workers";

    /// <summary>Снимок очереди задач робота из процесса Workers.</summary>
    /// <param name="cancellationToken">Признак отмены запроса.</param>
    /// <returns>JSON снимка как есть либо <c>503</c>, если воркеры недоступны.</returns>
    [HttpGet("api/tasks/queue")]
    public async Task<IActionResult> GetQueue(CancellationToken cancellationToken)
    {
        var port = options.Value.SnapshotPort;
        if (port == 0)
        {
            return Unavailable(port);
        }

        var client = httpClientFactory.CreateClient(HttpClientName);
        var address = $"http://127.0.0.1:{port}{TaskQueueSnapshot.Path}";

        try
        {
            using var response = await client
                .GetAsync(address, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                logger.LogWarning(
                    "Процесс воркеров ответил {StatusCode} на запрос снимка очереди задач по адресу {Address}.",
                    (int)response.StatusCode,
                    address);
                return Unavailable(port);
            }

            var json = await response.Content
                .ReadAsStringAsync(cancellationToken)
                .ConfigureAwait(false);

            return Content(json, "application/json; charset=utf-8");
        }
        catch (Exception exception) when (
            (exception is HttpRequestException or TaskCanceledException) && !cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning(exception, "Процесс воркеров недоступен: снимок очереди задач по адресу {Address}.", address);
            return Unavailable(port);
        }
    }

    private ObjectResult Unavailable(int port) => StatusCode(
        StatusCodes.Status503ServiceUnavailable,
        new TaskQueueUnavailableView(
            UnavailableCode,
            "Очередь задач роботов живёт в отдельном процессе vrp-workers и сейчас недоступна: "
            + "Api получил снимок по HTTP на 127.0.0.1 и не смог. Проверьте, что процесс воркеров "
            + "запущен и слушает 127.0.0.1:" + port + " (Routing:TaskQueue:SnapshotPort).",
            QueueOwner,
            port));
}