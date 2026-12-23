using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>The real registry API, in process, configured as a production deployment against one scenario's database and object store.</summary>
/// <remarks>
/// <para>
/// The environment is <c>Production</c>, so the host takes the same path a deployment does: token certificates from PFX
/// files, migrations at startup, the client seeder running, no Development sign-in and no
/// Scalar UI. Settings go in with <c>UseSetting</c>, not <c>ConfigureAppConfiguration</c>, because Program reads some of
/// them (the connection string, the certificate paths) before the host is built.
/// </para>
/// <para>
/// By default the host runs on TestServer. With <c>kestrel</c> it runs on Kestrel over HTTPS on a loopback port, as a
/// deployment does: the telemetry scenarios need that, because only Kestrel writes the boundary log of a request that
/// failed (TestServer hands the exception to the client instead), and the requests then cross a real socket. The
/// certificate is a self-signed one for <c>localhost</c>, made for the host, which only <see cref="RegistryScenario"/>'s
/// clients trust.
/// </para>
/// <para>
/// One thing differs from production, only here: <see cref="AcceptanceSignIn"/> stands in for GitHub. Data Protection
/// keys go where a deployment keeps them, in the scenario's database, encrypted with the token encryption certificate,
/// so two hosts over one database share them (<c>SeveralInstances.feature</c>); keys the registry would keep on local disk
/// stay in the host instead (<see cref="InstanceLocalKeyStorage"/>). The orphan sweep, the background
/// reprocessing pass and the compaction worker are off, because work that started on its own could interleave with a
/// scenario's steps. The reprocessing scenarios run a pass themselves; the compaction scenarios turn the worker on
/// (<c>Compaction:Enabled</c>) or compact a session themselves.
/// </para>
/// </remarks>
public sealed class RegistryFactory : WebApplicationFactory<Program>
{
    private readonly string _database;
    private readonly ScenarioObjectStore _objectStore;
    private readonly Action<IServiceCollection>? _services;
    private readonly IReadOnlyDictionary<string, string> _settings;

    /// <param name="database">The scenario's database.</param>
    /// <param name="objectStore">The scenario's bucket or folder, on the run's provider (<see cref="ScenarioObjectStore"/>).</param>
    /// <param name="services">Test-only services a scenario adds to the host, such as a probe tool; <c>null</c> for none.</param>
    /// <param name="settings">Settings a scenario adds or overrides, such as <c>Database:Migrate</c>; <c>null</c> for none.</param>
    /// <param name="kestrel">Run on Kestrel over HTTPS on a loopback port instead of TestServer.</param>
    public RegistryFactory(
        string database, ScenarioObjectStore objectStore, Action<IServiceCollection>? services = null, IReadOnlyDictionary<string, string>? settings = null,
        bool kestrel = false)
    {
        if (kestrel)
        {
            Certificate = LocalhostCertificate();
            UseKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.UseHttps(Certificate)));
        }

        _database = database;
        _objectStore = objectStore;
        _services = services;
        _settings = settings ?? new Dictionary<string, string>();
    }

    /// <summary>The certificate Kestrel serves, or <c>null</c> on TestServer.</summary>
    public X509Certificate2? Certificate { get; }

    /// <summary>Where Kestrel listens, such as <c>https://127.0.0.1:41234</c>; only once the server has started on Kestrel.</summary>
    public Uri KestrelAddress =>
        new(Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single());

    /// <summary>What the registry has logged at Warning and above since it started.</summary>
    public CapturedLogs Logs { get; } = new();

    /// <summary>Holds one of the registry's database commands when a scenario arms it, and nothing otherwise (registry#341).</summary>
    public CommandGate Commands { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(Environments.Production);
        foreach (var (key, value) in HostSettings(_database, _objectStore, _settings))
            builder.UseSetting(key, value);

        builder.ConfigureLogging(logging => logging.AddProvider(Logs));

        builder.ConfigureTestServices(services =>
        {
            services.AddTransient<IStartupFilter, AcceptanceSignIn>();
            InstanceLocalKeyStorage.AddTo(services);
            QueryWarningsThrow.AddTo(services);
            Commands.Install(services);
            _services?.Invoke(services);
        });
    }

    /// <summary>The configuration of a scenario's registry: the production settings over its database and object store, then <paramref name="settings"/>.</summary>
    /// <remarks>Shared with <see cref="RegistryScenario.RunCommandAsync"/>, so an operator command runs with its registry's own settings.</remarks>
    public static IReadOnlyDictionary<string, string> HostSettings(
        string database, ScenarioObjectStore objectStore, IReadOnlyDictionary<string, string> settings)
    {
        var certificates = RegistryInfrastructure.Certificates;
        var all = new Dictionary<string, string>(objectStore.Settings())
        {
            ["ConnectionStrings:registrydb"] = RegistryInfrastructure.ConnectionString(database),
            ["ObjectStore:OrphanSweepEnabled"] = "false",
            ["Reprocessing:Enabled"] = "false",
            ["Compaction:Enabled"] = "false",
            ["OpenIddict:SigningCertificate:Path"] = certificates.SigningPath,
            ["OpenIddict:SigningCertificate:Password"] = certificates.Password,
            ["OpenIddict:EncryptionCertificate:Path"] = certificates.EncryptionPath,
            ["OpenIddict:EncryptionCertificate:Password"] = certificates.Password,
            // A GitHub app, as every deployment has. Its secret is never sent anywhere: GitHub's side is replaced in this suite.
            ["GitHub:ClientId"] = "acceptance-client",
            ["GitHub:ClientSecret"] = "acceptance-secret",
            ["Logging:LogLevel:Default"] = "Warning",
            // Every scenario but FirstAccount.feature's runs as every release before ADR 0020 did, so that each still shows what it showed then:
            // they are the proof that with the setting off nothing changed. Those scenarios leave the setting out (Unset), as an operator does.
            ["SignIn:FirstAccountIsAdministrator"] = "false",
            // TestServer has no request body size feature, so every upload would warn that its limit was not applied.
            ["Logging:LogLevel:Microsoft.AspNetCore.Routing.EndpointRoutingMiddleware"] = "Error",
        };
        // PROTOSTAR_ACCEPTANCE_SIGN_IN_KEY=on runs every registry with a sign-in key, one for the whole run, unless a scenario chooses its
        // own: CI runs the features tagged @sign-in-key so, to show that what works without the key works with it (ADR 0017 section 8).
        if (WithSignInKey)
            all["SignIn:Key"] = RunSignInKey;
        foreach (var (key, value) in settings)
        {
            if (ReferenceEquals(value, Unset))
                all.Remove(key);
            else
                all[key] = value;
        }

        return all;
    }

    /// <summary>A scenario's setting with this value is left out of the registry's configuration, rather than set.</summary>
    public static readonly string Unset = new(['(', 'u', 'n', 's', 'e', 't', ')']);

    /// <summary>Whether this run gives every registry a sign-in key (<c>PROTOSTAR_ACCEPTANCE_SIGN_IN_KEY=on</c>).</summary>
    public static bool WithSignInKey { get; } = Environment.GetEnvironmentVariable("PROTOSTAR_ACCEPTANCE_SIGN_IN_KEY") == "on";

    private static readonly string RunSignInKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private static X509Certificate2 LocalhostCertificate()
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("localhost");
        names.AddIpAddress(IPAddress.Loopback);
        request.CertificateExtensions.Add(names.Build());
        using var created = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(7));
        // Through PFX, so the private key is one Kestrel's TLS stack can use on Linux.
        return X509CertificateLoader.LoadPkcs12(created.Export(X509ContentType.Pfx), null);
    }
}
