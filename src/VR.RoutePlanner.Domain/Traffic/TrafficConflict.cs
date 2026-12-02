namespace VR.RoutePlanner.Domain.Traffic;

/// <summary>
/// Строка матрицы конфликтов: пара ресурсов, которые нельзя занимать одновременно
/// в разных направлениях. Хранится в <c>vrt_TrafficConflict</c>.
/// Пара упорядочена по возрастанию идентификатора: <see cref="FirstResourceId"/> меньше
/// либо равен <see cref="SecondResourceId"/>. Для направленного ресурса с движением в обе
/// стороны оба поля равны его идентификатору: ресурс конфликтует сам с собой по направлению.
/// </summary>
/// <param name="Id">Идентификатор строки, детерминированно выводится из версии карты и пары.</param>
/// <param name="FirstResourceId">Идентификатор первого ресурса пары.</param>
/// <param name="SecondResourceId">Идентификатор второго ресурса пары.</param>
/// <param name="Kind">Вид конфликта.</param>
/// <param name="CreatedAt">Момент записи. Заполняется при сохранении.</param>
public sealed record TrafficConflict(
    Guid Id,
    Guid FirstResourceId,
    Guid SecondResourceId,
    TrafficConflictKind Kind,
    DateTimeOffset? CreatedAt = null);
