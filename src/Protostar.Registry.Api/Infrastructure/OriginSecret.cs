using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Primitives;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The secret a front door adds to every request, when the <c>OriginSecret</c> settings give it: a request without it did not come through the front door.</summary>
/// <remarks>
/// <para>
/// For a registry whose own address is public although a front door is meant to be the only way in, such as a Lambda
/// function URL behind CloudFront (ADR 0015). The front door sets the <see cref="Header"/> header, replacing any the client
/// sent, and <see cref="OriginSecretMiddleware.UseOriginSecret"/> refuses every request that does not carry an accepted value.
/// Unset, which is the default, nothing is checked.
/// </para>
/// <para>
/// <c>OriginSecret:Current</c> turns the check on. <c>OriginSecret:Previous</c> is accepted as well, so the value can be
/// rotated without refusing anything while the front door still sends the old one. A setting that is present but could not
/// work (empty, not sendable as a header, <c>Previous</c> alone, a misspelled key) stops startup instead of leaving the
/// check off. No message holds a value.
/// </para>
/// <para>Only SHA-256 hashes of the values are kept, so every comparison is between inputs of the same length.</para>
/// </remarks>
public sealed class OriginSecret
{
    /// <summary>The configuration section (environment variables <c>OriginSecret__Current</c> and <c>OriginSecret__Previous</c>).</summary>
    public const string Section = "OriginSecret";

    /// <summary>The request header the front door puts the secret in.</summary>
    public const string Header = "Protostar-Origin-Secret";

    private const string Current = "Current";
    private const string Previous = "Previous";

    private readonly byte[][] _accepted;

    private OriginSecret(IEnumerable<string> accepted) => _accepted = accepted.Select(Hash).ToArray();

    /// <summary>The configured secret, or <c>null</c> when no <c>OriginSecret</c> setting is present.</summary>
    /// <exception cref="InvalidOperationException">A setting is present and cannot work. The message names it, never its value.</exception>
    public static OriginSecret? From(IConfiguration configuration)
    {
        var section = configuration.GetSection(Section);
        var settings = section.GetChildren().ToList();
        // An empty value beside real settings is only how a section reads when it was copied key by key, as the test host does.
        if (section.Value is { } own && (own.Length > 0 || settings.Count == 0))
            throw new InvalidOperationException($"{Section} has no value of its own. Set {Section}__{Current}, and {Section}__{Previous} while rotating.");

        if (settings.Count == 0)
            return null;

        foreach (var setting in settings)
        {
            if (!Is(setting, Current) && !Is(setting, Previous))
                throw new InvalidOperationException($"{Section}__{setting.Key} is not a setting. Use {Section}__{Current} and {Section}__{Previous}.");
            // Visible ASCII only: a header cannot carry a line break, and loses the spaces around its value on the way.
            if (string.IsNullOrEmpty(setting.Value) || setting.Value.Any(c => c is < '!' or > '~'))
                throw new InvalidOperationException(
                    $"{Section}__{setting.Key} is set but is empty or has a space, a line break or another character that is not visible ASCII. " +
                    "Give the value the front door sends, or remove the setting.");
        }

        if (!settings.Any(setting => Is(setting, Current)))
            throw new InvalidOperationException($"{Section}__{Previous} is set without {Section}__{Current}.");

        return new OriginSecret(settings.Select(setting => setting.Value!));
    }

    /// <summary>Whether <paramref name="presented"/>, the request's <see cref="Header"/> values, is exactly one value and an accepted one.</summary>
    /// <remarks>Constant time in what is accepted: hashes are compared, and every one of them whether or not an earlier one matched.</remarks>
    public bool Accepts(StringValues presented)
    {
        if (presented.Count != 1)
            return false;

        var hash = Hash(presented[0] ?? string.Empty);
        var matches = false;
        foreach (var accepted in _accepted)
            matches |= CryptographicOperations.FixedTimeEquals(hash, accepted);
        return matches;
    }

    private static bool Is(IConfigurationSection setting, string key) => string.Equals(setting.Key, key, StringComparison.OrdinalIgnoreCase);

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));
}

/// <summary>Refuses requests that do not carry the configured <see cref="OriginSecret"/>.</summary>
public static class OriginSecretMiddleware
{
    /// <summary>Answers a bare 403 to every request without an accepted <see cref="OriginSecret.Header"/>, except on the readiness path; does nothing when <paramref name="secret"/> is <c>null</c>.</summary>
    /// <remarks>
    /// <para>
    /// Call it first in the pipeline, so a refused request reaches nothing that reads its body, authenticates it or opens a
    /// database connection. The refusal has no body, and is recorded on the request's span as <c>origin-secret</c>.
    /// </para>
    /// <para>
    /// Exactly <c>/alive</c> is exempt, for the Lambda Web Adapter's readiness check, which does not come through the front
    /// door. Routing also matches <c>/alive/</c> and <c>/ALIVE</c>; those are refused. An exempt request runs the liveness
    /// endpoint here and goes no further: authentication would otherwise look at a cookie anyone sent with it, and one naming
    /// an unknown Data Protection key makes the registry read its keys from the database.
    /// </para>
    /// <para>The header is taken off an accepted request, so nothing after this can log it or pass it on.</para>
    /// </remarks>
    public static IApplicationBuilder UseOriginSecret(this IApplicationBuilder app, OriginSecret? secret)
    {
        if (secret is null)
            return app;

        return app.Use((context, next) =>
        {
            if (context.Request.Path.Value == Microsoft.Extensions.Hosting.Extensions.AlivenessEndpointPath && context.GetEndpoint()?.RequestDelegate is { } alive)
                return alive(context);

            if (secret.Accepts(context.Request.Headers[OriginSecret.Header]))
            {
                context.Request.Headers.Remove(OriginSecret.Header);
                return next(context);
            }

            Activity.Current?.Refused("origin-secret");
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return Task.CompletedTask;
        });
    }
}
