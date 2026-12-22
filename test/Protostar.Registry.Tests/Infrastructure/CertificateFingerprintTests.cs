using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Contract tests for <see cref="CertificateFingerprint"/>.</summary>
public sealed class CertificateFingerprintTests
{
    // openssl pkey -pubin -outform der | openssl dgst -sha256 -binary | base64, over the certificate below.
    private const string Pem =
        """
        -----BEGIN CERTIFICATE-----
        MIIBjTCCATOgAwIBAgIUVdZD06s3yeRmEl7axLzcllaE0e8wCgYIKoZIzj0EAwIw
        GzEZMBcGA1UEAwwQZmluZ2VycHJpbnQtdGVzdDAgFw0yNjEyMjIwNDE3MjVaGA8y
        MTI2MTEyODA0MTcyNVowGzEZMBcGA1UEAwwQZmluZ2VycHJpbnQtdGVzdDBZMBMG
        ByqGSM49AgEGCCqGSM49AwEHA0IABMySbHR+43PiczG1B0Kl+UTAaMGQr6ZSAwXP
        ThpvKQIu7SwmofZ1ZN7lltoVLTwOukTXhnYwlrvIH40bDijr1TKjUzBRMB0GA1Ud
        DgQWBBT66izIxu+VhKcWtfE1pjw+eZ7sNTAfBgNVHSMEGDAWgBT66izIxu+VhKcW
        tfE1pjw+eZ7sNTAPBgNVHRMBAf8EBTADAQH/MAoGCCqGSM49BAMCA0gAMEUCIHNU
        O3SwF892fLxLv36JT1XZZofkXkc0ULNFLYyB7DGLAiEAslhPGwcByqSLC+B4tKnh
        gsbviOkX9naQleu1MrmaUNY=
        -----END CERTIFICATE-----
        """;

    [Fact]
    public void It_is_what_openssl_computes_over_the_public_key()
    {
        using var certificate = X509Certificate2.CreateFromPem(Pem);

        Assert.Equal("sha256/L6dLqnmeuUweepyy+PslyQcPIOv2bMozLBBZzGvGIfI=", CertificateFingerprint.Of(certificate));
    }

    [Fact]
    public void Another_certificate_for_the_same_key_has_the_same_fingerprint()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var first = Certificate(key, 1);
        using var renewed = Certificate(key, 2);

        Assert.NotEqual(first.Thumbprint, renewed.Thumbprint);
        Assert.Equal(CertificateFingerprint.Of(first), CertificateFingerprint.Of(renewed));
    }

    [Fact]
    public async Task The_command_prints_the_fingerprint_of_what_the_named_server_serves_and_nothing_else()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var made = Certificate(key, 1);
        using var served = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pkcs12), null);
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var serving = ServeAsync(listener, served);

        // The registry's address does not resolve here, as registry.local does not in a container.
        var (exit, output, messages) = await RunAsync($"https://registry.invalid:{((IPEndPoint)listener.LocalEndpoint).Port}", "127.0.0.1");

        await serving;
        Assert.True(exit == 0, messages);
        Assert.Equal(CertificateFingerprint.Of(made) + Environment.NewLine, output);
        Assert.Contains("https://registry.invalid", messages);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("http://registry.example.com")]
    [InlineData("https://127.0.0.1:1")]
    public async Task Without_a_certificate_to_read_it_fails_with_nothing_on_standard_output(string? publicOrigin)
    {
        var (exit, output, messages) = await RunAsync(publicOrigin);

        Assert.Equal(1, exit);
        Assert.Empty(output);
        Assert.NotEmpty(messages);
    }

    private static async Task<(int Exit, string Output, string Messages)> RunAsync(string? publicOrigin, params string[] arguments)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["PublicOrigin"] = publicOrigin }).Build();
        using var output = new StringWriter();
        using var messages = new StringWriter();
        var exit = await CertificateFingerprint.RunAsync(configuration, [CertificateFingerprint.Command, .. arguments], output, messages);
        return (exit, output.ToString(), messages.ToString());
    }

    private static async Task ServeAsync(TcpListener listener, X509Certificate2 certificate)
    {
        using var client = await listener.AcceptTcpClientAsync();
        await using var tls = new SslStream(client.GetStream());
        await tls.AuthenticateAsServerAsync(certificate);
        await tls.ReadAsync(new byte[1]);
    }

    private static X509Certificate2 Certificate(ECDsa key, int serial) =>
        new CertificateRequest("CN=registry.invalid", key, HashAlgorithmName.SHA256)
            .Create(new X500DistinguishedName("CN=registry.invalid"), X509SignatureGenerator.CreateForECDsa(key),
                DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1), [(byte)serial])
            .CopyWithPrivateKey(key);
}
