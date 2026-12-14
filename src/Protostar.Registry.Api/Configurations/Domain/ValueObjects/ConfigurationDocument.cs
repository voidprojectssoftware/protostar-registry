using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Protostar.Registry.Api.Search;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Configurations;

/// <summary>A harness setup as a list of entries, each a key, a kind and a value (ADR 0004), validated and free of secret values.</summary>
/// <remarks>
/// <para>
/// The only way to get one is <see cref="Parse"/>, which refuses a document of an unknown format, an entry whose key does
/// not fit its kind, two entries with one key, anything over <see cref="ConfigurationSizePolicy"/>, and any value the
/// client should have held back: an <c>env</c> value, an MCP server's <c>env</c> or <c>headers</c> value, or a string or
/// file <see cref="SecretRedactor"/> flags. So a stored document can never hold a secret value, whatever client sent it.
/// </para>
/// <para>
/// <see cref="Json"/> is canonical: entries sorted by key, every object's properties sorted, no whitespace, so two
/// documents with the same entries are the same bytes and have the same <see cref="Hash"/>. A file entry holds its
/// <c>sha256</c> and <c>size</c>, not its bytes; the bytes come out of <see cref="Parse"/> beside the document.
/// </para>
/// </remarks>
public sealed partial class ConfigurationDocument
{
    /// <summary>The one document format this registry reads and writes.</summary>
    public const int CurrentFormat = 1;

    /// <summary>The entry kinds of format 1 and the key prefix each one's keys start with.</summary>
    public static IReadOnlyDictionary<string, string> KindPrefixes { get; } = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["setting"] = "settings/",
        ["env"] = "settings/env/",
        ["hook"] = "hooks/",
        ["mcp-server"] = "mcp/",
        ["file"] = "file/",
        ["marketplace"] = "marketplace/",
        ["plugin"] = "plugin/",
    };

    /// <summary>The longest entry key, in characters.</summary>
    public const int MaxKeyLength = 1024;

    private static readonly HashSet<string> EntryProperties =
        ["key", "kind", "value", "heldBack", "secretType", "content", "sha256", "size", "executable"];

    private static readonly JsonSerializerOptions Canonical = new()
    {
        // Paths and shell commands stay readable (~/x, a|b, &&) in what an agent or person reads back.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private ConfigurationDocument(string harness, int entryCount, string json, Sha256Hash hash, long size)
    {
        Harness = harness;
        EntryCount = entryCount;
        Json = json;
        Hash = hash;
        Size = size;
    }

    /// <summary>The harness the setup is for, such as <c>claude-code</c>.</summary>
    public string Harness { get; }

    /// <summary>How many entries the document has.</summary>
    public int EntryCount { get; }

    /// <summary>The canonical JSON of the document, file bytes excluded.</summary>
    public string Json { get; }

    /// <summary>SHA-256 of <see cref="Json"/> as UTF-8, uppercase hex: the same entries always hash the same.</summary>
    public Sha256Hash Hash { get; }

    /// <summary>The document's size in bytes: <see cref="Json"/> as UTF-8 plus every file's bytes.</summary>
    public long Size { get; }

    /// <summary>Rehydrates a document validated when it was stored. For the persistence layer only.</summary>
    public static ConfigurationDocument FromTrusted(string harness, int entryCount, string json, string hash, long size) =>
        new(harness, entryCount, json, Sha256Hash.FromTrusted(hash), size);

    /// <summary>Validates a document a client sent and splits it into the canonical document and its files' bytes.</summary>
    /// <param name="node">The document: <c>format</c>, <c>harness</c> and <c>entries</c>; a file entry carries its bytes as base64 <c>content</c>.</param>
    /// <remarks>
    /// A file entry's <c>sha256</c> and <c>size</c>, when sent, are ignored and computed from <c>content</c>. A held-back
    /// value is the object <c>{"heldBack": true}</c>, optionally with <c>secretType</c>, wherever the value would be.
    /// </remarks>
    public static ConfigurationDocumentParse Parse(JsonNode? node)
    {
        if (node is not JsonObject root)
            return ConfigurationDocumentParse.Invalid("The document must be a JSON object with format, harness and entries.");
        if (root["format"] is not JsonValue formatValue || !formatValue.TryGetValue<int>(out var format) || format != CurrentFormat)
            return ConfigurationDocumentParse.Invalid($"The document's format must be {CurrentFormat}, the only one this registry reads.");
        if (root["harness"] is not JsonValue harnessValue || !harnessValue.TryGetValue<string>(out var harness) || !IsValidHarness(harness))
            return ConfigurationDocumentParse.Invalid("The document's harness must be a lowercase kebab-case name such as claude-code.");
        if (root["entries"] is not JsonArray entryArray)
            return ConfigurationDocumentParse.Invalid("The document's entries must be an array.");
        if (root.Select(p => p.Key).FirstOrDefault(k => k is not ("format" or "harness" or "entries")) is { } stray)
            return ConfigurationDocumentParse.Invalid($"The document has an unknown property '{stray}'.");

        var entries = new SortedDictionary<string, JsonObject>(StringComparer.Ordinal);
        var files = new Dictionary<string, byte[]>(StringComparer.Ordinal);
        var secrets = new List<ConfigurationSecret>();
        foreach (var item in entryArray)
        {
            if (Entry(item, files, secrets, out var key, out var problem) is not { } entry)
                return ConfigurationDocumentParse.Invalid(problem!);
            if (!entries.TryAdd(key!, entry))
                return ConfigurationDocumentParse.Invalid($"Two entries have the key '{key}'.");
        }

        if (secrets.Count > 0)
            return ConfigurationDocumentParse.Secret(secrets);

        foreach (var (key, bytes) in files)
        {
            if (ConfigurationSizePolicy.FileExceeded(key, bytes.LongLength) is { } reason)
                return ConfigurationDocumentParse.TooLarge(reason);
        }

        // Sorted whole, entry properties included, so the canonical form is one rule: every object's properties in ordinal order.
        var canonical = Sorted(new JsonObject
        {
            ["entries"] = new JsonArray(entries.Values.Select(e => (JsonNode)e).ToArray()),
            ["format"] = CurrentFormat,
            ["harness"] = harness,
        })!;
        var json = canonical.ToJsonString(Canonical);
        var jsonBytes = Encoding.UTF8.GetBytes(json);
        var size = jsonBytes.LongLength + files.Values.Sum(f => f.LongLength);
        if (ConfigurationSizePolicy.DocumentExceeded(size) is { } tooLarge)
            return ConfigurationDocumentParse.TooLarge(tooLarge);

        var document = new ConfigurationDocument(harness, entries.Count, json, Sha256Hash.Of(jsonBytes), size);
        return ConfigurationDocumentParse.Valid(document, files);
    }

    /// <summary>True when <paramref name="harness"/> can name a harness: lowercase letters, digits and dashes, starting with a letter.</summary>
    public static bool IsValidHarness(string? harness) => harness is { Length: > 0 and <= 64 } && HarnessName().IsMatch(harness);

    /// <summary>The document as JSON, with each file entry given its bytes as base64 <c>content</c>.</summary>
    /// <param name="files">The files' bytes by entry key; a held-back file has none.</param>
    /// <param name="redacted">
    /// Pass every string value and every file's text through <see cref="SecretRedactor"/>, for an agent or a person to read.
    /// A stored document holds no value the patterns flagged when it arrived, but the patterns grow (ADR 0004).
    /// </param>
    public JsonObject ToJson(IReadOnlyDictionary<string, byte[]> files, bool redacted)
    {
        var root = JsonNode.Parse(Json)!.AsObject();
        foreach (var entry in root["entries"]!.AsArray().Select(e => e!.AsObject()))
        {
            if (redacted && entry["value"] is { } value)
                entry["value"] = RedactStrings(value);
            if (entry["kind"]!.GetValue<string>() == "file" && files.TryGetValue(entry["key"]!.GetValue<string>(), out var bytes))
            {
                var content = redacted ? Encoding.UTF8.GetBytes(SecretRedactor.Redact(Encoding.UTF8.GetString(bytes))) : bytes;
                entry["content"] = Convert.ToBase64String(content);
            }
        }

        return root;
    }

    // One entry, checked against its kind and canonicalised; null with a problem when it cannot be stored at all.
    // Values that should have been held back are collected in secrets rather than refused one at a time.
    private static JsonObject? Entry(JsonNode? item, Dictionary<string, byte[]> files, List<ConfigurationSecret> secrets, out string? key, out string? problem)
    {
        key = null;
        problem = null;
        if (item is not JsonObject entry)
        {
            problem = "Every entry must be a JSON object with key and kind.";
            return null;
        }

        if (entry["key"] is not JsonValue keyValue || !keyValue.TryGetValue<string>(out var entryKey) || entryKey.Length is 0 or > MaxKeyLength)
        {
            problem = $"Every entry needs a key of 1 to {MaxKeyLength} characters.";
            return null;
        }

        key = entryKey;
        if (entry.Select(p => p.Key).FirstOrDefault(k => !EntryProperties.Contains(k)) is { } stray)
        {
            problem = $"The entry '{entryKey}' has an unknown property '{stray}'.";
            return null;
        }

        if (entry["kind"] is not JsonValue kindValue || !kindValue.TryGetValue<string>(out var kind) || !KindPrefixes.TryGetValue(kind, out var prefix))
        {
            problem = $"The entry '{entryKey}' has no kind this registry knows ({string.Join(", ", KindPrefixes.Keys)}).";
            return null;
        }

        // An env entry's key also starts with settings/, so a setting may not take the env prefix either.
        var fits = entryKey.StartsWith(prefix, StringComparison.Ordinal) && entryKey.Length > prefix.Length
            && (kind == "env" || !entryKey.StartsWith(KindPrefixes["env"], StringComparison.Ordinal));
        if (!fits)
        {
            problem = $"The {kind} entry '{entryKey}' must have a key starting '{prefix}' and naming something after it.";
            return null;
        }

        var heldBack = entry["heldBack"] is JsonValue held && held.TryGetValue<bool>(out var isHeld) && isHeld;
        var secretType = entry["secretType"] is JsonValue typeValue && typeValue.TryGetValue<string>(out var type) ? type : null;
        var canonical = new JsonObject { ["key"] = entryKey, ["kind"] = kind };
        if (heldBack)
        {
            canonical["heldBack"] = true;
            if (secretType is not null)
                canonical["secretType"] = secretType;
        }

        switch (kind)
        {
            case "env":
                // Always names only (the 2026-12-10 rule), so a value here is a secret whatever it looks like.
                if (!heldBack || entry["value"] is not null)
                    secrets.Add(new ConfigurationSecret(entryKey, "env"));
                return canonical;

            case "file":
                return File(entry, entryKey, prefix, heldBack, canonical, files, secrets, out problem);

            default:
                if (heldBack)
                    return canonical;
                if (!entry.ContainsKey("value"))
                {
                    problem = $"The {kind} entry '{entryKey}' has no value; send {{\"heldBack\": true}} to keep only its key.";
                    return null;
                }

                var value = entry["value"]?.DeepClone();
                FindSecrets(entryKey, value, kind == "mcp-server" ? 0 : -1, secrets);
                canonical["value"] = Sorted(value);
                return canonical;
        }
    }

    private static JsonObject? File(
        JsonObject entry, string key, string prefix, bool heldBack, JsonObject canonical, Dictionary<string, byte[]> files, List<ConfigurationSecret> secrets,
        out string? problem)
    {
        problem = null;
        if (!RelativePath.TryCreate(key[prefix.Length..], out var path) || path.Value != key[prefix.Length..])
        {
            problem = $"The file entry '{key}' must name a relative path under the harness folder, with '/' separators.";
            return null;
        }

        if (heldBack)
        {
            if (entry["content"] is not null)
                secrets.Add(new ConfigurationSecret(key, "held-back-content"));
            return canonical;
        }

        if (entry["content"] is not JsonValue contentValue || !contentValue.TryGetValue<string>(out var base64))
        {
            problem = $"The file entry '{key}' needs its bytes as base64 content, or heldBack.";
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            problem = $"The content of the file entry '{key}' is not base64.";
            return null;
        }

        foreach (var flagged in Flagged(Encoding.UTF8.GetString(bytes)))
            secrets.Add(new ConfigurationSecret(key, flagged));

        files[key] = bytes;
        canonical["sha256"] = Sha256Hash.Of(bytes).Value;
        canonical["size"] = bytes.LongLength;
        if (entry["executable"] is JsonValue executable && executable.TryGetValue<bool>(out var isExecutable) && isExecutable)
            canonical["executable"] = true;
        return canonical;
    }

    // Every string the patterns flag. Depth counts from an MCP server's value (0), where env and headers must hold
    // only held-back markers; -1 is any other entry. A held-back marker itself holds nothing to check.
    private static void FindSecrets(string key, JsonNode? node, int depth, List<ConfigurationSecret> secrets)
    {
        switch (node)
        {
            case JsonObject obj when IsHeldBack(obj):
                return;
            case JsonObject obj:
                foreach (var (name, child) in obj)
                {
                    if (depth == 0 && name is "env" or "headers" && child is JsonObject named)
                    {
                        foreach (var (inner, value) in named)
                        {
                            if (value is not JsonObject marker || !IsHeldBack(marker))
                                secrets.Add(new ConfigurationSecret($"{key}/{name}/{inner}", name == "env" ? "env" : "header"));
                        }

                        continue;
                    }

                    FindSecrets(key, child, depth < 0 ? -1 : depth + 1, secrets);
                }

                return;
            case JsonArray array:
                foreach (var child in array)
                    FindSecrets(key, child, depth < 0 ? -1 : depth + 1, secrets);
                return;
            case JsonValue value when value.TryGetValue<string>(out var text):
                foreach (var flagged in Flagged(text))
                    secrets.Add(new ConfigurationSecret(key, flagged));
                return;
        }
    }

    /// <summary>True when <paramref name="obj"/> is a held-back marker: <c>heldBack: true</c> and at most a <c>secretType</c>.</summary>
    private static bool IsHeldBack(JsonObject obj) =>
        obj["heldBack"] is JsonValue held && held.TryGetValue<bool>(out var isHeld) && isHeld
        && obj.All(p => p.Key is "heldBack" or "secretType");

    // The pattern types SecretRedactor finds in text, each once.
    private static IEnumerable<string> Flagged(string text)
    {
        var redacted = SecretRedactor.Redact(text);
        if (ReferenceEquals(redacted, text) || redacted == text)
            return [];
        var before = Marker().Matches(text).Select(m => m.Groups["type"].Value).ToHashSet(StringComparer.Ordinal);
        var after = Marker().Matches(redacted).Select(m => m.Groups["type"].Value).Distinct(StringComparer.Ordinal).Where(t => !before.Contains(t)).ToList();
        return after.Count > 0 ? after : ["secret"];
    }

    private static JsonNode? RedactStrings(JsonNode node) => node switch
    {
        JsonObject obj => new JsonObject(obj.Select(p => KeyValuePair.Create(p.Key, p.Value is null ? null : RedactStrings(p.Value)))),
        JsonArray array => new JsonArray(array.Select(n => n is null ? null : RedactStrings(n)).ToArray()),
        JsonValue value when value.TryGetValue<string>(out var text) => JsonValue.Create(SecretRedactor.Redact(text)),
        _ => node.DeepClone(),
    };

    // Every object's properties in ordinal order, so the same value always serialises to the same bytes.
    private static JsonNode? Sorted(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => KeyValuePair.Create(p.Key, Sorted(p.Value)))),
        JsonArray array => new JsonArray(array.Select(Sorted).ToArray()),
        null => null,
        _ => node.DeepClone(),
    };

    [GeneratedRegex(@"\A[a-z][a-z0-9-]*\z")]
    private static partial Regex HarnessName();

    [GeneratedRegex(@"\[redacted:(?<type>[a-z-]+)\]")]
    private static partial Regex Marker();
}

/// <summary>A value in a configuration document that should have been held back: the entry, and the kind of secret found.</summary>
/// <param name="Key">The entry's key, or for an MCP server's env or header, the key with <c>/env/NAME</c> or <c>/headers/NAME</c> after it.</param>
/// <param name="Type">A <see cref="SecretRedactor"/> pattern type, or <c>env</c>, <c>header</c> or <c>held-back-content</c> for a value that is never sent.</param>
public sealed record ConfigurationSecret(string Key, string Type);

/// <summary>What <see cref="ConfigurationDocument.Parse"/> made of a document: the document and its files, or why it was refused.</summary>
public sealed record ConfigurationDocumentParse(
    ConfigurationDocument? Document,
    IReadOnlyDictionary<string, byte[]> Files,
    ConfigurationDocumentRefusal? Refusal,
    string? Problem,
    IReadOnlyList<ConfigurationSecret> Secrets)
{
    internal static ConfigurationDocumentParse Valid(ConfigurationDocument document, IReadOnlyDictionary<string, byte[]> files) =>
        new(document, files, null, null, []);

    internal static ConfigurationDocumentParse Invalid(string problem) =>
        new(null, new Dictionary<string, byte[]>(), ConfigurationDocumentRefusal.Invalid, problem, []);

    internal static ConfigurationDocumentParse TooLarge(string problem) =>
        new(null, new Dictionary<string, byte[]>(), ConfigurationDocumentRefusal.TooLarge, problem, []);

    internal static ConfigurationDocumentParse Secret(IReadOnlyList<ConfigurationSecret> secrets) =>
        new(null, new Dictionary<string, byte[]>(), ConfigurationDocumentRefusal.Secret,
            "The document holds values that are never stored: " + string.Join(", ", secrets.Select(s => $"{s.Key} ({s.Type})")) + ".", secrets);
}

/// <summary>Why a configuration document was refused.</summary>
public enum ConfigurationDocumentRefusal
{
    /// <summary>It does not follow the format: an unknown kind, a key that does not fit its kind, a duplicate key.</summary>
    Invalid,

    /// <summary>It holds a value that should have been held back.</summary>
    Secret,

    /// <summary>A file or the whole document is over <see cref="ConfigurationSizePolicy"/>.</summary>
    TooLarge,
}
