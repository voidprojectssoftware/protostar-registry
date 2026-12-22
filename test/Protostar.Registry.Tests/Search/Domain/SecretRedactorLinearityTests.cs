using System.Buffers;
using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Tests.Search.Domain;

/// <summary>Contract tests for how long <see cref="SecretRedactor"/> may take, and what it does when a pattern runs out of time.</summary>
/// <remarks>
/// Redaction runs inline in chunk appends and redacted reads, so a pattern that backtracks quadratically lets anyone who
/// can upload text tie up the server's CPU (registry#80: a 400 KB base64url blob took 160 s). Each input here is shaped
/// to make one pattern start and fail an attempt at every position it can. The tests time a megabyte of each shape
/// against a sixteenth of a megabyte of the same shape and bound the growth, not the time: a linear scan grows about
/// 16 times, a quadratic one about 256 times, and a busy machine slows both runs alike. A pattern that backtracks for
/// minutes on the megabyte runs out of <see cref="SecretRedactor.MatchTimeout"/> instead, and the text comes back
/// unscannable, which fails the test as well. The class runs alone so the rest of the suite does not share its cores.
/// </remarks>
[Collection(nameof(RedactorTiming))]
public sealed class SecretRedactorLinearityTests
{
    private const int Megabyte = 1_000_000;
    private const int Sixteenth = Megabyte / 16;

    // Linear growth is 16, quadratic 256; this sits between them, a factor of four from each.
    private const double MostGrowth = 64;

    // Each size is timed this many times, interleaved, and the fastest of each counts: a pause from the scheduler or
    // the collector lengthens some runs, never shortens one.
    private const int Runs = 3;

    // Below this the sixteenth counts as this long, so a scan too quick to time steadily cannot make a linear
    // megabyte look quadratic. A quadratic pattern spends far longer than this on the sixteenth.
    private static readonly TimeSpan SmallestSixteenth = TimeSpan.FromMilliseconds(2);

    // A backstop for growth that hides under the timeout: no run of a megabyte may take this long, however busy the
    // machine. Linear runs take a fraction of a second.
    private static readonly TimeSpan Ceiling = TimeSpan.FromSeconds(30);

    private static string Fill(string unit, int length)
    {
        var text = new StringBuilder(length + unit.Length);
        while (text.Length < length)
            text.Append(unit);
        return text.ToString(0, length);
    }

    private static string Base64Url(int length)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var random = new Random(80);
        return string.Create(length, random, (span, r) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = alphabet[r.Next(alphabet.Length)];
        });
    }

    private static string Dotted(int length)
    {
        var text = new StringBuilder(length + 16);
        for (var i = 0; text.Length < length; i++)
            text.Append('a').Append(i).Append('.');
        return text.ToString(0, length);
    }

    public static TheoryData<string> Shapes() =>
    [
        "base64url", "dotted", "dashed", "token-colons", "token-equals", "open-quotes", "escaped-open-quotes",
        "jwt-starts", "openai-starts", "pem-headers", "url-schemes", "connection-strings", "bearers", "name-value-pairs",
        "github-starts", "spaces",
    ];

    // Each shape ends with, or is made of, the words that switch the slow patterns' prefilters on.
    private static string Adversarial(string shape, int length) => shape switch
    {
        "base64url" => Base64Url(length) + " token",
        "dotted" => Dotted(length) + " token",
        "dashed" => Fill("a-", length) + " token",
        "token-colons" => Fill("token:", length),
        "token-equals" => Fill("token=", length),
        "open-quotes" => Fill("password: \"", length),
        "escaped-open-quotes" => Fill("\\\"password\\\":\\\"x ", length),
        "jwt-starts" => Fill("eyJ-", length),
        "openai-starts" => Fill("sk-", length),
        "pem-headers" => Fill("-----BEGIN " + "RSA PRIVATE KEY-----", length),
        "url-schemes" => Dotted(length) + "://u:p",
        "connection-strings" => Fill("password=a;", length),
        "bearers" => Fill("Bearer ", length / 2) + Fill("a-", length / 2),
        "name-value-pairs" => Fill("\"name\":\"DB_PASSWORD\",\"value\":\"", length),
        "github-starts" => Fill("gh" + "p_", length),
        "spaces" => "token" + Fill(" ", length) + "x",
        _ => throw new ArgumentOutOfRangeException(nameof(shape)),
    };

    /// <summary>
    /// Times <paramref name="redact"/> on <paramref name="sixteenth"/> and <paramref name="megabyte"/> and fails if the
    /// megabyte's time grows faster than linearly, if any run of it passes <see cref="Ceiling"/>, or if
    /// <paramref name="redact"/> says a pattern ran out of time.
    /// </summary>
    private static void AssertLinear(string what, string sixteenth, string megabyte, Func<string, bool> redact)
    {
        Assert.True(redact(sixteenth), $"The {what} sixteenth came back unscannable.");

        var fastestSixteenth = TimeSpan.MaxValue;
        var fastestMegabyte = TimeSpan.MaxValue;
        for (var run = 0; run < Runs; run++)
        {
            fastestSixteenth = Min(fastestSixteenth, Time(what, "sixteenth", sixteenth, redact));
            var took = Time(what, "megabyte", megabyte, redact);
            Assert.True(took < Ceiling, $"Redacting the {what} megabyte took {took.TotalMilliseconds:F0} ms.");
            fastestMegabyte = Min(fastestMegabyte, took);
        }

        var growth = fastestMegabyte / Max(fastestSixteenth, SmallestSixteenth);
        Assert.True(growth < MostGrowth,
            $"Redacting the {what} megabyte took {fastestMegabyte.TotalMilliseconds:F1} ms and its sixteenth "
            + $"{fastestSixteenth.TotalMilliseconds:F1} ms: {growth:F0} times longer for 16 times the text.");
    }

    private static TimeSpan Time(string what, string size, string text, Func<string, bool> redact)
    {
        GC.Collect();
        GC.WaitForPendingFinalizers();
        var watch = Stopwatch.StartNew();
        var scanned = redact(text);
        watch.Stop();
        Assert.True(scanned, $"The {what} {size} came back unscannable after {watch.ElapsedMilliseconds} ms.");
        return watch.Elapsed;
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;

    [Theory]
    [MemberData(nameof(Shapes))]
    public void A_megabyte_shaped_to_backtrack_is_redacted_in_linear_time(string shape)
    {
        // Every pattern runs, whatever the prefilters would skip.
        using (SecretRedactor.WithoutPrefilters())
            AssertLinear(shape, Adversarial(shape, Sixteenth), Adversarial(shape, Megabyte),
                text => SecretRedactor.Redact(text) != SecretRedactor.Unscannable);
    }

    [Fact]
    public void A_gmail_style_response_line_is_redacted_in_linear_time()
    {
        // The issue's sample: a tool result holding a Gmail API response, a megabyte of base64url beside a nextPageToken.
        static string Line(int length) =>
            "{\"type\":\"user\",\"message\":{\"content\":[{\"type\":\"tool_result\",\"content\":\"{\\\"messages\\\":[{\\\"payload\\\":{\\\"body\\\":{\\\"data\\\":\\\""
            + Base64Url(length) + "\\\"}}}],\\\"nextPageToken\\\":\\\"0123456789\\\"}\"}]}}";

        AssertLinear("Gmail line", Line(Sixteenth), Line(Megabyte), line =>
        {
            var output = new ArrayBufferWriter<byte>();
            JsonLineRedactor.Redact(Encoding.UTF8.GetBytes(line), output);
            return !Encoding.UTF8.GetString(output.WrittenSpan).Contains("unscannable");
        });
    }

    [Fact]
    public void Every_pattern_has_the_match_timeout()
    {
        foreach (var (type, regex) in SecretRedactor.Regexes)
            Assert.True(regex.MatchTimeout == SecretRedactor.MatchTimeout, $"The pattern {type} has a match timeout of {regex.MatchTimeout}.");
        Assert.True(SecretRedactor.MatchTimeout > TimeSpan.Zero && SecretRedactor.MatchTimeout != Regex.InfiniteMatchTimeout);
    }

    // A pattern that backtracks exponentially on a run of a's that does not end the text, with a tiny timeout.
    private static readonly Regex Catastrophic = new("^(a+)+$", RegexOptions.None, TimeSpan.FromMilliseconds(20));

    private static readonly string Unscannable = new string('a', 40) + "! with a password=hunter2-supersecret";

    [Fact]
    public void Text_a_pattern_cannot_finish_scanning_comes_back_as_one_marker()
    {
        using var added = SecretRedactor.WithAddedPattern(Catastrophic);

        Assert.Equal("[redacted:unscannable]", SecretRedactor.Redact(Unscannable));
        Assert.Equal("password=[redacted:secret]", SecretRedactor.Redact("password=hunter2-supersecret"));
    }

    [Fact]
    public void A_json_string_that_cannot_be_scanned_becomes_the_marker_and_the_line_stays_json()
    {
        var line = System.Text.Json.JsonSerializer.Serialize(new { slow = Unscannable, fine = "plain words" });
        var output = new ArrayBufferWriter<byte>();

        using (SecretRedactor.WithAddedPattern(Catastrophic))
            JsonLineRedactor.Redact(Encoding.UTF8.GetBytes(line + "\n" + Unscannable), output);

        var lines = Encoding.UTF8.GetString(output.WrittenSpan).Split('\n');
        Assert.Equal("""{"slow":"[redacted:unscannable]","fine":"plain words"}""", lines[0]);
        Assert.Equal("[redacted:unscannable]", lines[1]);
    }
}

/// <summary>Tests that time the redactor run one at a time and alone, so the rest of the suite does not slow them.</summary>
[CollectionDefinition(nameof(RedactorTiming), DisableParallelization = true)]
public sealed class RedactorTiming;
