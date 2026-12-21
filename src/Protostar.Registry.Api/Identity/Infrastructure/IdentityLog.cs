namespace Protostar.Registry.Api.Identity;

/// <summary>The Identity feature's log lines, source-generated (ADR 0011).</summary>
/// <remarks>Never a token, code, cookie or secret.</remarks>
internal static partial class IdentityLog
{
    /// <remarks>The client id is the public URL of the client's metadata document, which the client publishes as its name.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "Fetching the client metadata document {ClientId} failed.")]
    public static partial void ClientMetadataDocumentNotFetched(this ILogger logger, Exception exception, Uri clientId);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in offers {Providers}. Registration is {Registration}: any account these providers sign in may join.")]
    public static partial void SignInOffered(this ILogger logger, string providers, string registration);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nobody can sign in: GitHub is the only sign-in this registry offers, and it needs {Settings}.")]
    public static partial void NobodyCanSignIn(this ILogger logger, string settings);

    /// <remarks>
    /// A warning because it is the only notice an operator gets who turned the key on for a registry with users: which tokens have no
    /// tag cannot be told from what the database holds.
    /// </remarks>
    [LoggerMessage(Level = LogLevel.Warning, Message = "Access tokens made without {Settings} are refused, because a sign-in key is set. " +
        "Whoever has one from before then makes a new one. Browsers signed in before then sign in again.")]
    public static partial void SignInKeySet(this ILogger logger, string settings);
}
