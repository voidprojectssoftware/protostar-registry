using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Protostar.Registry.Api.Telemetry;

/// <summary>Sets resource attributes on every resource of an OTLP export request, protobuf or JSON, replacing any the sender set under those keys.</summary>
/// <remarks>
/// <para>
/// The relay stamps who sent the telemetry (<c>protostar.owner.id</c>, <c>protostar.machine.id</c>) from the caller's credential, so a
/// client cannot claim to be someone else: an attribute the request already carries under a stamped key is removed first, from every
/// resource, even when the registry has no value of its own to put there.
/// </para>
/// <para>
/// The protobuf form is rewritten at the wire level, without generated OTLP types. <c>ExportTraceServiceRequest</c> and
/// <c>ExportLogsServiceRequest</c> are both field 1, repeated, of <c>ResourceSpans</c> or <c>ResourceLogs</c>, whose field 1 is the
/// <c>Resource</c>, whose field 1 is its repeated <c>KeyValue</c> attributes (key field 1, <c>AnyValue</c> field 2, string value
/// field 1). Only those three levels are read. Every other field, the spans and log records included, is copied byte for byte, so
/// a sender's ids, timestamps and fields this build does not know pass through unchanged. Several occurrences of the resource
/// field are merged into one, as protobuf parsers merge them, and the stamped attributes go at its end. Groups (wire types 3 and 4),
/// which OTLP never uses, are refused.
/// </para>
/// </remarks>
public static class OtlpResourceStamp
{
    private const int Varint = 0;
    private const int Fixed64 = 1;
    private const int LengthDelimited = 2;
    private const int Fixed32 = 5;

    /// <summary>Rewrites a protobuf export request with <paramref name="stamps"/> on every resource.</summary>
    /// <param name="request">The request's bytes, uncompressed.</param>
    /// <param name="stamps">The attributes to set; one whose value is <c>null</c> is only removed.</param>
    /// <param name="stamped">The rewritten request; empty when the result is <c>false</c>.</param>
    /// <param name="resources">How many resources (<c>ResourceSpans</c> or <c>ResourceLogs</c>) the request held.</param>
    /// <returns><c>false</c> when <paramref name="request"/> is not well-formed protobuf at the levels read.</returns>
    public static bool TryStampProtobuf(ReadOnlySpan<byte> request, IReadOnlyList<KeyValuePair<string, string?>> stamps, out byte[] stamped, out int resources)
    {
        stamped = [];
        resources = 0;
        var keys = stamps.Select(s => Encoding.UTF8.GetBytes(s.Key)).ToList();
        var output = new ArrayBufferWriter<byte>(request.Length + 64 * stamps.Count + 16);
        var position = 0;
        while (position < request.Length)
        {
            var start = position;
            if (!TryReadField(request, ref position, out var field, out var wireType, out var payloadStart, out var payloadLength))
                return false;
            if (field == 1 && wireType == LengthDelimited)
            {
                if (!TryStampGroup(request.Slice(payloadStart, payloadLength), keys, stamps, out var group))
                    return false;
                WriteLengthDelimited(output, 1, group);
                resources++;
            }
            else
            {
                output.Write(request[start..position]);
            }
        }

        stamped = output.WrittenSpan.ToArray();
        return true;
    }

    /// <summary>Rewrites an OTLP JSON export request with <paramref name="stamps"/> on every resource.</summary>
    /// <param name="request">The request's UTF-8 bytes, uncompressed.</param>
    /// <param name="groups">The top-level array: <c>resourceSpans</c> or <c>resourceLogs</c>.</param>
    /// <param name="stamps">The attributes to set; one whose value is <c>null</c> is only removed.</param>
    /// <param name="stamped">The rewritten request; empty when the result is <c>false</c>.</param>
    /// <param name="resources">How many entries <paramref name="groups"/> held.</param>
    /// <returns><c>false</c> when <paramref name="request"/> is not JSON shaped as an OTLP export request at the levels read.</returns>
    public static bool TryStampJson(ReadOnlySpan<byte> request, string groups, IReadOnlyList<KeyValuePair<string, string?>> stamps, out byte[] stamped, out int resources)
    {
        stamped = [];
        resources = 0;
        JsonNode? root;
        try
        {
            root = JsonNode.Parse(request);
        }
        catch (JsonException)
        {
            return false;
        }

        if (root is not JsonObject document)
            return false;

        if (document[groups] is { } listed)
        {
            if (listed is not JsonArray array)
                return false;
            foreach (var item in array)
            {
                if (item is not JsonObject group || !TryStampJsonGroup(group, stamps))
                    return false;
                resources++;
            }
        }

        stamped = JsonSerializer.SerializeToUtf8Bytes(document);
        return true;
    }

    private static bool TryStampJsonGroup(JsonObject group, IReadOnlyList<KeyValuePair<string, string?>> stamps)
    {
        if (group["resource"] is not JsonObject resource)
        {
            if (group["resource"] is not null)
                return false;
            resource = new JsonObject();
            group["resource"] = resource;
        }

        if (resource["attributes"] is not JsonArray attributes)
        {
            if (resource["attributes"] is not null)
                return false;
            attributes = new JsonArray();
            resource["attributes"] = attributes;
        }

        for (var i = attributes.Count - 1; i >= 0; i--)
        {
            if (attributes[i] is JsonObject attribute && attribute["key"] is JsonValue key && key.TryGetValue<string>(out var name) &&
                stamps.Any(s => s.Key == name))
            {
                attributes.RemoveAt(i);
            }
        }

        foreach (var (key, value) in stamps)
        {
            if (value is not null)
                attributes.Add(new JsonObject { ["key"] = key, ["value"] = new JsonObject { ["stringValue"] = value } });
        }

        return true;
    }

    // A ResourceSpans or ResourceLogs: its resources merged and stripped of the stamped keys, then stamped, then every other field.
    private static bool TryStampGroup(ReadOnlySpan<byte> group, List<byte[]> keys, IReadOnlyList<KeyValuePair<string, string?>> stamps, out byte[] stamped)
    {
        stamped = [];
        var resource = new ArrayBufferWriter<byte>(group.Length + 64 * stamps.Count);
        var rest = new ArrayBufferWriter<byte>(group.Length);
        var position = 0;
        while (position < group.Length)
        {
            var start = position;
            if (!TryReadField(group, ref position, out var field, out var wireType, out var payloadStart, out var payloadLength))
                return false;
            if (field == 1 && wireType == LengthDelimited)
            {
                if (!TryStripResource(group.Slice(payloadStart, payloadLength), keys, resource))
                    return false;
            }
            else
            {
                rest.Write(group[start..position]);
            }
        }

        foreach (var (key, value) in stamps)
        {
            if (value is not null)
                WriteLengthDelimited(resource, 1, KeyValue(key, value));
        }

        var output = new ArrayBufferWriter<byte>(resource.WrittenCount + rest.WrittenCount + 8);
        WriteLengthDelimited(output, 1, resource.WrittenSpan);
        output.Write(rest.WrittenSpan);
        stamped = output.WrittenSpan.ToArray();
        return true;
    }

    // A Resource's fields, except the attributes whose key is stamped.
    private static bool TryStripResource(ReadOnlySpan<byte> resource, List<byte[]> keys, ArrayBufferWriter<byte> output)
    {
        var position = 0;
        while (position < resource.Length)
        {
            var start = position;
            if (!TryReadField(resource, ref position, out var field, out var wireType, out var payloadStart, out var payloadLength))
                return false;
            if (field == 1 && wireType == LengthDelimited)
            {
                if (!TryReadKey(resource.Slice(payloadStart, payloadLength), out var keyStart, out var keyLength))
                    return false;
                if (IsStamped(resource.Slice(payloadStart + keyStart, keyLength), keys))
                    continue;
            }

            output.Write(resource[start..position]);
        }

        return true;
    }

    private static bool IsStamped(ReadOnlySpan<byte> key, List<byte[]> keys)
    {
        foreach (var stamped in keys)
        {
            if (key.SequenceEqual(stamped))
                return true;
        }

        return false;
    }

    // The key of a KeyValue (field 1), the last one when it is repeated, as protobuf takes it; an empty key when it has none.
    private static bool TryReadKey(ReadOnlySpan<byte> keyValue, out int keyStart, out int keyLength)
    {
        keyStart = 0;
        keyLength = 0;
        var position = 0;
        while (position < keyValue.Length)
        {
            if (!TryReadField(keyValue, ref position, out var field, out var wireType, out var payloadStart, out var payloadLength))
                return false;
            if (field == 1 && wireType == LengthDelimited)
            {
                keyStart = payloadStart;
                keyLength = payloadLength;
            }
        }

        return true;
    }

    private static byte[] KeyValue(string key, string value)
    {
        var anyValue = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(anyValue, 1, Encoding.UTF8.GetBytes(value));
        var keyValue = new ArrayBufferWriter<byte>();
        WriteLengthDelimited(keyValue, 1, Encoding.UTF8.GetBytes(key));
        WriteLengthDelimited(keyValue, 2, anyValue.WrittenSpan);
        return keyValue.WrittenSpan.ToArray();
    }

    /// <summary>Reads one field at <paramref name="position"/> and moves past it.</summary>
    /// <remarks>For a length-delimited field, <paramref name="payloadStart"/> and <paramref name="payloadLength"/> locate its bytes.</remarks>
    private static bool TryReadField(ReadOnlySpan<byte> data, ref int position, out int field, out int wireType, out int payloadStart, out int payloadLength)
    {
        field = 0;
        wireType = 0;
        payloadStart = 0;
        payloadLength = 0;
        if (!TryReadVarint(data, ref position, out var tag) || tag >> 3 is 0 or > int.MaxValue)
            return false;
        field = (int)(tag >> 3);
        wireType = (int)(tag & 7);
        switch (wireType)
        {
            case Varint:
                return TryReadVarint(data, ref position, out _);
            case Fixed64:
                return Skip(data, ref position, 8);
            case Fixed32:
                return Skip(data, ref position, 4);
            case LengthDelimited:
                if (!TryReadVarint(data, ref position, out var length) || length > (ulong)(data.Length - position))
                    return false;
                payloadStart = position;
                payloadLength = (int)length;
                position += payloadLength;
                return true;
            default:
                return false;
        }
    }

    private static bool Skip(ReadOnlySpan<byte> data, ref int position, int count)
    {
        if (data.Length - position < count)
            return false;
        position += count;
        return true;
    }

    private static bool TryReadVarint(ReadOnlySpan<byte> data, ref int position, out ulong value)
    {
        value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (position >= data.Length)
                return false;
            var b = data[position++];
            value |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return true;
        }

        return false;
    }

    private static void WriteLengthDelimited(IBufferWriter<byte> output, int field, ReadOnlySpan<byte> payload)
    {
        WriteVarint(output, ((ulong)field << 3) | LengthDelimited);
        WriteVarint(output, (ulong)payload.Length);
        output.Write(payload);
    }

    private static void WriteVarint(IBufferWriter<byte> output, ulong value)
    {
        Span<byte> buffer = stackalloc byte[10];
        var length = 0;
        while (value >= 0x80)
        {
            buffer[length++] = (byte)(value | 0x80);
            value >>= 7;
        }

        buffer[length++] = (byte)value;
        output.Write(buffer[..length]);
    }
}
