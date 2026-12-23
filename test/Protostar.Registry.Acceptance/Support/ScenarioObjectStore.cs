using Amazon.Runtime;
using Amazon.S3;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Where one scenario's registry keeps blobs: its own bucket on the shared RustFS, or its own temporary folder.</summary>
/// <remarks>
/// <para>
/// The run's provider is <c>s3</c> unless the environment variable <see cref="ProviderVariable"/> says <c>filesystem</c>
/// (ADR 0013). CI runs the whole suite on <c>s3</c>, then the features tagged <c>@object-store</c> (the ones that put, read,
/// list or delete blobs) once more on <c>filesystem</c>, so the folder adapter is driven by the whole registry and not only
/// by the contract suite:
/// </para>
/// <code>PROTOSTAR_ACCEPTANCE_OBJECT_STORE=filesystem dotnet test test/Protostar.Registry.Acceptance --filter Category=object-store</code>
/// <para>
/// Features that read S3 itself (the telemetry scenarios name the bucket in their spans) are not tagged, and fail on
/// <c>filesystem</c>.
/// </para>
/// </remarks>
public sealed class ScenarioObjectStore
{
    /// <summary>The environment variable that picks the run's provider: <c>s3</c> (or unset) or <c>filesystem</c>.</summary>
    public const string ProviderVariable = "PROTOSTAR_ACCEPTANCE_OBJECT_STORE";

    /// <summary>The run's provider, as the registry's <c>ObjectStore:Provider</c> takes it.</summary>
    public static string RunProvider { get; } = ReadRunProvider();

    /// <summary>The provider this scenario's registry runs on.</summary>
    public string Provider { get; } = RunProvider;

    /// <summary>This scenario's bucket on the shared RustFS, used when <see cref="Provider"/> is <c>s3</c>.</summary>
    public string Bucket { get; } = "acceptance-" + Guid.NewGuid().ToString("N")[..20];

    /// <summary>This scenario's folder, used when <see cref="Provider"/> is <c>filesystem</c>; the registry creates it.</summary>
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "protostar-acceptance-" + Guid.NewGuid().ToString("N"));

    /// <summary>The <c>ObjectStore:*</c> settings that point the registry at this scenario's store.</summary>
    public IReadOnlyDictionary<string, string> Settings() => Provider == "filesystem"
        ? new Dictionary<string, string>
        {
            ["ObjectStore:Provider"] = "filesystem",
            ["ObjectStore:Root"] = Root,
        }
        : new Dictionary<string, string>
        {
            ["ObjectStore:Provider"] = "s3",
            ["ObjectStore:ServiceUrl"] = RegistryInfrastructure.ObjectStoreUrl,
            ["ObjectStore:AccessKey"] = RegistryInfrastructure.AccessKey,
            ["ObjectStore:SecretKey"] = RegistryInfrastructure.SecretKey,
            ["ObjectStore:Bucket"] = Bucket,
        };

    /// <summary>Creates this scenario's bucket ahead of the registry, when the provider is <c>s3</c>; does nothing on <c>filesystem</c>.</summary>
    /// <remarks>
    /// For registries that start at the same moment: each would otherwise create the bucket on first use, and RustFS can answer a list
    /// in a bucket another client is still creating with Access Denied. That race is the object store's, not the one a scenario is about.
    /// </remarks>
    public async Task CreateBucketAsync()
    {
        if (Provider == "filesystem")
            return;
        using var s3 = new AmazonS3Client(
            new BasicAWSCredentials(RegistryInfrastructure.AccessKey, RegistryInfrastructure.SecretKey),
            new AmazonS3Config { ServiceURL = RegistryInfrastructure.ObjectStoreUrl, ForcePathStyle = true, AuthenticationRegion = "us-east-1" });
        await s3.PutBucketAsync(Bucket);
    }

    /// <summary>Removes the scenario's folder; a bucket is left to go with the RustFS container.</summary>
    public void Remove()
    {
        if (Directory.Exists(Root))
            Directory.Delete(Root, recursive: true);
    }

    private static string ReadRunProvider()
    {
        var value = Environment.GetEnvironmentVariable(ProviderVariable)?.Trim().ToLowerInvariant();
        return value switch
        {
            null or "" or "s3" => "s3",
            "filesystem" => "filesystem",
            _ => throw new InvalidOperationException($"{ProviderVariable} is '{value}'; it takes s3 or filesystem."),
        };
    }
}
