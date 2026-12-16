using System.Diagnostics;
using System.IO.Compression;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>OTLP/HTTP export requests as a CLI's exporter sends them, built by hand from the OTLP field numbers, for the relay scenarios.</summary>
/// <remarks>
/// Hand-built rather than through the SDK's exporter, so a scenario controls the trace and span ids it reads back and the resource
/// attributes it claims. Field numbers: <c>ExportTraceServiceRequest.resource_spans = 1</c>; <c>ResourceSpans.resource = 1</c>,
/// <c>scope_spans = 2</c>; <c>Resource.attributes = 1</c>; <c>KeyValue.key = 1</c>, <c>value = 2</c>; <c>AnyValue.string_value = 1</c>;
/// <c>ScopeSpans.scope = 1</c>, <c>spans = 2</c>; <c>InstrumentationScope.name = 1</c>; <c>Span.trace_id = 1</c>, <c>span_id = 2</c>,
/// <c>name = 5</c>, <c>kind = 6</c>, <c>start_time_unix_nano = 7</c>, <c>end_time_unix_nano = 8</c>, <c>attributes = 9</c>.
/// </remarks>
public static class OtlpRequests
{
    /// <summary>The <c>service.name</c> every request here claims.</summary>
    public const string ServiceName = "protostar-relay-acceptance";

    /// <summary>An <c>ExportTraceServiceRequest</c> with one span, its resource carrying <paramref name="resource"/> after <c>service.name</c>.</summary>
    public static byte[] Traces(ActivityTraceId traceId, ActivitySpanId spanId, string name, IEnumerable<(string Key, string Value)>? resource = null,
        IEnumerable<(string Key, string Value)>? spanAttributes = null)
    {
        Span<byte> traceBytes = stackalloc byte[16];
        Span<byte> spanBytes = stackalloc byte[8];
        traceId.CopyTo(traceBytes);
        spanId.CopyTo(spanBytes);
        var start = (ulong)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000);
        var span = Message(
            Bytes(1, traceBytes.ToArray()),
            Bytes(2, spanBytes.ToArray()),
            Bytes(5, name),
            [.. Varint(6 << 3), .. Varint(1)],
            [.. Varint(7 << 3 | 1), .. BitConverter.GetBytes(start)],
            [.. Varint(8 << 3 | 1), .. BitConverter.GetBytes(start + 1_000_000)],
            Message((spanAttributes ?? []).Select(a => Bytes(9, KeyValue(a.Key, a.Value))).ToArray()));
        var scopeSpans = Message(Bytes(1, Message(Bytes(1, "relay-acceptance"))), Bytes(2, span));
        var attributes = new[] { ("service.name", ServiceName) }.Concat(resource ?? []);
        var resourceBytes = Message(attributes.Select(a => Bytes(1, KeyValue(a.Item1, a.Item2))).ToArray());
        return Message(Bytes(1, Message(Bytes(1, resourceBytes), Bytes(2, scopeSpans))));
    }

    /// <summary>An OTLP JSON <c>ExportLogsServiceRequest</c> with one Information record in <paramref name="traceId"/>.</summary>
    public static byte[] LogsJson(ActivityTraceId traceId, ActivitySpanId spanId, string body, IEnumerable<(string Key, string Value)>? resource = null)
    {
        var attributes = new JsonArray(new[] { ("service.name", ServiceName) }.Concat(resource ?? [])
            .Select(a => (JsonNode)new JsonObject { ["key"] = a.Item1, ["value"] = new JsonObject { ["stringValue"] = a.Item2 } }).ToArray());
        var request = new JsonObject
        {
            ["resourceLogs"] = new JsonArray(new JsonObject
            {
                ["resource"] = new JsonObject { ["attributes"] = attributes },
                ["scopeLogs"] = new JsonArray(new JsonObject
                {
                    ["scope"] = new JsonObject { ["name"] = "relay-acceptance" },
                    ["logRecords"] = new JsonArray(new JsonObject
                    {
                        ["timeUnixNano"] = (DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1_000_000).ToString(),
                        ["severityNumber"] = 9,
                        ["severityText"] = "Information",
                        ["body"] = new JsonObject { ["stringValue"] = body },
                        ["traceId"] = traceId.ToHexString(),
                        ["spanId"] = spanId.ToHexString(),
                    }),
                }),
            }),
        };
        return Encoding.UTF8.GetBytes(request.ToJsonString());
    }

    /// <summary>A request's body as <paramref name="mediaType"/>, gzipped when <paramref name="gzip"/>.</summary>
    public static HttpContent Content(byte[] body, string mediaType = "application/x-protobuf", bool gzip = false)
    {
        if (gzip)
        {
            using var compressed = new MemoryStream();
            using (var stream = new GZipStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
                stream.Write(body);
            body = compressed.ToArray();
        }

        var content = new ByteArrayContent(body);
        content.Headers.ContentType = new MediaTypeHeaderValue(mediaType);
        if (gzip)
            content.Headers.ContentEncoding.Add("gzip");
        return content;
    }

    private static byte[] KeyValue(string key, string value) => Message(Bytes(1, key), Bytes(2, Message(Bytes(1, value))));

    private static byte[] Message(params byte[][] fields) => fields.SelectMany(f => f).ToArray();

    private static byte[] Bytes(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

    private static byte[] Bytes(int field, byte[] payload) => [.. Varint((ulong)(field << 3 | 2)), .. Varint((ulong)payload.Length), .. payload];

    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        while (value >= 0x80)
        {
            bytes.Add((byte)(value | 0x80));
            value >>= 7;
        }

        bytes.Add((byte)value);
        return [.. bytes];
    }
}
