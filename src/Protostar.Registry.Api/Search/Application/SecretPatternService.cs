using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Search;

/// <summary>Serves the secret patterns a client holds values back with before upload (ADR 0007).</summary>
/// <remarks>
/// The patterns are <see cref="SecretRedactor"/>'s, the same ones the registry checks every incoming configuration with, so a
/// client that runs them never sends what the registry would refuse as <c>configuration-secret</c>.
/// </remarks>
public sealed class SecretPatternService
{
    /// <summary>The secret patterns, in the order they run, and the version that names them.</summary>
    public SecretPatternSet List(RegistryCaller caller)
    {
        using var activity = ProtostarTelemetry.StartService<SecretPatternService>();
        var served = SecretRedactor.Served;
        activity.Resource(ProtostarAttributes.ResourceKinds.SecretPatterns).Caller(caller).Items(served.Patterns.Count).Outcome(ProtostarOutcome.Ok);
        return served;
    }
}
