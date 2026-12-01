using Confluent.Kafka;

namespace VR.RoutePlanner.Infrastructure.Kafka;

/// <summary>
/// Офсеты прочитанных задач WMS и подтверждение по партиции. Автокоммит в воркере выключен,
/// поэтому офсет подтверждается только тогда, когда задача получила итог. Подтверждается
/// непрерывная последовательность: если задача вернулась в очередь (О-15), более поздние
/// офсеты той же партиции ждут ее итога, иначе подтверждение позднего потеряло бы ранний.
/// Экземпляр общий для читателя задач и обработчика отмены (О-10): снятая из очереди задача
/// тоже получает итог.
/// </summary>
public sealed class TaskOffsetTracker
{
    private readonly object _gate = new();

    /// <summary>Состояние подтверждения по партициям.</summary>
    private readonly Dictionary<TopicPartition, PartitionState> _partitions = [];

    /// <summary>Офсет, с которого пришла задача: по нему итог задачи подтверждает сообщение.</summary>
    private readonly Dictionary<string, TopicPartitionOffset> _tasks = new(StringComparer.Ordinal);

    /// <summary>Регистрирует прочитанное сообщение как полученное.</summary>
    /// <param name="offset">Офсет сообщения.</param>
    public void Track(TopicPartitionOffset offset)
    {
        lock (_gate)
        {
            State(offset.TopicPartition).Track(offset.Offset.Value);
        }
    }

    /// <summary>Связывает задачу с офсетом ее сообщения: итог задачи подтвердит этот офсет.</summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <param name="offset">Офсет сообщения задачи.</param>
    public void Associate(string taskId, TopicPartitionOffset offset)
    {
        lock (_gate)
        {
            _tasks[taskId] = offset;
        }
    }

    /// <summary>
    /// Отмечает, что задача получила итог: <c>Finished</c>, <c>Failed</c>, <c>Cancelled</c>,
    /// <c>DUPLICATE</c> или <c>QUEUE_TIMEOUT</c>.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns><c>true</c>, если офсет задачи известен и отмечен.</returns>
    public bool Complete(string taskId)
    {
        TopicPartitionOffset? offset;
        lock (_gate)
        {
            if (!_tasks.TryGetValue(taskId, out offset))
            {
                return false;
            }

            _tasks.Remove(taskId);
        }

        return Complete(offset);
    }

    /// <summary>Отмечает офсет как получивший итог: сообщение без задачи (не разобрано, устарело).</summary>
    /// <param name="offset">Офсет сообщения.</param>
    /// <returns><c>true</c>, если офсет отмечен.</returns>
    public bool Complete(TopicPartitionOffset offset)
    {
        lock (_gate)
        {
            var state = State(offset.TopicPartition);
            return state.Complete(offset.Offset.Value);
        }
    }

    /// <summary>
    /// Офсеты, готовые к подтверждению: по партиции — граница непрерывной последовательности
    /// завершенных задач. Подтверждать их надо через <see cref="Confirmed"/>.
    /// </summary>
    /// <returns>Список офсетов к коммиту; пустой, если подтверждать нечего.</returns>
    public IReadOnlyList<TopicPartitionOffset> Pending()
    {
        lock (_gate)
        {
            var pending = new List<TopicPartitionOffset>(_partitions.Count);
            foreach (var (partition, state) in _partitions)
            {
                if (state.Next is { } next && next > state.Floor)
                {
                    pending.Add(new TopicPartitionOffset(partition, new Offset(next)));
                }
            }

            return pending;
        }
    }

    /// <summary>Отмечает офсеты подтвержденными: коммит в Kafka прошел.</summary>
    /// <param name="committed">Офсеты, ушедшие в коммит.</param>
    public void Confirmed(IReadOnlyList<TopicPartitionOffset> committed)
    {
        lock (_gate)
        {
            foreach (var offset in committed)
            {
                if (!_partitions.TryGetValue(offset.TopicPartition, out var state))
                {
                    continue;
                }

                state.Floor = Math.Max(state.Floor, offset.Offset.Value);
            }
        }
    }

    private PartitionState State(TopicPartition partition)
    {
        if (!_partitions.TryGetValue(partition, out var state))
        {
            state = new PartitionState();
            _partitions[partition] = state;
        }

        return state;
    }

    /// <summary>Подтверждение одной партиции: граница и полученные офсеты выше нее.</summary>
    private sealed class PartitionState
    {
        /// <summary>Следующий офсет, который будет подтвержден; <c>null</c> до первого сообщения.</summary>
        public long? Next { get; set; }

        /// <summary>Офсет, до которого партиция уже подтверждена (следующий читаемый).</summary>
        public long Floor { get; set; }

        /// <summary>Полученные офсеты выше <see cref="Next"/>.</summary>
        private HashSet<long> Tracked { get; } = [];

        /// <summary>Полученные офсеты, чьи задачи получили итог.</summary>
        private HashSet<long> Completed { get; } = [];

        /// <summary>Регистрирует офсет полученным; офсеты ниже границы уже подтверждены.</summary>
        /// <param name="offset">Офсет сообщения.</param>
        public void Track(long offset)
        {
            if (Next is null)
            {
                Next = offset;
                Floor = offset;
            }

            if (offset < Next.Value)
            {
                return;
            }

            Tracked.Add(offset);
        }

        /// <summary>Отмечает офсет получившим итог и сдвигает границу по непрерывной последовательности.</summary>
        /// <param name="offset">Офсет сообщения.</param>
        /// <returns><c>true</c>, если офсет отмечен.</returns>
        public bool Complete(long offset)
        {
            Track(offset);
            if (Next is not { } next)
            {
                return false;
            }

            if (offset < next)
            {
                return true;
            }

            Completed.Add(offset);
            while (Next is { } current && Tracked.Contains(current) && Completed.Contains(current))
            {
                Tracked.Remove(current);
                Completed.Remove(current);
                Next = current + 1;
            }

            return true;
        }
    }
}
