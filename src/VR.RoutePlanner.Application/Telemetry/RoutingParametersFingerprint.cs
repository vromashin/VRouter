using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using VR.RoutePlanner.Application.Configuration;

namespace VR.RoutePlanner.Application.Telemetry;

/// <summary>
/// Хеш параметров маршрутизации для <c>vrt_TelemetryOrder.ParametersHash</c>. В хеш входят
/// параметры, которые меняют сам маршрут: стоимость и штрафы поворотов <c>Routing:Cost</c>,
/// горизонты <c>Routing</c>, выдача участками <c>Routing:Segments</c>, резервирование
/// <c>Routing:Reservation</c>, а также версия сборки. Параметры телеметрии (веса метрики,
/// срок хранения, предел альтернатив) в хеш не входят: они не влияют на маршрут.
/// </summary>
public static class RoutingParametersFingerprint
{
    /// <summary>Длина хеша в шестнадцатеричных символах: SHA-256.</summary>
    public const int HashLength = 64;

    /// <summary>
    /// Считает хеш параметров маршрутизации. Одинаковая конфигурация дает одинаковый хеш,
    /// изменение любого из параметров или версии сборки меняет хеш.
    /// </summary>
    /// <param name="routing">Параметры <c>Routing</c>; <c>null</c> означает параметры по умолчанию.</param>
    /// <param name="reservation">Параметры <c>Routing:Reservation</c>; <c>null</c> означает параметры по умолчанию.</param>
    /// <param name="algorithmVersion">Версия сборки, посчитавшей маршрут.</param>
    /// <returns>Шестнадцатеричный SHA-256 в нижнем регистре, 64 символа.</returns>
    public static string Compute(
        RoutePlannerOptions? routing,
        ReservationOptions? reservation,
        string? algorithmVersion)
    {
        routing ??= new RoutePlannerOptions();
        reservation ??= new ReservationOptions();
        var cost = routing.Cost;
        var segments = routing.Segments;
        var text = new StringBuilder();

        Add(text, "version", algorithmVersion);
        Add(text, "reservationHorizonSeconds", routing.ReservationHorizonSeconds);
        Add(text, "releaseHorizonNodes", routing.ReleaseHorizonNodes);
        Add(text, "releaseHorizonSeconds", routing.ReleaseHorizonSeconds);

        Add(text, "cost.turnPenaltySeconds", cost?.TurnPenaltySeconds);
        Add(text, "cost.backwardPenaltySeconds", cost?.BackwardPenaltySeconds);
        Add(text, "cost.clearanceWeight", cost?.ClearanceWeight);
        Add(text, "cost.clearanceFloorMeters", cost?.ClearanceFloorMeters);
        Add(text, "cost.lengthWeight", cost?.LengthWeight);
        Add(text, "cost.narrowClearanceMeters", cost?.NarrowClearanceMeters);
        Add(text, "cost.safeClearanceMeters", cost?.SafeClearanceMeters);
        Add(text, "cost.safetyOverrideRatio", cost?.SafetyOverrideRatio);
        Add(text, "cost.loadSpeedFactor", cost?.LoadSpeedFactor);
        Add(text, "cost.profileTopSpeedMetersPerSecond", cost?.ProfileTopSpeedMetersPerSecond);

        Add(text, "segments.enabled", segments?.Enabled);
        Add(text, "segments.horizonSeconds", segments?.HorizonSeconds);
        Add(text, "segments.extendAtPercent", segments?.ExtendAtPercent);
        Add(text, "segments.maxSegmentsPerOrder", segments?.MaxSegmentsPerOrder);
        Add(text, "segments.detourPenaltySeconds", segments?.DetourPenaltySeconds);

        Add(text, "reservation.headwaySeconds", reservation?.HeadwaySeconds);
        Add(text, "reservation.reservedExpirySeconds", reservation?.ReservedExpirySeconds);
        Add(text, "reservation.occupiedExpirySeconds", reservation?.OccupiedExpirySeconds);
        Add(text, "reservation.historyEnabled", reservation?.HistoryEnabled);
        Add(text, "reservation.sweepSeconds", reservation?.SweepSeconds);
        Add(text, "reservation.deadlockRetryCount", reservation?.DeadlockRetryCount);
        Add(text, "reservation.deadlockRetryDelayMs", reservation?.DeadlockRetryDelayMs);

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString()));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void Add(StringBuilder text, string name, string? value)
    {
        if (text.Length > 0)
        {
            text.Append('|');
        }

        text.Append(name).Append('=').Append(value ?? "-");
    }

    private static void Add(StringBuilder text, string name, double? value) =>
        Add(text, name, value?.ToString("R", CultureInfo.InvariantCulture));

    private static void Add(StringBuilder text, string name, int? value) =>
        Add(text, name, value?.ToString(CultureInfo.InvariantCulture));

    private static void Add(StringBuilder text, string name, bool? value) =>
        Add(text, name, value is null ? null : (value.Value ? "true" : "false"));
}
