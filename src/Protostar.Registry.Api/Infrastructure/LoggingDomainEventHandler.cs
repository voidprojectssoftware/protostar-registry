using System.Reflection;
using Microsoft.Extensions.Logging;
using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>
/// Logs every domain event. The placeholder consumer until real handlers exist; registered as an open
/// generic so it handles every event type. Remove or keep alongside real handlers as features land.
/// </summary>
/// <remarks>
/// It logs the event's type name and its <see cref="Guid"/> properties (<c>OwnerId=..., ProjectId=...</c>), never the
/// record itself: a record's <c>ToString()</c> prints every field, and <see cref="Projects.ProjectRemoteAttached"/>'s
/// <c>Remote</c> is a git remote URL, which can carry a user name and token. Only Guids are ids the registry made, so a
/// string or a number on a new event is left out without anyone having to remember to.
/// </remarks>
public sealed class LoggingDomainEventHandler<TEvent> : IDomainEventHandler<TEvent> where TEvent : IDomainEvent
{
    // The event type's Guid properties, read once per event type.
    private static readonly PropertyInfo[] Ids = typeof(TEvent)
        .GetProperties(BindingFlags.Public | BindingFlags.Instance)
        .Where(p => p.PropertyType == typeof(Guid) || p.PropertyType == typeof(Guid?))
        .OrderBy(p => p.MetadataToken)
        .ToArray();

    private readonly ILogger<LoggingDomainEventHandler<TEvent>> _logger;

    public LoggingDomainEventHandler(ILogger<LoggingDomainEventHandler<TEvent>> logger) => _logger = logger;

    public Task HandleAsync(TEvent domainEvent, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartHandler<LoggingDomainEventHandler<TEvent>>();
        if (_logger.IsEnabled(LogLevel.Information))
            _logger.DomainEventRaised(typeof(TEvent).Name, DescribeIds(domainEvent));
        activity.Outcome(ProtostarOutcome.Ok);
        return Task.CompletedTask;
    }

    /// <summary>The event's Guid properties as <c>Name=value</c> pairs, in declaration order: what the log line carries.</summary>
    public static string DescribeIds(TEvent domainEvent) =>
        string.Join(", ", Ids.Select(p => $"{p.Name}={p.GetValue(domainEvent)}"));
}
