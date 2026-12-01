using Confluent.Kafka;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Infrastructure.Legacy;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Подставной публикатор событий задач: запоминает тела событий в <c>tasks-events</c>.
/// </summary>
internal sealed class FakeTaskEventPublisher : ITaskEventPublisher
{
    private readonly object _gate = new();

    /// <summary>Тела опубликованных событий в порядке публикации.</summary>
    public List<string> Payloads { get; } = [];

    public Task PublishAsync(object payload, CancellationToken ct)
    {
        var body = System.Text.Json.JsonSerializer.Serialize(payload);
        lock (_gate)
        {
            Payloads.Add(body);
        }

        return Task.CompletedTask;
    }
}

/// <summary>
/// Подставное чтение legacy-таблицы <c>Agvs</c>: строки задает тест.
/// </summary>
internal sealed class FakeAgvRepository : ILegacyAgvRepository
{
    /// <summary>Строки таблицы <c>Agvs</c>.</summary>
    public List<LegacyAgvRecord> Rows { get; } = [];

    public Task<IReadOnlyList<LegacyAgvRecord>> ListAsync(CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<LegacyAgvRecord>>(Rows.ToList());

    public Task<LegacyAgvRecord?> FindAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(Rows.FirstOrDefault(row => row.Id == id));

    /// <summary>Добавляет робота в таблицу.</summary>
    /// <param name="serialNumber">Серийный номер.</param>
    /// <param name="x">Координата X, метры.</param>
    /// <param name="y">Координата Y, метры.</param>
    /// <param name="hasLoad">Робот везет груз.</param>
    /// <param name="connectionState">Состояние связи.</param>
    /// <returns>Добавленная строка.</returns>
    public LegacyAgvRecord Add(
        string serialNumber,
        double x,
        double y,
        bool hasLoad = false,
        string? connectionState = "ONLINE")
    {
        var row = new LegacyAgvRecord
        {
            Id = Guid.NewGuid(),
            SerialNumber = serialNumber,
            ConnectionState = connectionState,
            PositionX = x,
            PositionY = y,
            HasLoad = hasLoad,
            MapId = "801",
        };

        Rows.Add(row);
        return row;
    }
}

/// <summary>
/// Подставное подтверждение офсетов: запоминает коммиты вместо Kafka, брокер для проверки
/// правила «офсет только после итога задачи» не нужен.
/// </summary>
internal sealed class FakeOffsetCommitter : ITaskOffsetCommitter
{
    private readonly object _gate = new();

    /// <summary>Офсеты всех коммитов в порядке подтверждения.</summary>
    public List<TopicPartitionOffset> Committed { get; } = [];

    /// <summary>Сколько раз вызывался коммит.</summary>
    public int Commits { get; private set; }

    public void Commit(IReadOnlyList<TopicPartitionOffset> offsets)
    {
        lock (_gate)
        {
            Commits++;
            Committed.AddRange(offsets);
        }
    }
}