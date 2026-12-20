using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Infrastructure;
using Xunit;

namespace Protostar.Registry.Acceptance.ObjectStore;

/// <summary>The contract against the <c>s3</c> provider, over RustFS 1.0.5 (the image the AppHost and compose file run), a fresh bucket per test.</summary>
public sealed class S3BlobStoreContract : BlobStoreContract, IClassFixture<RustFsContainer>
{
    public S3BlobStoreContract(RustFsContainer rustFs)
        : base(new Dictionary<string, string?>
        {
            ["ObjectStore:Provider"] = "s3",
            ["ObjectStore:ServiceUrl"] = rustFs.Url,
            ["ObjectStore:AccessKey"] = RustFsContainer.AccessKey,
            ["ObjectStore:SecretKey"] = RustFsContainer.SecretKey,
            ["ObjectStore:Bucket"] = $"contract-{Guid.NewGuid():N}",
        })
    {
    }
}

/// <summary>The contract against the <c>filesystem</c> provider, a fresh folder per test, plus the keys only it has to refuse.</summary>
public sealed class FileSystemBlobStoreContract : BlobStoreContract
{
    private readonly string _root;

    public FileSystemBlobStoreContract()
        : this(Path.Combine(Path.GetTempPath(), $"protostar-blob-contract-{Guid.NewGuid():N}"))
    {
    }

    private FileSystemBlobStoreContract(string root)
        : base(new Dictionary<string, string?> { ["ObjectStore:Provider"] = "filesystem", ["ObjectStore:Root"] = root }) =>
        _root = root;

    public override void Dispose()
    {
        if (Directory.Exists(_root))
            Directory.Delete(_root, recursive: true);
        base.Dispose();
    }

    [Theory]
    [InlineData("../outside")]
    [InlineData("transcripts/../../outside")]
    [InlineData("transcripts/./x")]
    [InlineData("/rooted")]
    [InlineData("trailing/")]
    [InlineData("double//slash")]
    [InlineData("back\\slash")]
    [InlineData("c:/drive")]
    [InlineData("transcripts/.hidden")]
    [InlineData("")]
    public async Task A_key_that_could_leave_the_root_or_hide_is_refused(string key)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Store.PutAsync(key, Bytes("x"), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => ReadAsync(key));
        await Assert.ThrowsAsync<ArgumentException>(() => Store.DeleteAsync(key, CancellationToken.None));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(_root)!, "outside")));
    }

    [Fact]
    public async Task A_blob_is_a_file_under_the_root_and_nothing_else_is_left_beside_it()
    {
        await Store.PutAsync("transcripts/o/t/r1/0-a.jsonl.gz", Bytes("x"), CancellationToken.None);

        var files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(_root, f));
        Assert.Equal([Path.Combine("transcripts", "o", "t", "r1", "0-a.jsonl.gz")], files);
    }

    [Fact]
    public async Task A_temporary_file_a_crashed_put_left_is_not_listed()
    {
        await Store.PutAsync("transcripts/x", Bytes("x"), CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(_root, "transcripts", ".x.0123.tmp"), "partial");

        Assert.Equal(["transcripts/x"], (await ListAllAsync("transcripts/")).Select(b => b.Key));
    }

    [Fact]
    public async Task Deleting_the_last_blob_in_a_folder_removes_the_folders_it_emptied()
    {
        await Store.PutAsync("transcripts/o/t1/r1/0-a", Bytes("x"), CancellationToken.None);
        await Store.PutAsync("transcripts/o/t2/r1/0-a", Bytes("x"), CancellationToken.None);

        await Store.DeleteAsync("transcripts/o/t1/r1/0-a", CancellationToken.None);

        Assert.False(Directory.Exists(Path.Combine(_root, "transcripts", "o", "t1")));
        Assert.True(Directory.Exists(Path.Combine(_root, "transcripts", "o", "t2", "r1")));
        Assert.True(Directory.Exists(_root));
    }

    [Fact]
    public async Task A_put_whose_folder_is_a_blob_fails_and_leaves_the_blob()
    {
        await Store.PutAsync("held/f", Bytes("blob"), CancellationToken.None);

        // A file stands where the folder must go: an "already exists" that no retry fixes, so it surfaces.
        await Assert.ThrowsAsync<IOException>(() => Store.PutAsync("held/f/inside", Bytes("x"), CancellationToken.None));

        Assert.Equal("blob", await ReadAsync("held/f"));
        Assert.Equal(["held/f"], (await ListAllAsync("held/")).Select(b => b.Key));
    }

    [Fact]
    public async Task Puts_and_deletes_racing_in_one_folder_lose_no_put()
    {
        var keys = Enumerable.Range(0, 200).Select(i => $"churn/f/{i:D3}").ToList();
        await Parallel.ForEachAsync(keys, new ParallelOptions { MaxDegreeOfParallelism = 16 }, async (key, ct) =>
        {
            await Store.PutAsync(key + "-gone", Bytes("x"), ct);
            await Store.DeleteAsync(key + "-gone", ct);
            await Store.PutAsync(key, Bytes(key), ct);
        });

        Assert.Equal(keys, (await ListAllAsync("churn/")).Select(b => b.Key));
    }
}

/// <summary>A RustFS container for one contract class, labelled like the scenario containers so Ryuk removes it if the run dies.</summary>
public sealed class RustFsContainer : IAsyncLifetime
{
    public const string AccessKey = "contract-access-key";
    public const string SecretKey = "contract-secret-key-0123456789abcdefghij";
    private const int S3Port = 9000;

    private readonly IContainer _container = new ContainerBuilder("rustfs/rustfs:1.0.5")
        .WithLabel(RegistryInfrastructure.Label, "objectstore-contract")
        .WithEnvironment("RUSTFS_ACCESS_KEY", AccessKey)
        .WithEnvironment("RUSTFS_SECRET_KEY", SecretKey)
        .WithPortBinding(S3Port, assignRandomHostPort: true)
        // Not /health, which answers 200 while S3 requests still get 503. Serving, S3 refuses an anonymous listing.
        .WithWaitStrategy(Wait.ForUnixContainer().UntilHttpRequestIsSucceeded(r => r.ForPort(S3Port).ForPath("/").ForStatusCode(System.Net.HttpStatusCode.Forbidden)))
        .Build();

    public string Url => $"http://{_container.Hostname}:{_container.GetMappedPublicPort(S3Port)}";

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}
