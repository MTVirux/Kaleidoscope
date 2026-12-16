using System.Globalization;
using System.Text;
using Kaleidoscope.Models.Universalis;

namespace Kaleidoscope.Services.Universalis;

/// <summary>
/// Minimal BSON reader/writer for the Universalis websocket price feed. Universalis sends one BSON
/// document per message (<c>{ event, item, world, listings|sales: [...] }</c>) and expects
/// <c>{ event: "subscribe"|"unsubscribe", channel }</c> back. Kept free of Dalamud and logging so the
/// parsing can be unit-tested; malformed input yields null / empty results instead of throwing.
/// </summary>
public static class UniversalisBsonParser
{
    private const byte TypeDouble   = 0x01;
    private const byte TypeString   = 0x02;
    private const byte TypeDocument = 0x03;
    private const byte TypeArray    = 0x04;
    private const byte TypeBinary   = 0x05;
    private const byte TypeBoolean  = 0x08;
    private const byte TypeDateTime = 0x09;
    private const byte TypeNull     = 0x0A;
    private const byte TypeInt32    = 0x10;
    private const byte TypeInt64    = 0x12;

    /// <summary>
    /// Deepest nesting followed. Universalis messages nest two levels (message → listings → listing);
    /// the cap keeps a malformed message from recursing until the stack overflows.
    /// </summary>
    public const int MaxDepth = 16;

    /// <summary>
    /// Reads just the top-level <c>event</c> string without materializing the document, or null if
    /// the message is malformed or has no event.
    /// </summary>
    public static string? ParseEventType(byte[] data)
    {
        try
        {
            // BSON format: int32 (size) + element* + \x00
            if (data.Length < 5) return null;

            var position = 4; // Skip size
            while (position < data.Length - 1)
            {
                var elementType = data[position++];
                if (elementType == 0) break; // End of document

                if (!TryReadCString(data, ref position, out var fieldName)) return null;

                if (fieldName == "event" && elementType == TypeString)
                    return TryReadString(data, position, out var value, out _) ? value : null;

                position = SkipElement(data, position, elementType);
                if (position < 0) return null;
            }
        }
        catch (ArgumentException)
        {
            // Malformed length fields; treat as an unreadable message.
        }

        return null;
    }

    /// <summary>
    /// Returns the position just past an element's value, or -1 for an unknown type or a value that
    /// runs past the end of the buffer.
    /// </summary>
    public static int SkipElement(byte[] data, int position, byte elementType)
    {
        long next; // long so a huge length field can't wrap around
        switch (elementType)
        {
            case TypeDouble:
                next = position + 8;
                break;
            case TypeString:
            case 0x0D: // JavaScript
            case 0x0E: // Symbol (deprecated)
                if (position + 4 > data.Length) return -1;
                next = position + 4L + BitConverter.ToInt32(data, position);
                break;
            case TypeDocument:
            case TypeArray:
                if (position + 4 > data.Length) return -1;
                next = (long)position + BitConverter.ToInt32(data, position);
                break;
            case TypeBinary:
                if (position + 4 > data.Length) return -1;
                next = position + 5L + BitConverter.ToInt32(data, position);
                break;
            case 0x06: // Undefined (deprecated)
            case TypeNull:
                next = position;
                break;
            case 0x07: // ObjectId
                next = position + 12;
                break;
            case TypeBoolean:
                next = position + 1;
                break;
            case 0x09: // DateTime
            case 0x11: // Timestamp
            case TypeInt64:
                next = position + 8;
                break;
            case TypeInt32:
                next = position + 4;
                break;
            default:
                return -1;
        }

        return next < position || next > data.Length ? -1 : (int)next;
    }

    /// <summary>
    /// Parses a BSON document into field → value. Strings, booleans, int32/int64, doubles, UTC
    /// datetimes (as <see cref="DateTime"/>) and null are kept; nested documents become dictionaries
    /// and arrays become lists. Other types are skipped (null). Returns null for a buffer too short to be a document; stops at the first
    /// malformed element and returns the fields read so far.
    /// </summary>
    public static Dictionary<string, object?>? ParseDocument(byte[] data)
        => ParseDocument(data, depth: 0);

    private static Dictionary<string, object?>? ParseDocument(byte[] data, int depth)
    {
        if (data.Length < 5) return null;
        var result = new Dictionary<string, object?>();

        try
        {
            var position = 4; // Skip document size
            while (position < data.Length - 1)
            {
                var elementType = data[position++];
                if (elementType == 0) break;

                if (!TryReadCString(data, ref position, out var fieldName)) break;
                if (!TryParseValue(data, position, elementType, depth, out var value, out var newPosition)) break;

                result[fieldName] = value;
                position = newPosition;
            }
        }
        catch (ArgumentException)
        {
            // Malformed length fields; keep what was read.
        }

        return result;
    }

    private static bool TryParseValue(byte[] data, int position, byte elementType, int depth, out object? value, out int newPosition)
    {
        value = null;
        newPosition = -1;

        switch (elementType)
        {
            case TypeDouble:
                if (position + 8 > data.Length) return false;
                value = BitConverter.ToDouble(data, position);
                newPosition = position + 8;
                return true;

            case TypeString:
                if (!TryReadString(data, position, out var str, out newPosition)) return false;
                value = str;
                return true;

            case TypeDocument:
            case TypeArray:
            {
                if (position + 4 > data.Length) return false;
                var docLen = BitConverter.ToInt32(data, position);
                if (docLen < 5 || docLen > data.Length - position) return false;
                newPosition = position + docLen;
                if (depth >= MaxDepth) return true; // too deep: skip the value, keep the field as null
                var doc = ParseDocument(data.AsSpan(position, docLen).ToArray(), depth + 1);
                // BSON arrays are documents keyed "0", "1", ... in order.
                value = elementType == TypeArray ? doc?.Values.ToList() : doc;
                return true;
            }

            case TypeBoolean:
                if (position + 1 > data.Length) return false;
                value = data[position] != 0;
                newPosition = position + 1;
                return true;

            case TypeDateTime: // int64 ms since the Unix epoch
                if (position + 8 > data.Length) return false;
                value = FromUnixMilliseconds(BitConverter.ToInt64(data, position));
                newPosition = position + 8;
                return true;

            case TypeInt32:
                if (position + 4 > data.Length) return false;
                value = BitConverter.ToInt32(data, position);
                newPosition = position + 4;
                return true;

            case TypeInt64:
                if (position + 8 > data.Length) return false;
                value = BitConverter.ToInt64(data, position);
                newPosition = position + 8;
                return true;

            case TypeNull:
                newPosition = position;
                return true;

            default:
                newPosition = SkipElement(data, position, elementType);
                return newPosition >= 0;
        }
    }

    private static bool TryReadCString(byte[] data, ref int position, out string value)
    {
        var start = position;
        while (position < data.Length && data[position] != 0) position++;
        if (position >= data.Length)
        {
            value = string.Empty;
            return false;
        }

        value = Encoding.UTF8.GetString(data, start, position - start);
        position++; // Skip null terminator
        return true;
    }

    /// <summary>BSON string: int32 byte length (including the trailing NUL) + UTF-8 bytes + NUL.</summary>
    private static bool TryReadString(byte[] data, int position, out string value, out int newPosition)
    {
        value = string.Empty;
        newPosition = -1;
        if (position + 4 > data.Length) return false;

        var length = BitConverter.ToInt32(data, position);
        if (length < 1 || length > data.Length - position - 4) return false;

        value = Encoding.UTF8.GetString(data, position + 4, length - 1);
        newPosition = position + 4 + length;
        return true;
    }

    /// <summary>
    /// Integer field as int. int64 and double values are clamped to the int range instead of wrapping,
    /// so an oversized total can't turn negative. Missing or non-numeric fields read as 0.
    /// </summary>
    public static int GetInt(Dictionary<string, object?>? dict, string field)
    {
        if (dict == null || !dict.TryGetValue(field, out var val)) return 0;
        return val switch
        {
            int i => i,
            long l => (int)Math.Clamp(l, int.MinValue, int.MaxValue),
            double d when double.IsNaN(d) => 0,
            double d => (int)Math.Clamp(d, int.MinValue, int.MaxValue),
            _ => 0,
        };
    }

    /// <summary>String field; numbers are converted (invariant culture) so numeric IDs still read.</summary>
    public static string? GetString(Dictionary<string, object?>? dict, string field)
    {
        if (dict == null || !dict.TryGetValue(field, out var val)) return null;
        return val switch
        {
            string s => s,
            int or long or double => Convert.ToString(val, CultureInfo.InvariantCulture),
            _ => null,
        };
    }

    public static bool GetBool(Dictionary<string, object?>? dict, string field)
        => dict != null && dict.TryGetValue(field, out var val) && val is true;

    public static List<Dictionary<string, object?>>? GetDocumentArray(Dictionary<string, object?>? dict, string field)
    {
        if (dict == null || !dict.TryGetValue(field, out var val)) return null;
        return val is List<object?> list ? list.OfType<Dictionary<string, object?>>().ToList() : null;
    }

    /// <summary>
    /// Turns a listings/add, listings/remove or sales/add message into feed entries, one per listing
    /// or sale. Unknown events and malformed messages yield an empty list.
    /// </summary>
    public static List<PriceFeedEntry> ParseFeedEntries(byte[] data, string eventType, DateTime receivedAt)
    {
        var entries = new List<PriceFeedEntry>();

        var (arrayField, label) = eventType switch
        {
            UniversalisSocketEvents.ListingsAdd    => ("listings", "Listing Added"),
            UniversalisSocketEvents.ListingsRemove => ("listings", "Listing Removed"),
            UniversalisSocketEvents.SalesAdd       => ("sales", "Sale"),
            _                                      => (null, null),
        };
        if (arrayField == null) return entries;

        var parsed = ParseDocument(data);
        if (parsed == null) return entries;

        var itemId = GetInt(parsed, "item");
        var worldId = GetInt(parsed, "world");

        var elements = GetDocumentArray(parsed, arrayField);
        if (elements == null) return entries;

        var isSale = eventType == UniversalisSocketEvents.SalesAdd;
        foreach (var element in elements)
        {
            entries.Add(new PriceFeedEntry
            {
                ReceivedAt   = receivedAt,
                SaleTime     = isSale ? GetSaleTime(element, receivedAt) : receivedAt,
                EventType    = label!,
                ItemId       = itemId,
                WorldId      = worldId,
                WorldName    = GetString(element, "worldName"),
                ListingId    = isSale ? null : GetString(element, "listingID"),
                PricePerUnit = GetInt(element, "pricePerUnit"),
                Quantity     = GetInt(element, "quantity"),
                IsHq         = GetBool(element, "hq"),
                Total        = GetInt(element, "total"),
                RetainerName = isSale ? null : GetString(element, "retainerName"),
                BuyerName    = isSale ? GetString(element, "buyerName") : null,
                OnMannequin  = isSale && GetBool(element, "onMannequin"),
            });
        }

        return entries;
    }

    /// <summary>
    /// When a sale happened: its <c>timestamp</c> (Unix seconds, milliseconds or a BSON datetime),
    /// falling back to <paramref name="now"/> when missing or invalid and never later than it.
    /// </summary>
    public static DateTime GetSaleTime(Dictionary<string, object?> sale, DateTime now)
    {
        sale.TryGetValue("timestamp", out var value);
        DateTime? time = value switch
        {
            DateTime dt => dt,
            int i => FromUnixTimestamp(i),
            long l => FromUnixTimestamp(l),
            double d when !double.IsNaN(d) => FromUnixTimestamp((long)Math.Clamp(d, long.MinValue, long.MaxValue)),
            _ => null,
        };

        if (time is not { } t || t <= DateTime.UnixEpoch)
            return now;
        return t > now ? now : t;
    }

    // Universalis sends seconds, but values this large can only be milliseconds.
    private static DateTime? FromUnixTimestamp(long value)
    {
        if (value <= 0) return null;
        return FromUnixMilliseconds(value > 100_000_000_000 ? value : value * 1000);
    }

    private static DateTime? FromUnixMilliseconds(long ms)
    {
        try { return DateTime.UnixEpoch.AddMilliseconds(ms); }
        catch (ArgumentOutOfRangeException) { return null; }
    }

    /// <summary>Builds a <c>{ event, channel }</c> document for subscribe / unsubscribe.</summary>
    public static byte[] CreateMessage(string eventType, string channel)
    {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);

        var eventBytes = Encoding.UTF8.GetBytes(eventType);
        var channelBytes = Encoding.UTF8.GetBytes(channel);

        // 4 (size) + [1 (type) + "event\0" + 4 (strlen) + bytes + \0] + [1 + "channel\0" + 4 + bytes + \0] + 1 (end)
        var size = 4 + 1 + 6 + 4 + eventBytes.Length + 1 + 1 + 8 + 4 + channelBytes.Length + 1 + 1;

        writer.Write(size);
        WriteStringElement(writer, "event", eventBytes);
        WriteStringElement(writer, "channel", channelBytes);
        writer.Write((byte)0);

        return ms.ToArray();
    }

    private static void WriteStringElement(BinaryWriter writer, string name, byte[] valueBytes)
    {
        writer.Write(TypeString);
        writer.Write(Encoding.UTF8.GetBytes(name));
        writer.Write((byte)0);
        writer.Write(valueBytes.Length + 1);
        writer.Write(valueBytes);
        writer.Write((byte)0);
    }
}
