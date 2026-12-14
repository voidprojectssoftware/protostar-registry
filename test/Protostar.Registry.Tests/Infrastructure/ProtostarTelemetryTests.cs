using System.Diagnostics;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>The registry's span helpers: names, the refusal rule, and what a recorded failure carries (ADR 0011).</summary>
[Collection(nameof(ProcessWideTelemetry))]
public sealed class ProtostarTelemetryTests : IDisposable
{
    private readonly ActivityListener _listener;
    private readonly List<Activity> _stopped = [];

    public ProtostarTelemetryTests()
    {
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == ProtostarTelemetry.SourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
            ActivityStopped = activity => { lock (_stopped) _stopped.Add(activity); },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    public void Dispose() => _listener.Dispose();

    [Fact]
    public void A_service_span_is_named_for_the_service_and_the_method_without_Async()
    {
        using var activity = PushAsync();

        Assert.NotNull(activity);
        Assert.Equal("SkillPushService.Push", activity.DisplayName);
        Assert.Equal(ActivityKind.Internal, activity.Kind);
    }

    [Fact]
    public void A_pass_is_the_root_of_its_own_trace()
    {
        using var request = ProtostarTelemetry.StartService<SkillPushService>("RequestAsync");
        using var pass = ProtostarTelemetry.StartPass<SkillPushService>();

        Assert.NotNull(pass);
        Assert.Equal("SkillPushService.Pass", pass.DisplayName);
        Assert.Null(pass.Parent);
        Assert.NotEqual(request!.TraceId, pass.TraceId);
    }

    [Fact]
    public void A_refusal_records_its_slug_and_leaves_the_status_unset()
    {
        using var activity = PushAsync();

        activity.Refused(SkillPushError.StaleVersion);

        Assert.Equal(ActivityStatusCode.Unset, activity!.Status);
        Assert.Equal("refused", activity.GetTagItem(ProtostarAttributes.Outcome));
        Assert.Equal("stale-version", activity.GetTagItem(ProtostarAttributes.Refusal));
    }

    [Fact]
    public void A_library_failure_is_recorded_without_its_message()
    {
        using var activity = PushAsync();
        var failure = Thrown(new InvalidOperationException("canary-library-message"));

        ProtostarTelemetry.RecordFailure(activity, failure);

        Assert.Equal(ActivityStatusCode.Error, activity!.Status);
        Assert.Null(activity.StatusDescription);
        Assert.Equal(typeof(InvalidOperationException).FullName, activity.GetTagItem(ProtostarAttributes.ErrorType));
        var exception = Assert.Single(activity.Events, e => e.Name == "exception");
        Assert.DoesNotContain(exception.Tags, t => t.Value is string text && text.Contains("canary-library-message", StringComparison.Ordinal));
        Assert.Contains(exception.Tags, t => t.Key == ProtostarAttributes.ExceptionStacktrace && t.Value is string stack && stack.Contains(nameof(Thrown), StringComparison.Ordinal));
    }

    [Fact]
    public void Our_failure_is_recorded_with_its_message()
    {
        using var activity = PushAsync();
        var failure = Thrown(new SkillNameTakenException("code-review"));

        ProtostarTelemetry.RecordFailure(activity, failure);

        Assert.Equal(failure.Message, activity!.StatusDescription);
        var exception = Assert.Single(activity.Events, e => e.Name == "exception");
        Assert.Contains(exception.Tags, t => t.Key == ProtostarAttributes.ExceptionMessage && Equals(t.Value, failure.Message));
    }

    [Fact]
    public void A_failure_that_leaves_two_spans_is_one_event_and_two_errors()
    {
        using var outer = ProtostarTelemetry.StartService<SkillPushService>("OuterAsync");
        var inner = ProtostarTelemetry.StartService<SkillPushService>("InnerAsync");
        var failure = Thrown(new InvalidOperationException("boom"));

        ProtostarTelemetry.RecordFailure(inner, failure);
        inner!.Dispose();
        ProtostarTelemetry.RecordFailure(outer, failure);

        Assert.Single(inner.Events);
        Assert.Empty(outer!.Events);
        Assert.Equal(ActivityStatusCode.Error, outer.Status);
    }

    [Fact]
    public void Nothing_happens_when_nobody_listens()
    {
        _listener.Dispose();

        var activity = PushAsync();

        Assert.Null(activity);
        activity.Resource(ProtostarAttributes.ResourceKinds.Skill, Guid.NewGuid(), "code-review", 3).Outcome(ProtostarOutcome.Ok);
        ProtostarTelemetry.RecordFailure(activity, new InvalidOperationException());
    }

    // Named like a service method, so the span is named for it.
    private static Activity? PushAsync() => ProtostarTelemetry.StartService<SkillPushService>();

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
