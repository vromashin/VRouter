using System.Security.Cryptography;
using System.Text;

namespace VR.RoutePlanner.Infrastructure.Kafka;

/// <summary>
/// Идентификатор заказа задачи WMS (О-7): <c>TSK:&lt;задача&gt;</c> длиной не более
/// <see cref="MaxLength"/> символов — колонка <c>vrt_RobotOrder.OrderId</c> объявлена
/// <c>varchar(32)</c>, значение длиннее роняет сохранение заказа (PostgreSQL 22001).
///
/// GUID-задача кодируется base32 (алфавит Crockford, без <c>I</c>, <c>L</c>, <c>O</c>, <c>U</c>):
/// 16 байт дают 26 символов, с префиксом — 30. Кодирование обратимо, поэтому после рестарта
/// процесса по заказу восстанавливается <c>TaskId</c> и заказ можно досмотреть до конца.
/// Короткая задача остается как есть (<c>TSK:T-1</c>), длинная нестандартная сжимается
/// детерминированным хешем и обратно не восстанавливается.
/// </summary>
internal static class TaskOrderIdCodec
{
    /// <summary>Префикс идентификатора заказа задачи WMS.</summary>
    public const string Prefix = "TSK:";

    /// <summary>Предел длины идентификатора заказа: <c>vrt_RobotOrder.OrderId varchar(32)</c>.</summary>
    public const int MaxLength = 32;

    /// <summary>Символов base32 на 16 байт GUID.</summary>
    public const int GuidBodyLength = 26;

    /// <summary>Длина прежнего формата: <c>"TSK:"</c> + первые 28 hex-символов.</summary>
    private const int LegacyBodyLength = 28;

    /// <summary>Crockford base32: исключены похожие <c>I</c>, <c>L</c>, <c>O</c>, <c>U</c>.</summary>
    private const string Alphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    /// <summary>
    /// Идентификатор заказа задачи: детерминирован по <paramref name="taskId"/>, поэтому
    /// повторная доставка задачи находит прежний заказ и второй не создает.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns>Идентификатор заказа длиной не более <see cref="MaxLength"/>.</returns>
    public static string Encode(string taskId)
    {
        if (Guid.TryParse(taskId, out var guid))
        {
            return Prefix + EncodeGuid(guid);
        }

        var plain = Prefix + taskId;
        return plain.Length <= MaxLength ? plain : EncodeLegacy(taskId);
    }

    /// <summary>
    /// Прежний формат: короткая задача как есть, GUID и длинная задача — первые 28 hex-символов.
    /// Обратно не восстанавливается; нужен только для поиска заказов, созданных до перехода
    /// на base32, чтобы повтор из Kafka не создал второй заказ.
    /// </summary>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns>Идентификатор заказа в прежнем формате.</returns>
    public static string EncodeLegacy(string taskId)
    {
        var plain = Prefix + taskId;
        if (plain.Length <= MaxLength)
        {
            return plain;
        }

        var compact = Guid.TryParse(taskId, out var guid)
            ? guid.ToString("N")
            : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(taskId)));

        return Prefix + compact[..(MaxLength - Prefix.Length)];
    }

    /// <summary>
    /// Восстанавливает <c>TaskId</c> из идентификатора заказа.
    /// </summary>
    /// <param name="orderId">Идентификатор заказа задачи.</param>
    /// <param name="taskId">Идентификатор задачи WMS.</param>
    /// <returns>
    /// <c>true</c>, если задача восстановлена. <c>false</c> для чужих заказов и для заказов
    /// в прежнем формате (обрезанный hex либо хеш): такую задачу закрыть нельзя, но заказ
    /// всё равно досматривается.
    /// </returns>
    public static bool TryDecode(string orderId, out string taskId)
    {
        taskId = string.Empty;
        if (string.IsNullOrEmpty(orderId) || !orderId.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return false;
        }

        var body = orderId[Prefix.Length..];
        if (body.Length == 0)
        {
            return false;
        }

        if (body.Length == GuidBodyLength && TryDecodeGuid(body, out var guid))
        {
            taskId = guid.ToString();
            return true;
        }

        // Прежний формат: 28 hex-символов обрезанного GUID или хеша. TaskId потерян.
        if (body.Length == LegacyBodyLength && body.All(Uri.IsHexDigit))
        {
            return false;
        }

        // Короткая задача хранится в идентификаторе как есть.
        if (orderId.Length <= MaxLength)
        {
            taskId = body;
            return true;
        }

        return false;
    }

    /// <summary>GUID в base32 без префикса: 26 символов.</summary>
    /// <param name="guid">Идентификатор задачи.</param>
    /// <returns>Тело идентификатора заказа.</returns>
    private static string EncodeGuid(Guid guid)
    {
        Span<byte> bytes = stackalloc byte[16];
        guid.TryWriteBytes(bytes);

        var chars = new char[GuidBodyLength];
        var index = 0;
        var buffer = 0;
        var bits = 0;
        foreach (var value in bytes)
        {
            buffer = (buffer << 8) | value;
            bits += 8;
            while (bits >= 5)
            {
                bits -= 5;
                chars[index++] = Alphabet[(buffer >> bits) & 31];
            }
        }

        if (bits > 0)
        {
            chars[index++] = Alphabet[(buffer << (5 - bits)) & 31];
        }

        return new string(chars, 0, index);
    }

    /// <summary>Разбирает 26 символов base32 обратно в GUID.</summary>
    /// <param name="body">Тело идентификатора заказа.</param>
    /// <param name="guid">Восстановленный идентификатор задачи.</param>
    /// <returns><c>true</c>, если тело является base32-кодировкой GUID.</returns>
    private static bool TryDecodeGuid(string body, out Guid guid)
    {
        guid = Guid.Empty;

        Span<byte> bytes = stackalloc byte[16];
        var index = 0;
        var buffer = 0;
        var bits = 0;
        foreach (var symbol in body)
        {
            var value = DecodeSymbol(symbol);
            if (value < 0)
            {
                return false;
            }

            buffer = (buffer << 5) | value;
            bits += 5;
            if (bits < 8)
            {
                continue;
            }

            bits -= 8;
            if (index >= bytes.Length)
            {
                return false;
            }

            bytes[index++] = (byte)((buffer >> bits) & 0xFF);
        }

        // 26 символов несут 130 бит: последние два бита — выравнивание, они нули.
        if (index != bytes.Length || bits != 2 || (buffer & ((1 << bits) - 1)) != 0)
        {
            return false;
        }

        guid = new Guid(bytes);
        return true;
    }

    /// <summary>Значение символа base32; <c>-1</c>, если символ не из алфавита.</summary>
    /// <param name="symbol">Символ тела идентификатора.</param>
    /// <returns>Пять бит значения.</returns>
    private static int DecodeSymbol(char symbol) => char.ToUpperInvariant(symbol) switch
    {
        // Crockford: похожие символы читаются как цифры.
        'O' => 0,
        'I' or 'L' => 1,
        var other => Alphabet.IndexOf(other, StringComparison.Ordinal),
    };
}
