using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using ModelContextProtocol.Protocol;

namespace Protostar.Registry.Api.Mcp;

/// <summary>The envelope every tool answers in: one JSON text, at most <see cref="MaxChars"/> characters, or a problem marked <c>isError</c>.</summary>
/// <remarks>
/// <para>
/// The bound is CLI ADR 0001's: about 20,000 tokens, under the 25,000 Claude Code puts on one tool result by default, so a
/// result is never cut off by the client. A tool whose answer can be long fits it with <see cref="PageAsync{T}"/> or
/// <see cref="Cut"/>.
/// </para>
/// <para>
/// A failure carries the registry's problem <c>type</c>, <c>title</c> and <c>status</c>, as the HTTP API's problem details do
/// (ADR 0007), so an agent and the CLI branch on one vocabulary.
/// </para>
/// </remarks>
public static class ToolResult
{
    /// <summary>The most characters of JSON one tool result carries.</summary>
    public const int MaxChars = 80_000;

    /// <summary>Room kept in a result for what surrounds its list or long text: the record it belongs to and the paging fields.</summary>
    public const int EnvelopeChars = 4_000;

    /// <summary>The registry's JSON for tool results: camelCase, enums as camelCase strings, absent values left out, text unescaped.</summary>
    /// <remarks>
    /// Matches the CLI's <c>--json</c> and its local MCP server, whose results these replace. <c>+</c>, <c>&lt;</c> and non-ASCII
    /// text are written as themselves: the result goes to a model, never into HTML.
    /// </remarks>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) },
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = new DefaultJsonTypeInfoResolver(),
    };

    /// <summary><paramref name="node"/> as the JSON a tool returns.</summary>
    public static string Serialize(JsonNode node) => node.ToJsonString(Json);

    /// <summary><paramref name="value"/> as a JSON node, with the registry's tool JSON options.</summary>
    public static JsonNode Node<T>(T value) => JsonSerializer.SerializeToNode(value, Json)!;

    /// <summary>A version's provenance (ADR 0012) as a tool shows it, unknown fields left out; <c>null</c> when nothing is known.</summary>
    public static JsonNode? Provenance(Common.Provenance? provenance) =>
        provenance is null ? null : JsonSerializer.SerializeToNode(provenance, Common.ProvenanceJson.Options);

    /// <summary>A successful result holding <paramref name="answer"/>.</summary>
    public static CallToolResult Ok(JsonObject answer) => new() { Content = [new TextContentBlock { Text = Serialize(answer) }] };

    /// <summary>A refusal: <c>isError</c>, with the problem <c>type</c>, <c>title</c>, <c>status</c> and <paramref name="extra"/>'s fields.</summary>
    public static CallToolResult Problem(string type, string title, int status, JsonObject? extra = null)
    {
        var problem = new JsonObject { ["type"] = type, ["title"] = title, ["status"] = status };
        foreach (var (name, value) in extra ?? [])
            problem[name] = value?.DeepClone();
        return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = Serialize(problem) }] };
    }

    /// <summary>A refused argument: problem <see cref="McpProblemTypes.InvalidArgument"/>, status 400.</summary>
    public static CallToolResult Invalid(string title) => Problem(McpProblemTypes.InvalidArgument, title, StatusCodes.Status400BadRequest);

    /// <summary>One page of a long list: the records that fit, and the index of the first left out.</summary>
    /// <param name="Items">The records, in order.</param>
    /// <param name="NextOffset">The index the next page starts at, or <c>null</c> when this page reaches the end.</param>
    public sealed record Page(JsonArray Items, int? NextOffset);

    /// <summary>The records of <paramref name="items"/> that fit in <paramref name="budget"/> characters, read only as far as needed.</summary>
    /// <param name="items">The items with their index in the whole list, from the page's first one on.</param>
    /// <param name="record">The JSON for one item.</param>
    /// <param name="budget">The characters the records may take together.</param>
    /// <param name="cancellationToken">Cancels reading.</param>
    /// <remarks>
    /// Stops reading at the first record that does not fit, so only one page of a long source is ever read past its offset.
    /// A page holds at least one record whatever its size, so paging always moves on.
    /// </remarks>
    public static async Task<Page> PageAsync<T>(
        IAsyncEnumerable<(int Index, T Item)> items, Func<int, T, JsonObject> record, int budget, CancellationToken cancellationToken)
    {
        var page = new JsonArray();
        var used = 0;
        await foreach (var (index, item) in items.WithCancellation(cancellationToken))
        {
            var json = record(index, item);
            var size = Serialize(json).Length + 1;
            if (page.Count > 0 && used + size > budget)
                return new Page(page, index);
            page.Add(json);
            used += size;
        }

        return new Page(page, null);
    }

    /// <summary>
    /// An answer of one list, <paramref name="name"/>, holding the records that fit in the envelope, and <c>omitted</c> with the
    /// count left out when some did not.
    /// </summary>
    /// <param name="name">The answer's field for the list.</param>
    /// <param name="records">The whole list, in order.</param>
    /// <remarks>A list with no offset argument (list_sessions, search) ends early instead of paging; the tool's description tells the agent to narrow it.</remarks>
    public static JsonObject Fitted(string name, IReadOnlyList<JsonNode> records)
    {
        var kept = new JsonArray();
        var used = 0;
        foreach (var json in records)
        {
            var size = Serialize(json).Length + 1;
            if (kept.Count > 0 && used + size > MaxChars - EnvelopeChars)
                break;
            kept.Add(json.DeepClone());
            used += size;
        }

        var answer = new JsonObject { [name] = kept };
        if (kept.Count < records.Count)
            answer["omitted"] = records.Count - kept.Count;
        return answer;
    }

    /// <summary>Cuts the text field <paramref name="field"/> of <paramref name="record"/> so the record fits in <paramref name="budget"/> characters, setting <c>truncated</c> when it cut.</summary>
    /// <remarks>Each character cut removes at least one character of JSON, so cutting the overflow and a margin always fits.</remarks>
    public static JsonObject Cut(JsonObject record, string field, int budget)
    {
        var size = Serialize(record).Length;
        if (size <= budget || record[field] is not JsonValue value || !value.TryGetValue<string>(out var text))
            return record;
        record[field] = text[..Math.Max(0, text.Length - (size - budget) - 100)];
        record["truncated"] = true;
        return record;
    }
}
