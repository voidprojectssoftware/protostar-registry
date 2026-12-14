using System.Diagnostics;
using Protostar.Registry.Api.Skills;
using Protostar.Registry.ServiceDefaults;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>An <c>exception</c> event a library records on its own span keeps the type and stack but not a library message (ADR 0011, registry#193).</summary>
[Collection(nameof(ProcessWideTelemetry))]
public sealed class ForeignExceptionSpanEventTests : IDisposable
{
    // A source of the test's own, standing in for a library's (System.Net.Http, Npgsql) that calls Activity.AddException itself.
    private const string LibraryName = "Protostar.Registry.Tests.SomeLibrary";
    private static readonly ActivitySource Library = new(LibraryName);

    private readonly ActivityListener _sampler;

    public ForeignExceptionSpanEventTests()
    {
        ForeignExceptionSpanEvents.Install();
        _sampler = new ActivityListener
        {
            // By name: comparing with Library here would create it while the listener is being added, and miss it.
            ShouldListenTo = source => source.Name == LibraryName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(_sampler);
    }

    public void Dispose() => _sampler.Dispose();

    [Fact]
    public void A_library_exception_recorded_by_a_library_keeps_its_type_and_stack_but_not_its_message()
    {
        using var activity = Library.StartActivity("PUT");
        var thrown = Thrown(new HttpRequestException("Name or service not known (objectstore:9000)", Thrown(new IOException("canary-inner"))));

        activity!.AddException(thrown);

        var tags = Single(activity);
        Assert.Equal(typeof(HttpRequestException).FullName, tags["exception.type"]);
        Assert.Null(tags.GetValueOrDefault("exception.message"));
        var stack = Assert.IsType<string>(tags["exception.stacktrace"]);
        Assert.StartsWith(typeof(HttpRequestException).FullName!, stack, StringComparison.Ordinal);
        Assert.Contains(nameof(Thrown), stack, StringComparison.Ordinal);
        Assert.DoesNotContain("Name or service", stack, StringComparison.Ordinal);
        Assert.DoesNotContain("canary", stack, StringComparison.Ordinal);
    }

    [Fact]
    public void A_message_a_library_passes_in_its_own_tags_is_taken_out_too()
    {
        using var activity = Library.StartActivity("query");
        var thrown = Thrown(new InvalidOperationException("canary-library-message"));

        activity!.AddException(thrown, new TagList { { "exception.message", thrown.Message }, { "exception.stacktrace", thrown.ToString() } });

        var tags = Single(activity);
        Assert.DoesNotContain(tags.Values, v => v?.ToString()?.Contains("canary", StringComparison.Ordinal) == true);
    }

    [Fact]
    public void Our_exception_is_recorded_whole()
    {
        using var activity = Library.StartActivity("push");
        var ours = Thrown(new SkillNameTakenException("code-review"));

        activity!.AddException(ours);

        var tags = Single(activity);
        Assert.Equal(ours.Message, tags["exception.message"]);
        Assert.Equal(ours.ToString(), tags["exception.stacktrace"]);
    }

    private static Dictionary<string, object?> Single(Activity activity)
    {
        var recorded = Assert.Single(activity.Events);
        Assert.Equal("exception", recorded.Name);
        return recorded.Tags.ToDictionary(t => t.Key, t => t.Value);
    }

    private static Exception Thrown(Exception exception)
    {
        try
        {
            throw exception;
        }
        catch (Exception caught)
        {
            return caught;
        }
    }
}
