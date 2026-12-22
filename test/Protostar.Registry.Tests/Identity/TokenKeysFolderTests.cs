using System.Security.Cryptography.X509Certificates;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting.Internal;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Tests.Identity;

/// <summary>Contract tests for <see cref="TokenKeysFolder"/>. What the database says is given here; that it is asked is an acceptance scenario.</summary>
public sealed class TokenKeysFolderTests : IDisposable
{
    private readonly string _parent = Directory.CreateTempSubdirectory("protostar-token-keys-").FullName;

    private string Folder => Path.Combine(_parent, "keys");

    public void Dispose() => Directory.Delete(_parent, recursive: true);

    [Fact]
    public void The_first_start_makes_a_key_for_each_role_and_says_so()
    {
        var made = TokenKeysFolder.LoadOrMake(Folder, NoAccounts);

        Assert.True(made.Made);
        Assert.True(made.Signing.HasPrivateKey);
        Assert.True(made.Encryption.HasPrivateKey);
        Assert.Equal(X509KeyUsageFlags.DigitalSignature, KeyUsage(made.Signing));
        Assert.Equal(X509KeyUsageFlags.KeyEncipherment, KeyUsage(made.Encryption));
        Assert.True(made.Signing.NotAfter > DateTime.Now.AddYears(9));
    }

    [Fact]
    public void Every_later_start_loads_the_same_keys_without_asking_the_database()
    {
        var first = TokenKeysFolder.LoadOrMake(Folder, NoAccounts);

        var second = TokenKeysFolder.LoadOrMake(Folder, () => throw new InvalidOperationException("The database was asked."));

        Assert.False(second.Made);
        Assert.Equal(first.Signing.Thumbprint, second.Signing.Thumbprint);
        Assert.Equal(first.Encryption.Thumbprint, second.Encryption.Thumbprint);
    }

    [Fact]
    public void No_keys_beside_a_database_with_accounts_is_refused_saying_what_to_restore()
    {
        var error = Assert.Throws<InvalidOperationException>(() => TokenKeysFolder.LoadOrMake(Folder, () => true));

        Assert.Contains("OpenIddict__KeysFolder", error.Message);
        Assert.Contains("backup", error.Message);
        Assert.Contains(TokenKeysFolder.MakeCommand, error.Message);
        Assert.False(Directory.Exists(Folder));
    }

    [Fact]
    public void Keys_another_instance_made_while_the_database_was_asked_are_used()
    {
        TokenCertificates? others = null;

        var mine = TokenKeysFolder.LoadOrMake(Folder, () =>
        {
            others = TokenKeysFolder.LoadOrMake(Folder, NoAccounts);
            return true;
        });

        Assert.Equal(others!.Signing.Thumbprint, mine.Signing.Thumbprint);
        Assert.False(mine.Made);
    }

    [Fact]
    public async Task Instances_that_start_together_all_use_one_set()
    {
        using var together = new Barrier(8);

        var sets = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Factory.StartNew(() => TokenKeysFolder.LoadOrMake(Folder, () =>
        {
            together.SignalAndWait(TimeSpan.FromSeconds(30));
            return false;
        }), TaskCreationOptions.LongRunning)));

        Assert.Single(sets, set => set.Made);
        Assert.Single(sets.Select(set => (set.Signing.Thumbprint, set.Encryption.Thumbprint)).Distinct());
        Assert.Equal(["current"], Directory.GetFileSystemEntries(Folder).Select(Path.GetFileName));
    }

    [Fact]
    public void Only_the_registrys_user_can_read_them()
    {
        if (OperatingSystem.IsWindows())
            return;

        TokenKeysFolder.LoadOrMake(Folder, NoAccounts);

        const UnixFileMode others = UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        foreach (var path in Directory.GetFileSystemEntries(Folder, "*", SearchOption.AllDirectories).Append(Folder))
            Assert.Equal(UnixFileMode.None, File.GetUnixFileMode(path) & others);
    }

    [Fact]
    public void A_set_with_a_file_missing_is_refused_and_not_completed()
    {
        TokenKeysFolder.LoadOrMake(Folder, NoAccounts);
        var encryption = Path.Combine(Folder, "current", "encryption.pfx");
        File.Delete(encryption);

        var error = Assert.Throws<InvalidOperationException>(() => TokenKeysFolder.LoadOrMake(Folder, NoAccounts));

        Assert.Contains(encryption, error.Message);
        Assert.False(File.Exists(encryption));
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Development")]
    public void The_setting_is_used_in_any_environment_and_a_database_that_does_not_answer_makes_no_keys(string environment)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["OpenIddict:KeysFolder"] = Folder,
            ["ConnectionStrings:registrydb"] = "Host=127.0.0.1;Port=1;Username=x;Password=secret;Timeout=1",
        }).Build();

        var error = Assert.Throws<InvalidOperationException>(() => TokenCertificates.Load(configuration, new HostingEnvironment { EnvironmentName = environment }));

        Assert.Contains("ConnectionStrings__registrydb", error.Message);
        Assert.DoesNotContain("secret", error.Message);
        Assert.False(Directory.Exists(Folder));

        // With the command that gives lost keys up, the database is not asked.
        Assert.True(TokenCertificates.Load(configuration, new HostingEnvironment { EnvironmentName = environment }, giveUpLostKeys: true)!.Made);
    }

    private static bool NoAccounts() => false;

    private static X509KeyUsageFlags KeyUsage(X509Certificate2 certificate) =>
        certificate.Extensions.OfType<X509KeyUsageExtension>().Single().KeyUsages;
}
