using System.Collections.Concurrent;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MQTTnet;
using VR.RoutePlanner.Application.Robots;

namespace VR.RoutePlanner.Infrastructure.Mqtt;

/// <summary>
/// Клиент MQTT: подписка только на <c>APR/v2/+/{serial}/state</c> и хранение последних снимков
/// состояния в памяти. Публикаций нет: на этом шаге сервис только читает.
/// </summary>
public sealed class MqttRobotStateReader : IRobotStateReader, IRobotVisualizationReader, IAsyncDisposable
{
    /// <summary>Фильтр топика состояния: производитель и серийный номер — подстановочные.</summary>
    public const string StateTopicFilter = "APR/v2/+/+/state";

    /// <summary>Фильтр топика визуализации: позиция приходит на 5 Гц.</summary>
    public const string VisualizationTopicFilter = "APR/v2/+/+/visualization";

    private readonly IOptions<MqttOptions> _options;
    private readonly ILogger<MqttRobotStateReader> _logger;

    /// <summary>
    /// Признак подписки на <c>state</c>: у каждого процесса своя роль, состояние обрабатывает
    /// только один из них.
    /// </summary>
    private volatile bool _includeState = true;
    private readonly ConcurrentDictionary<string, RobotSnapshot> _snapshots = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _payloads = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, RobotVisualization> _visualizations = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _visualizationPayloads = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _gate = new(1, 1);

    private IMqttClient? _client;

    /// <summary>
    /// Создает клиент чтения состояний.
    /// </summary>
    /// <param name="options">Параметры <c>Routing:Mqtt</c>.</param>
    /// <param name="logger">Журнал.</param>
    public MqttRobotStateReader(IOptions<MqttOptions> options, ILogger<MqttRobotStateReader> logger)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(logger);

        _options = options;
        _logger = logger;
    }

    /// <summary>Событие нового состояния робота.</summary>
    public event EventHandler<RobotSnapshot>? SnapshotReceived;

    /// <summary>Событие новой визуализации робота.</summary>
    public event EventHandler<RobotVisualization>? VisualizationReceived;

    /// <inheritdoc />
    public RobotVisualization? GetLatest(string serialNumber) =>
        string.IsNullOrWhiteSpace(serialNumber) ? null : _visualizations.GetValueOrDefault(serialNumber);

    /// <summary>Последние тела сообщений <c>state</c> по серийному номеру.</summary>
    /// <summary>
    /// Последние сырые сообщения visualization по всем роботам: серийный номер → JSON.
    /// Формат совпадает с AGVControl, его читает карта.
    /// </summary>
    /// <returns>Словарь серийный номер → исходный JSON visualization.</returns>
    public IReadOnlyDictionary<string, string> GetRawVisualizations() => _visualizationPayloads;

    public string? GetLatestPayload(string serialNumber) =>
        string.IsNullOrWhiteSpace(serialNumber) ? null : _payloads.GetValueOrDefault(serialNumber);

    /// <inheritdoc />
    public Task<RobotSnapshot?> GetLatestAsync(string serialNumber, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(
            string.IsNullOrWhiteSpace(serialNumber) ? null : _snapshots.GetValueOrDefault(serialNumber));
    }

    /// <inheritdoc />
    public Task<RobotSnapshot?> GetLastKnownAsync(string serialNumber, CancellationToken ct) =>
        GetLatestAsync(serialNumber, ct);

    /// <summary>
    /// Обрабатывает сообщение <c>visualization</c>: запоминает позицию и телеметрию.
    /// </summary>
    /// <param name="topic">Топик сообщения.</param>
    /// <param name="payload">Тело в UTF-8.</param>
    /// <returns><c>true</c>, если визуализация сохранена.</returns>
    public bool ProcessVisualizationPayload(string topic, string? payload)
    {
        if (!RobotVisualizationParser.TryParse(payload, out var visualization, out var error) || visualization is null)
        {
            _logger.LogWarning("MQTT: сообщение {Topic} не разобрано: {Error}", topic, error);
            return false;
        }

        _visualizations[visualization.SerialNumber] = visualization;
        if (!string.IsNullOrWhiteSpace(payload))
        {
            _visualizationPayloads[visualization.SerialNumber] = payload!;
        }
        _logger.LogTrace("MQTT: визуализация {Visualization}", RobotVisualizationParser.Describe(visualization));
        VisualizationReceived?.Invoke(this, visualization);
        return true;
    }

    /// <inheritdoc />
    public Task<IReadOnlyCollection<RobotSnapshot>> GetAllAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult<IReadOnlyCollection<RobotSnapshot>>(_snapshots.Values.ToArray());
    }

    /// <inheritdoc />
    public Task<IReadOnlyDictionary<string, DateTimeOffset>> GetLastSeenAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();

        IReadOnlyDictionary<string, DateTimeOffset> seen = _snapshots
            .ToDictionary(pair => pair.Key, pair => pair.Value.ReceivedAt, StringComparer.Ordinal);

        return Task.FromResult(seen);
    }

    /// <summary>
    /// Подключается к брокеру и подписывается на состояние роботов; при обрыве переподключается.
    /// </summary>
    /// <param name="ct">Токен остановки.</param>
    /// <returns>Задача цикла подключения.</returns>
    public Task RunAsync(CancellationToken ct) => RunAsync(includeState: true, ct);

    /// <summary>
    /// Подключается к брокеру с выбранным набором подписок; при обрыве переподключается.
    ///
    /// Обработку <c>state</c> должен вести ровно один процесс: иначе два экземпляра пишут
    /// заказы, резервы и историю по одному и тому же сообщению. API подписывается только
    /// на <c>visualization</c> (для визуализации), состояние он читает из таблицы сессий.
    /// </summary>
    /// <param name="includeState">
    /// <c>true</c> - подписка на <c>state</c> и <c>visualization</c>; <c>false</c> - только
    /// на <c>visualization</c>.
    /// </param>
    /// <param name="ct">Токен остановки.</param>
    /// <returns>Задача цикла подключения.</returns>
    public async Task RunAsync(bool includeState, CancellationToken ct)
    {
        _includeState = includeState;

        var options = _options.Value;
        var delay = TimeSpan.FromSeconds(Math.Min(1, options.ReconnectMaxSeconds));
        var maxDelay = TimeSpan.FromSeconds(options.ReconnectMaxSeconds);

        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ConnectAndWaitAsync(options, ct).ConfigureAwait(false);
                delay = TimeSpan.FromSeconds(Math.Min(1, options.ReconnectMaxSeconds));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                _logger.LogWarning(
                    exception,
                    "MQTT {Host}:{Port} недоступен, повтор через {Delay:F0} с",
                    options.Host,
                    options.Port,
                    delay.TotalSeconds);
            }

            if (ct.IsCancellationRequested)
            {
                return;
            }

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            delay = delay < maxDelay ? TimeSpan.FromTicks(Math.Min(delay.Ticks * 2, maxDelay.Ticks)) : maxDelay;
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await DisconnectAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private async Task ConnectAndWaitAsync(MqttOptions options, CancellationToken ct)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_client is not null && _client.IsConnected)
            {
                return;
            }

            var factory = new MqttClientFactory();
            var client = factory.CreateMqttClient();
            client.ApplicationMessageReceivedAsync += OnMessageAsync;

            var builder = new MqttClientOptionsBuilder()
                .WithTcpServer(options.Host, options.Port)
                .WithClientId($"{options.ClientIdPrefix}-{Environment.ProcessId}")
                .WithCleanSession()
                .WithKeepAlivePeriod(TimeSpan.FromSeconds(options.KeepAliveSeconds));

            if (!string.IsNullOrWhiteSpace(options.Username))
            {
                builder = builder.WithCredentials(options.Username, options.Password);
            }

            var clientOptions = builder.Build();
            await client.ConnectAsync(clientOptions, ct).ConfigureAwait(false);

            var subscribeBuilder = new MqttClientSubscribeOptionsBuilder();
            if (_includeState)
            {
                subscribeBuilder = subscribeBuilder.WithTopicFilter(StateTopicFilter);
            }

            var subscribeOptions = subscribeBuilder
                .WithTopicFilter(VisualizationTopicFilter)
                .Build();
            await client.SubscribeAsync(subscribeOptions, ct).ConfigureAwait(false);

            _client = client;
            _logger.LogInformation(
                "MQTT подключен: {Host}:{Port}, подписка {Topic}{Visualization}",
                options.Host,
                options.Port,
                _includeState ? StateTopicFilter : VisualizationTopicFilter,
                _includeState ? $" и {VisualizationTopicFilter}" : string.Empty);

            while (!ct.IsCancellationRequested && client.IsConnected)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), ct).ConfigureAwait(false);
            }

            if (!client.IsConnected)
            {
                _logger.LogWarning("MQTT: соединение с {Host}:{Port} потеряно", options.Host, options.Port);
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Обрабатывает полученное сообщение <c>state</c>: разбирает и запоминает снимок.
    /// Битое сообщение не сохраняется и попадает в журнал предупреждением.
    /// </summary>
    /// <param name="topic">Топик сообщения.</param>
    /// <param name="payload">Тело сообщения в UTF-8.</param>
    /// <returns><c>true</c>, если снимок сохранен.</returns>
    public bool ProcessPayload(string topic, string? payload)
    {
        if (!RobotStateParser.TryParse(payload, out var snapshot, out var error) || snapshot is null)
        {
            _logger.LogWarning("MQTT: сообщение {Topic} не разобрано: {Error}", topic, error);
            return false;
        }

        _snapshots[snapshot.SerialNumber] = snapshot;
        if (payload is not null)
        {
            _payloads[snapshot.SerialNumber] = payload;
        }

        _logger.LogDebug("MQTT: состояние {State}", RobotStateParser.Describe(snapshot));
        SnapshotReceived?.Invoke(this, snapshot);
        return true;
    }

    private Task OnMessageAsync(MqttApplicationMessageReceivedEventArgs args)
    {
        var payload = args.ApplicationMessage.Payload.Length == 0
            ? null
            : Encoding.UTF8.GetString(System.Buffers.BuffersExtensions.ToArray(args.ApplicationMessage.Payload));

        if (args.ApplicationMessage.Topic.EndsWith("/visualization", StringComparison.Ordinal))
        {
            ProcessVisualizationPayload(args.ApplicationMessage.Topic, payload);
            return Task.CompletedTask;
        }

        ProcessPayload(args.ApplicationMessage.Topic, payload);
        return Task.CompletedTask;
    }

    private async Task DisconnectAsync()
    {
        if (_client is null)
        {
            return;
        }

        try
        {
            if (_client.IsConnected)
            {
                await _client.DisconnectAsync().ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            _logger.LogWarning(exception, "MQTT: не удалось корректно отключиться");
        }
        finally
        {
            _client.ApplicationMessageReceivedAsync -= OnMessageAsync;
            _client.Dispose();
            _client = null;
        }
    }
}
