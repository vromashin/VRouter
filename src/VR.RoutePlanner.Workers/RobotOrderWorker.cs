using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using VR.RoutePlanner.Application.Legacy;
using VR.RoutePlanner.Application.Robots;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Legacy;
using VR.RoutePlanner.Infrastructure.Mqtt;
using System.Collections.Concurrent;

namespace VR.RoutePlanner.Workers;

/// <summary>
/// Ведение заказов: восстановление после рестарта, обновление статуса по <c>state</c>
/// и проверка таймаутов. Включается вместе с чтением MQTT.
/// </summary>
public sealed class RobotOrderWorker : BackgroundService
{
    private static readonly TimeSpan Tick = TimeSpan.FromSeconds(2);

    private readonly RobotOrderService _orders;
    private readonly RobotSessionService _sessions;
    private readonly MqttRobotStateReader _reader;
    private readonly ILegacyAgvStateWriter _legacy;
    private readonly RobotVisualizationWriter _visualizations;
    private readonly IOptions<LegacyOptions> _legacyOptions;
    private readonly ILogger<RobotOrderWorker> _logger;
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _serialGates =
        new(StringComparer.Ordinal);

    /// <summary>Очередь состояния роботов: по одному обработчику на робота, порядок FIFO.</summary>
    private RobotStateQueue<RobotSnapshot>? _stateQueue;

    /// <summary>
    /// Создает сервис ведения заказов.
    /// </summary>
    /// <param name="orders">Сервис заказов.</param>
    /// <param name="sessions">Запись состояния роботов в базу.</param>
    /// <param name="reader">Чтение состояния роботов.</param>
    /// <param name="legacy">Запись состояния в legacy-таблицу.</param>
    /// <param name="visualizations">Запись живой позиции из visualization.</param>
    /// <param name="legacyOptions">Параметры <c>Legacy</c>.</param>
    /// <param name="logger">Журнал.</param>
    public RobotOrderWorker(
        RobotOrderService orders,
        RobotSessionService sessions,
        MqttRobotStateReader reader,
        ILegacyAgvStateWriter legacy,
        RobotVisualizationWriter visualizations,
        IOptions<LegacyOptions> legacyOptions,
        ILogger<RobotOrderWorker> logger)
    {
        ArgumentNullException.ThrowIfNull(orders);
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(visualizations);
        ArgumentNullException.ThrowIfNull(logger);

        _orders = orders;
        _sessions = sessions;
        _reader = reader;
        _legacy = legacy;
        _visualizations = visualizations;
        _legacyOptions = legacyOptions;
        _logger = logger;
    }

    /// <inheritdoc />
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Состояние одного робота обрабатывается по одному и в порядке поступления:
        // иначе более старый снимок ложится в базу последним и откатывает прогресс.
        _stateQueue = new RobotStateQueue<RobotSnapshot>(
            snapshot => snapshot.SerialNumber,
            ProcessSnapshotAsync,
            stoppingToken);

        _reader.SnapshotReceived += OnSnapshotReceived;
        _reader.VisualizationReceived += OnVisualizationReceived;

        try
        {
            await RecoverAsync(stoppingToken).ConfigureAwait(false);

            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    await _orders.CheckTimeoutsAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Ошибка проверки таймаутов заказов");
                }

                await Task.Delay(Tick, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // штатная остановка
        }
        finally
        {
            _reader.SnapshotReceived -= OnSnapshotReceived;
            _reader.VisualizationReceived -= OnVisualizationReceived;

            if (_stateQueue is not null)
            {
                await _stateQueue.DisposeAsync().ConfigureAwait(false);
                _stateQueue = null;
            }
        }
    }

    private async Task RecoverAsync(CancellationToken ct)
    {
        try
        {
            var failed = await _orders.RecoverAsync(ct).ConfigureAwait(false);
            _logger.LogInformation("Заказы после рестарта: провалено {Failed}", failed);
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Ошибка восстановления заказов");
        }
    }

    private void OnVisualizationReceived(object? sender, RobotVisualization visualization)
    {
        _ = Task.Run(
            async () =>
            {
                try
                {
                    await _visualizations.WriteAsync(visualization, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception exception)
                {
                    _logger.LogError(exception, "Ошибка записи позиции робота {Serial}", visualization.SerialNumber);
                }
            });
    }

    private void OnSnapshotReceived(object? sender, Application.Robots.RobotSnapshot snapshot)
    {
        // Порядок сообщений одного робота сохраняет очередь: отдельная задача на каждое
        // сообщение могла прийти в обработку не по порядку.
        _stateQueue?.Enqueue(snapshot);
    }

    private async Task ProcessSnapshotAsync(
        Application.Robots.RobotSnapshot snapshot,
        CancellationToken ct)
    {
        // Сериализация по роботу: два state подряд не должны переставлять запись сессии,
        // статус заказа и legacy-строку (риск Р-4). Автомат заказа сериализует себя сам.
        var gate = _serialGates.GetOrAdd(snapshot.SerialNumber, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var payload = _reader.GetLatestPayload(snapshot.SerialNumber);
            await _sessions.SaveAsync(snapshot, payload, ct).ConfigureAwait(false);
            var status = await _orders.ApplyStateAsync(snapshot, ct).ConfigureAwait(false);
            if (_legacyOptions.Value.WriteAgvsEnabled)
            {
                // В Agvs пишется только заказ в работе: после Completed/Cancelled/Failed
                // ссылка очищается, иначе карта показывает робота занятым закрытым заказом.
                var current = status is not null && RobotOrderStatuses.IsActive(status.Status)
                    ? status.OrderId
                    : null;

                await _legacy
                    .ApplyAsync(snapshot, current, ct)
                    .ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // штатная остановка
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Ошибка обновления заказа по state робота {Serial}", snapshot.SerialNumber);
        }
        finally
        {
            gate.Release();
        }
    }
}
