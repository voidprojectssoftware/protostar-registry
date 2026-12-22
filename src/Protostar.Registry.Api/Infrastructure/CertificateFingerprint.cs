using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The operator's command <c>certificate-fingerprint</c>: what the CLI shows about a certificate it does not know, read on the server (ADR 0019).</summary>
/// <remarks>
/// On a home network Caddy makes the certificate itself, so nothing on another machine can vouch for it. The CLI asks its user to compare the
/// key's fingerprint with the one this prints. It is the SHA-256 of the certificate's SubjectPublicKeyInfo, so it stays the same when the
/// certificate is renewed with the same key. It is public: every TLS connection carries the certificate.
/// </remarks>
public static class CertificateFingerprint
{
    /// <summary>The command: <c>certificate-fingerprint [SERVER]</c>.</summary>
    public const string Command = "certificate-fingerprint";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    /// <summary>The fingerprint of a certificate's public key: <c>sha256/</c> and the hash in base64.</summary>
    public static string Of(X509Certificate2 certificate) =>
        "sha256/" + Convert.ToBase64String(SHA256.HashData(certificate.PublicKey.ExportSubjectPublicKeyInfo()));

    /// <summary>Prints the fingerprint of the certificate served at <c>PublicOrigin</c>, and returns the exit code.</summary>
    /// <param name="configuration">The registry's settings.</param>
    /// <param name="args">
    /// The command and, if the registry's own address does not lead to it from inside the container, the server to ask instead, such as
    /// <c>caddy</c>. That server is still asked for the certificate of <c>PublicOrigin</c>.
    /// </param>
    /// <param name="output">For the fingerprint, and nothing else.</param>
    /// <param name="messages">For everything said to a person.</param>
    public static async Task<int> RunAsync(IConfiguration configuration, string[] args, TextWriter output, TextWriter messages)
    {
        if (args.Length > 2 || args is [_, var option] && (option.StartsWith('-') || string.IsNullOrWhiteSpace(option)))
        {
            await messages.WriteLineAsync($"Usage: {Command} [SERVER], where SERVER is who to ask when the registry's own address does not work from here, such as caddy");
            return 1;
        }

        if (PublicOrigin.From(configuration) is not { } origin || origin.Scheme != Uri.UriSchemeHttps)
        {
            await messages.WriteLineAsync($"The registry has no https address ({PublicOrigin.Key}), so there is no certificate to look at.");
            return 1;
        }

        var server = args.Length == 2 ? args[1] : origin.IdnHost;
        using var limit = new CancellationTokenSource(Timeout);
        var trusted = false;
        try
        {
            using var client = new TcpClient();
            await client.ConnectAsync(server, origin.Port, limit.Token);
            // Any certificate is accepted, because this only reads it: nothing is sent.
            await using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: false, (_, _, _, errors) =>
            {
                trusted = errors == SslPolicyErrors.None;
                return true;
            });
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = origin.IdnHost }, limit.Token);
            using var certificate = new X509Certificate2(tls.RemoteCertificate!);
            await output.WriteLineAsync(Of(certificate));
        }
        catch (Exception exception) when (exception is SocketException or IOException or System.Security.Authentication.AuthenticationException or OperationCanceledException)
        {
            await messages.WriteLineAsync(
                $"No certificate for {origin.IdnHost} from {server}:{origin.Port}: {(exception is OperationCanceledException ? "no answer in time." : exception.Message)} " +
                "Is whatever serves HTTPS running? Its log says whether it could get a certificate.");
            return 1;
        }

        await messages.WriteLineAsync(trusted
            ? $"An authority this machine trusts signed the certificate of {origin.GetLeftPart(UriPartial.Authority)}, so nobody has to compare this."
            : $"This is the key of {origin.GetLeftPart(UriPartial.Authority)}. protostar shows the same line the first time a machine connects: compare the two, and accept only if they are equal.");
        return 0;
    }
}
