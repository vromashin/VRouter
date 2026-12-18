using VR.RoutePlanner.Application.Evacuation;
using VR.RoutePlanner.Infrastructure.Legacy;

namespace VR.RoutePlanner.Infrastructure.Evacuation;

/// <summary>
/// Чтение признака груза для допуска к эвакуации из легаси-таблицы <c>Agvs</c>
/// (только чтение, без изменения таблицы).
/// </summary>
public sealed class EvacuationLoadReader : IEvacuationLoadReader
{
    private readonly ILegacyAgvRepository _agvs;

    /// <summary>Создает читатель.</summary>
    /// <param name="agvs">Репозиторий легаси-роботов.</param>
    public EvacuationLoadReader(ILegacyAgvRepository agvs)
    {
        ArgumentNullException.ThrowIfNull(agvs);
        _agvs = agvs;
    }

    /// <inheritdoc />
    public async Task<IReadOnlySet<string>> GetLoadedRobotsAsync(DateTimeOffset now, CancellationToken ct)
    {
        // Признак груза неизвестен, если легаси-таблица недоступна: запрещаем эвакуацию.
        // Читатель обязан завершиться ошибкой, а не возвращать пустое множество (fail closed).
        var result = new HashSet<string>(StringComparer.Ordinal);
        var rows = await _agvs.ListAsync(ct).ConfigureAwait(false);
        foreach (var row in rows)
        {
            if (row.HasLoad && !string.IsNullOrWhiteSpace(row.SerialNumber))
            {
                result.Add(row.SerialNumber);
            }
        }

        return result;
    }
}
