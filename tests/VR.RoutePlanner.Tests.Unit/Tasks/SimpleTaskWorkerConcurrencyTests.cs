using System.Text.Json;
using Confluent.Kafka;
using VR.RoutePlanner.Domain.Robots;
using VR.RoutePlanner.Infrastructure.Kafka;
using VR.RoutePlanner.Tests.Unit.Robots;
using Xunit;

namespace VR.RoutePlanner.Tests.Unit.Tasks;

/// <summary>
/// Одновременность циклов чтения и выдачи (О-6). Цикл чтения блокирует поток на
/// <c>Consume</c>, поэтому диспетчер обязан работать, пока чтение ждет следующее сообщение.
/// Без этого задачи копятся в очереди и не выдаются ни одной.
/// </summary>
public sealed class SimpleTaskWorkerConcurrencyTests
{
    [Fact]
    public async Task ConsumeBlocked_DispatcherIssuesTaskFromQueue()
    {
        var stand = new WorkerStand();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var consumer = new BlockingConsumer(TaskPayload("T-1"));

        // Task.Run вокруг запуска: на старом коде первый цикл выполняется синхронно и держит
        // вызывающий поток, поэтому провал должен быть отказом по сроку, а не зависанием теста.
        var loops = Task.Run(() => stand.Worker.RunLoopsAsync(consumer, cts.Token), cts.Token);

        // Чтение получило сообщение и встало на следующем Consume.
        await WaitAsync(() => consumer.Blocked);

        // Диспетчер за это время выдает задачу единственному свободному роботу.
        await WaitAsync(() => stand.Orders.Snapshot().Count == 1);
        Assert.Equal(0, stand.Queue.Count);
        Assert.Equal("T-1", Assert.Single(stand.Registry.Running()).TaskId);

        await cts.CancelAsync();
        consumer.Release();
        await loops.WaitAsync(TimeSpan.FromSeconds(10));
        await stand.Worker.DrainAsync();

        Assert.DoesNotContain(
            stand.Events.Payloads,
            payload => payload.Contains("\"Failed\"", StringComparison.Ordinal));
    }

    private static async Task WaitAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            if (condition())
            {
                return;
            }

            await Task.Delay(5);
        }

        Assert.Fail("Условие не выполнено за 10 секунд");
    }

    /// <summary>Сообщение задачи WMS: действия подбора и выгрузки.</summary>
    private static string TaskPayload(string taskId)
    {
        var items = new[] { WorkerStand.PickNodeId, WorkerStand.DropNodeId }
            .Select((location, index) => new Dictionary<string, object>
            {
                ["actionOrder"] = index + 1,
                ["location"] = location,
                ["actionType"] = index == 0 ? WmsTaskParser.PickUp : WmsTaskParser.DropOff,
            })
            .ToList();

        var body = new Dictionary<string, object>
        {
            ["taskId"] = taskId,
            ["areaWmsId"] = OrderFixtures.MapId,
            ["priority"] = 0,
            ["actions"] = items,
        };

        return JsonSerializer.Serialize(body);
    }

    /// <summary>
    /// Подставной консьюмер с управляемой блокировкой: первое сообщение отдается сразу,
    /// каждое следующее <c>Consume</c> встает до <see cref="Release"/> или до конца таймаута.
    /// </summary>
    private sealed class BlockingConsumer : IConsumer<string, string>
    {
        private readonly string _payload;
        private readonly ManualResetEventSlim _release = new(false);
        private int _calls;

        public BlockingConsumer(string payload) => _payload = payload;

        /// <summary>Чтение уже стоит на <c>Consume</c> после полученного сообщения.</summary>
        public bool Blocked => Volatile.Read(ref _calls) > 1;

        /// <summary>Снимает блокировку <c>Consume</c>.</summary>
        public void Release() => _release.Set();

        public ConsumeResult<string, string> Consume(TimeSpan timeout)
        {
            var call = Interlocked.Increment(ref _calls);
            if (call == 1)
            {
                return new ConsumeResult<string, string>
                {
                    Topic = "simple-tasks",
                    Partition = new Partition(0),
                    Offset = new Offset(1),
                    Message = new Message<string, string> { Key = "T-1", Value = _payload },
                };
            }

            _release.Wait(timeout);
            return null!;
        }

        public ConsumeResult<string, string> Consume(int millisecondsTimeout) => Consume(TimeSpan.FromMilliseconds(millisecondsTimeout));

        public ConsumeResult<string, string> Consume(CancellationToken cancellationToken = default) => Consume(TimeSpan.FromSeconds(1));

        public void Close()
        {
        }

        public void Dispose() => _release.Dispose();

        public void Subscribe(string topic)
        {
        }

        public void Subscribe(IEnumerable<string> topics)
        {
        }

        public void Unsubscribe()
        {
        }

        public List<string> Subscription { get; } = ["simple-tasks"];

        public List<TopicPartition> Assignment { get; } = [];

        public string MemberId => "test";

        public IConsumerGroupMetadata ConsumerGroupMetadata => throw new NotSupportedException();

        public List<TopicPartitionOffset> Commit() => [];

        public void Commit(IEnumerable<TopicPartitionOffset> offsets)
        {
        }

        public void Commit(ConsumeResult<string, string> result)
        {
        }

        public List<TopicPartitionOffset> Committed(TimeSpan timeout) => [];

        public List<TopicPartitionOffset> Committed(IEnumerable<TopicPartition> partitions, TimeSpan timeout) => [];

        public Offset Position(TopicPartition partition) => Offset.Unset;

        public void Seek(TopicPartitionOffset tpo)
        {
        }

        public void Pause(IEnumerable<TopicPartition> partitions)
        {
        }

        public void Resume(IEnumerable<TopicPartition> partitions)
        {
        }

        public List<TopicPartitionOffset> OffsetsForTimes(IEnumerable<TopicPartitionTimestamp> timestampsToSearch, TimeSpan timeout) => [];

        public WatermarkOffsets GetWatermarkOffsets(TopicPartition topicPartition) => new(Offset.Unset, Offset.Unset);

        public WatermarkOffsets QueryWatermarkOffsets(TopicPartition topicPartition, TimeSpan timeout) => new(Offset.Unset, Offset.Unset);

        public void StoreOffset(ConsumeResult<string, string> result)
        {
        }

        public void StoreOffset(TopicPartitionOffset offset)
        {
        }

        public void Assign(TopicPartition partition)
        {
        }

        public void Assign(TopicPartitionOffset partition)
        {
        }

        public void Assign(IEnumerable<TopicPartitionOffset> partitions)
        {
        }

        public void Assign(IEnumerable<TopicPartition> partitions)
        {
        }

        public void IncrementalAssign(IEnumerable<TopicPartitionOffset> partitions)
        {
        }

        public void IncrementalAssign(IEnumerable<TopicPartition> partitions)
        {
        }

        public void IncrementalAssign(IReadOnlyList<TopicPartitionOffset> partitions)
        {
        }

        public void IncrementalUnassign(IEnumerable<TopicPartition> partitions)
        {
        }

        public void Unassign()
        {
        }

        public string Name => "test-consumer";

        public Handle Handle => throw new NotSupportedException();

        public int AddBrokers(string brokers) => 0;

        public void SetSaslCredentials(string username, string password)
        {
        }
    }
}
