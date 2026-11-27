using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Configuration;
using VR.RoutePlanner.Application.Tasks;
using VR.RoutePlanner.Infrastructure.Tasks;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// HTTP-прослушиватель снимка очереди задач на <c>127.0.0.1</c> в процессе Workers.
/// Очередь и реестр диспетчера живут здесь, поэтому Api <c>GET /api/tasks/queue</c> забирает
/// снимок отсюда по HTTP и отдает его как есть (О-8). Порт — <c>Routing:TaskQueue:SnapshotPort</c>,
/// значение 0 выключает прослушиватель.
/// </summary>
public sealed class TaskQueueSnapshotListener : BackgroundService
{
    /// <summary>Тип содержимого ответа со снимком.</summary>
    public const string ContentType = "application/json; charset=utf-8";

    private static readonly JsonSerializerOptions SerializerOptions = new(JsonSerializerDefaults.Web);

    private readonly TaskQueueOptions _options;
    private readonly RobotTaskQueue _queue;
    private readonly RobotTaskRegistry _registry;
    private readonly TimeProvider _time;
    private readonly ILogger<TaskQueueSnapshotListener> _logger;
    private HttpListener? _listener;

    /// <summary>Создает прослушиватель снимка очереди.</summary>
    /// <param name="options">Параметры <c>Routing:TaskQueue</c>: из них берется порт.</param>
    /// <param name="queue">Очередь задач робота этого процесса.</param>
    /// <param name="registry">Реестр диспетчера этого процесса.</param>
    /// <param name="time">Источник времени для снимка.</param>
    /// <param name="logger">Журнал прослушивателя.</param>
    public TaskQueueSnapshotListener(
        IOptions<TaskQueueOptions> options,
        RobotTaskQueue queue,
        RobotTaskRegistry registry,
        TimeProvider time,
        ILogger<TaskQueueSnapshotListener> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(queue);
        ArgumentNullException.ThrowIfNull(registry);
        ArgumentNullException.ThrowIfNull(time);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options.Value;
        _queue = queue;
        _registry = registry;
        _time = time;
        _logger = logger;
    }

    /// <summary>Порт, на котором слушает прослушиватель; <c>null</c>, если он выключен.</summary>
    public int? Port => _listener is null ? null : _options.SnapshotPort;

    /// <summary>Открывает порт до старта цикла обработки, чтобы прослушиватель был готов сразу.</summary>
    /// <param name="cancellationToken">Признак отмены запуска хоста.</param>
    public override Task StartAsync(CancellationToken cancellationToken)
    {
        if (_options.SnapshotPort == 0)
        {
            _logger.LogInformation(
                "Прослушиватель снимка очереди задач выключен: Routing:TaskQueue:SnapshotPort = 0.");
            return Task.CompletedTask;
        }

        var listener = new HttpListener();
        listener.Prefixes.Add($"http://127.0.0.1:{_options.SnapshotPort}/");
        listener.Start();
        _listener = listener;

        _logger.LogInformation(
            "Снимок очереди задач отдается на http://127.0.0.1:{Port}{Path}.",
            _options.SnapshotPort,
            TaskQueueSnapshot.Path);

        return base.StartAsync(cancellationToken);
    }

    /// <summary>Цикл приема запросов: только <c>GET /queue</c>, остальное — 404.</summary>
    /// <param name="stoppingToken">Признак остановки хоста.</param>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var listener = _listener;
        if (listener is null)
        {
            return;
        }

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                HttpListenerContext context;
                try
                {
                    context = await listener.GetContextAsync().WaitAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (HttpListenerException exception)
                {
                    if (!stoppingToken.IsCancellationRequested)
                    {
                        _logger.LogWarning(exception, "Прослушиватель снимка очереди задач остановлен с ошибкой.");
                    }

                    break;
                }
                catch (ObjectDisposedException)
                {
                    break;
                }

                await HandleAsync(context, stoppingToken).ConfigureAwait(false);
            }
        }
        finally
        {
            StopListener();
        }
    }

    /// <summary>Останавливает цикл и освобождает порт.</summary>
    /// <param name="cancellationToken">Признак отмены остановки.</param>
    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        StopListener();

        try
        {
            await base.StopAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Остановка хоста отменена: порт уже освобожден, ждать цикл не нужно.
        }
    }

    /// <summary>Закрывает прослушиватель и освобождает порт; повторный вызов безопасен.</summary>
    private void StopListener()
    {
        var listener = _listener;
        if (listener is null)
        {
            return;
        }

        _listener = null;

        try
        {
            listener.Stop();
        }
        catch (ObjectDisposedException)
        {
            // Прослушиватель уже закрыт другой веткой остановки.
        }
        finally
        {
            listener.Close();
        }
    }

    /// <summary>Отвечает на запрос: снимок на <c>GET /queue</c>, 404 на все остальное.</summary>
    /// <param name="context">Принятый запрос.</param>
    /// <param name="cancellationToken">Признак остановки хоста.</param>
    private async Task HandleAsync(HttpListenerContext context, CancellationToken cancellationToken)
    {
        var response = context.Response;

        try
        {
            if (!IsSnapshotRequest(context.Request))
            {
                await WriteAsync(response, HttpStatusCode.NotFound, "{\"error\":\"not found\"}", cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            string json;
            try
            {
                var snapshot = TaskQueueSnapshot.Build(_queue, _registry, _time.GetUtcNow());
                json = JsonSerializer.Serialize(snapshot, SerializerOptions);
            }
            catch (Exception exception)
            {
                _logger.LogError(exception, "Не удалось собрать снимок очереди задач.");
                await WriteAsync(
                        response,
                        HttpStatusCode.InternalServerError,
                        "{\"error\":\"snapshot failed\"}",
                        cancellationToken)
                    .ConfigureAwait(false);
                return;
            }

            await WriteAsync(response, HttpStatusCode.OK, json, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            response.Close();
        }
    }

    private static bool IsSnapshotRequest(HttpListenerRequest request) =>
        string.Equals(request.HttpMethod, "GET", StringComparison.OrdinalIgnoreCase)
        && string.Equals(request.Url?.AbsolutePath, TaskQueueSnapshot.Path, StringComparison.Ordinal);

    private static async Task WriteAsync(
        HttpListenerResponse response,
        HttpStatusCode status,
        string json,
        CancellationToken cancellationToken)
    {
        var payload = Encoding.UTF8.GetBytes(json);

        response.StatusCode = (int)status;
        response.ContentType = ContentType;
        response.ContentLength64 = payload.Length;

        await response.OutputStream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
    }
}