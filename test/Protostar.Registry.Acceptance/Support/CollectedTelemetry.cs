using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry;
using OpenTelemetry.Logs;
using OpenTelemetry.Trace;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>What the collector has written, parsed: the spans and log records of every export so far.</summary>
/// <remarks>
/// <para>
/// The file is OTLP JSON, one export request per line. That encoding writes trace and span ids as lowercase hex and
/// enums as numbers (<c>kind: 2</c>, <c>status.code: 2</c>); they are turned into names here and nowhere else.
/// </para>
/// <para>
/// Every scenario of the run exports to the one collector, and every host in the process listens to the same
/// <see cref="ActivitySource"/>s, so the file holds other scenarios' spans too, and a span can arrive twice when two
/// exporting hosts are up at once. Scenarios therefore select by their own trace id, never "the last span", and spans
/// are kept once per trace and span id.
/// </para>
/// <para>
/// A trace id alone is not enough: another host's copy of a span has the same trace and span id but that host's resource
/// (a relay host's has no <c>deployment.environment.name</c>), and which copy the file holds first depends on which
/// features run together. So a host that names itself with a <c>service.instance.id</c> (<see cref="InstanceSettings"/>)
/// reads only what it exported itself (<see cref="WaitForAsync"/>): every span of its trace is still there, because its
/// own providers listen to every source in the process.
/// </para>
/// </remarks>
public sealed class CollectedTelemetry
{
    private CollectedTelemetry(string raw, IReadOnlyList<CollectedSpan> spans, IReadOnlyList<CollectedLog> logs)
    {
        Raw = raw;
        Spans = spans;
        Logs = logs;
    }

    /// <summary>The file as the collector wrote it, every value included.</summary>
    public string Raw { get; }

    public IReadOnlyList<CollectedSpan> Spans { get; }

    public IReadOnlyList<CollectedLog> Logs { get; }

    /// <summary>The spans of the trace <paramref name="traceId"/>.</summary>
    public IReadOnlyList<CollectedSpan> Trace(ActivityTraceId traceId) =>
        Spans.Where(span => span.TraceId == traceId.ToHexString()).ToList();

    /// <summary>The log records written inside the trace <paramref name="traceId"/>.</summary>
    public IReadOnlyList<CollectedLog> LogsOf(ActivityTraceId traceId) =>
        Logs.Where(log => log.TraceId == traceId.ToHexString()).ToList();

    /// <summary>Every place a string value holds <paramref name="needle"/>: resource and scope attributes, span names, attributes, status messages, events, log bodies and attributes.</summary>
    /// <remarks>Each hit says where it is, so a failing scenario names the span and key that leaked.</remarks>
    public IReadOnlyList<string> Locate(string needle)
    {
        var hits = new List<string>();
        foreach (var line in Lines(Raw))
        {
            using var document = JsonDocument.Parse(line);
            Walk(document.RootElement, "export", needle, hits);
        }

        return hits;
    }

    /// <summary>The <c>OTEL_RESOURCE_ATTRIBUTES</c> of an exporting host: <paramref name="attributes"/> and a <c>service.instance.id</c> of its own.</summary>
    /// <remarks>A fresh id on every call, so a host restarted inside a scenario reads only what it exported after the restart.</remarks>
    public static string InstanceSettings(string attributes) =>
        $"{attributes},{InstanceAttribute}={Guid.NewGuid():N}";

    private const string InstanceAttribute = "service.instance.id";

    /// <summary>Flushes the host's tracer and logger providers and reads the collector, again and again, until <paramref name="until"/> holds or 20 seconds pass.</summary>
    /// <remarks>
    /// <para>
    /// No sleeps: <c>ForceFlush</c> makes the host's exporters send what they hold, and the collector writes it within its
    /// 100 ms flush interval. It flushes on every round because a span can end after the client has its response (the
    /// server span ends when the pipeline unwinds). The deadline only bounds a failure; the caller asserts on what is there.
    /// </para>
    /// <para>
    /// When the host's resource carries a <c>service.instance.id</c> (<see cref="InstanceSettings"/>), only the spans and log
    /// records exported under that resource are read; another host's copy of the same span is not.
    /// </para>
    /// </remarks>
    /// <param name="services">The host's services.</param>
    /// <param name="until">What to wait for.</param>
    /// <param name="flush"><c>false</c> to read only, for a scenario that proves the host flushes by itself.</param>
    public static async Task<CollectedTelemetry> WaitForAsync(IServiceProvider services, Func<CollectedTelemetry, bool> until, bool flush = true)
    {
        var instance = Instance(services);
        var deadline = Stopwatch.StartNew();
        while (true)
        {
            if (flush)
                Flush(services);
            var collected = Parse(await RegistryInfrastructure.ReadCollectedAsync(), instance);
            if (until(collected) || deadline.Elapsed > TimeSpan.FromSeconds(20))
                return collected;
            await Task.Delay(100);
        }
    }

    /// <summary>Makes the host's OpenTelemetry providers export everything they hold now.</summary>
    public static void Flush(IServiceProvider services)
    {
        services.GetService<TracerProvider>()?.ForceFlush(5000);
        services.GetService<LoggerProvider>()?.ForceFlush(5000);
    }

    /// <summary>The <c>service.instance.id</c> of the host's resource, or <c>null</c> when it names none.</summary>
    private static string? Instance(IServiceProvider services) =>
        services.GetService<TracerProvider>()?.GetResource().Attributes
            .FirstOrDefault(attribute => attribute.Key == InstanceAttribute).Value?.ToString();

    /// <summary>Parses the collector's file.</summary>
    /// <param name="raw">The file.</param>
    /// <param name="instance">A <c>service.instance.id</c> to keep only that host's exports, or <c>null</c> for every host's.</param>
    public static CollectedTelemetry Parse(string raw, string? instance = null)
    {
        var spans = new Dictionary<(string, string), CollectedSpan>();
        var logs = new List<CollectedLog>();
        foreach (var line in Lines(raw))
        {
            using var document = JsonDocument.Parse(line);
            var root = document.RootElement;
            foreach (var resourceSpans in Array(root, "resourceSpans"))
            {
                var resource = Attributes(resourceSpans.TryGetProperty("resource", out var r) ? r : default);
                if (!IsOf(resource, instance))
                    continue;
                foreach (var scopeSpans in Array(resourceSpans, "scopeSpans"))
                {
                    var scope = scopeSpans.TryGetProperty("scope", out var s) && s.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                    foreach (var span in Array(scopeSpans, "spans"))
                    {
                        var parsed = new CollectedSpan(
                            TraceId: Text(span, "traceId"),
                            SpanId: Text(span, "spanId"),
                            ParentSpanId: Text(span, "parentSpanId"),
                            Name: Text(span, "name"),
                            Kind: KindName(span.TryGetProperty("kind", out var kind) ? kind.GetInt32() : 0),
                            Status: StatusName(span.TryGetProperty("status", out var status) && status.TryGetProperty("code", out var code) ? code.GetInt32() : 0),
                            Scope: scope,
                            Attributes: Attributes(span),
                            Events: Array(span, "events").Select(e => new CollectedEvent(Text(e, "name"), Attributes(e))).ToList(),
                            Resource: resource);
                        spans.TryAdd((parsed.TraceId, parsed.SpanId), parsed);
                    }
                }
            }

            foreach (var resourceLogs in Array(root, "resourceLogs"))
            {
                var logResource = Attributes(resourceLogs.TryGetProperty("resource", out var lr) ? lr : default);
                if (!IsOf(logResource, instance))
                    continue;
                foreach (var scopeLogs in Array(resourceLogs, "scopeLogs"))
                {
                    foreach (var record in Array(scopeLogs, "logRecords"))
                    {
                        logs.Add(new CollectedLog(
                            TraceId: Text(record, "traceId"),
                            SpanId: Text(record, "spanId"),
                            Severity: Text(record, "severityText"),
                            SeverityNumber: record.TryGetProperty("severityNumber", out var number) ? number.GetInt32() : 0,
                            Body: record.TryGetProperty("body", out var body) ? Value(body) : "",
                            Attributes: Attributes(record),
                            Resource: logResource));
                    }
                }
            }
        }

        return new CollectedTelemetry(raw, spans.Values.ToList(), logs);
    }

    private static bool IsOf(IReadOnlyDictionary<string, string> resource, string? instance) =>
        instance is null || resource.GetValueOrDefault(InstanceAttribute) == instance;

    /// <summary>The complete lines: a read can catch the collector part way through writing the last one.</summary>
    private static IEnumerable<string> Lines(string raw) =>
        raw[..(raw.LastIndexOf('\n') + 1)].Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    private static IEnumerable<JsonElement> Array(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().ToList()
            : [];

    private static string Text(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static IReadOnlyDictionary<string, string> Attributes(JsonElement element)
    {
        var attributes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var attribute in Array(element, "attributes"))
            attributes[Text(attribute, "key")] = attribute.TryGetProperty("value", out var value) ? Value(value) : "";
        return attributes;
    }

    /// <summary>An OTLP <c>AnyValue</c> as text: the string, number or bool itself, an array's values joined by commas.</summary>
    private static string Value(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
            return value.ToString();
        foreach (var property in value.EnumerateObject())
        {
            return property.Name switch
            {
                "arrayValue" => string.Join(",", Array(property.Value, "values").Select(Value)),
                "kvlistValue" => string.Join(",", Array(property.Value, "values").Select(kv => Text(kv, "key") + "=" + (kv.TryGetProperty("value", out var v) ? Value(v) : ""))),
                _ => property.Value.ValueKind == JsonValueKind.String ? property.Value.GetString() ?? "" : property.Value.ToString(),
            };
        }

        return "";
    }

    private static void Walk(JsonElement element, string path, string needle, List<string> hits)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                // Name the span, record or attribute a hit is under, not only its JSON path.
                var label = element.TryGetProperty("name", out var name) && name.ValueKind == JsonValueKind.String ? $"{path}[{name.GetString()}]"
                    : element.TryGetProperty("key", out var key) && key.ValueKind == JsonValueKind.String ? $"{path}[{key.GetString()}]"
                    : path;
                foreach (var property in element.EnumerateObject())
                    Walk(property.Value, label + "." + property.Name, needle, hits);
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    Walk(item, path, needle, hits);
                break;
            case JsonValueKind.String:
                if (element.GetString()!.Contains(needle, StringComparison.Ordinal))
                    hits.Add(path);
                break;
        }
    }

    private static string KindName(int kind) => kind switch
    {
        1 => "Internal",
        2 => "Server",
        3 => "Client",
        4 => "Producer",
        5 => "Consumer",
        _ => "Unspecified",
    };

    private static string StatusName(int code) => code switch
    {
        1 => "Ok",
        2 => "Error",
        _ => "Unset",
    };
}

/// <summary>One span as the collector received it. Ids are lowercase hex; <see cref="ParentSpanId"/> is empty for a root.</summary>
public sealed record CollectedSpan(
    string TraceId,
    string SpanId,
    string ParentSpanId,
    string Name,
    string Kind,
    string Status,
    string Scope,
    IReadOnlyDictionary<string, string> Attributes,
    IReadOnlyList<CollectedEvent> Events,
    IReadOnlyDictionary<string, string> Resource)
{
    /// <summary>The attribute <paramref name="key"/>, or <c>null</c>.</summary>
    public string? this[string key] => Attributes.TryGetValue(key, out var value) ? value : null;

    public override string ToString() =>
        $"{Name} ({Kind}, {Status}, {Scope}) {SpanId} <- {(ParentSpanId.Length == 0 ? "root" : ParentSpanId)} "
        + string.Join(" ", Attributes.Select(a => $"{a.Key}={a.Value}"));
}

/// <summary>One span event, such as <c>exception</c>.</summary>
public sealed record CollectedEvent(string Name, IReadOnlyDictionary<string, string> Attributes);

/// <summary>One log record as the collector received it.</summary>
public sealed record CollectedLog(
    string TraceId,
    string SpanId,
    string Severity,
    int SeverityNumber,
    string Body,
    IReadOnlyDictionary<string, string> Attributes,
    IReadOnlyDictionary<string, string> Resource)
{
    public override string ToString() => $"{Severity} {TraceId}/{SpanId}: {Body}";
}
