using Protostar.Registry.Api.Infrastructure;
using Xunit;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Contract tests for the <c>s3</c> settings on <see cref="ObjectStoreOptions"/>: their defaults and which credential shapes start.</summary>
public sealed class ObjectStoreOptionsTests
{
    [Fact]
    public void Path_style_and_bucket_creation_are_on_by_default_so_self_hosted_stores_behave_as_before()
    {
        var options = new ObjectStoreOptions();

        Assert.True(options.ForcePathStyle);
        Assert.True(options.CreateBucket);
    }

    [Theory]
    [InlineData("access", "secret")]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData(" ", null)]
    public void Both_keys_or_neither_is_a_whole_configuration(string? accessKey, string? secretKey) =>
        Assert.True(ObjectStoreOptions.S3CredentialsAreWhole(new ObjectStoreOptions { AccessKey = accessKey, SecretKey = secretKey }));

    [Theory]
    [InlineData("access", null)]
    [InlineData("access", "")]
    [InlineData(null, "secret")]
    [InlineData(" ", "secret")]
    public void One_key_without_the_other_is_refused(string? accessKey, string? secretKey) =>
        Assert.False(ObjectStoreOptions.S3CredentialsAreWhole(new ObjectStoreOptions { AccessKey = accessKey, SecretKey = secretKey }));

    [Theory]
    [InlineData("access", "secret", true)]
    [InlineData(null, null, false)]
    [InlineData("", " ", false)]
    public void Static_keys_are_used_only_when_both_are_set(string? accessKey, string? secretKey, bool expected) =>
        Assert.Equal(expected, new ObjectStoreOptions { AccessKey = accessKey, SecretKey = secretKey }.HasStaticKeys);
}
