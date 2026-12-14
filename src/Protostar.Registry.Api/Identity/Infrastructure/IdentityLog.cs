namespace Protostar.Registry.Api.Identity;

/// <summary>The Identity feature's log lines, source-generated (ADR 0011).</summary>
/// <remarks>Never a token, code, cookie or secret.</remarks>
internal static partial class IdentityLog
{
    /// <remarks>The client id is the public URL of the client's metadata document, which the client publishes as its name.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "Fetching the client metadata document {ClientId} failed.")]
    public static partial void ClientMetadataDocumentNotFetched(this ILogger logger, Exception exception, Uri clientId);
}
