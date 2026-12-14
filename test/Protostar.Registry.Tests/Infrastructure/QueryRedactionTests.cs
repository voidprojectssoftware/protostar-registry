using Microsoft.Extensions.Hosting;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Server and client spans keep a query's keys and drop its values, which can be search text (ADR 0011).</summary>
public sealed class QueryRedactionTests
{
    [Theory]
    [InlineData("?q=canary-secret-words&kind=session", "?q=Redacted&kind=Redacted")]
    [InlineData("q=a%20b", "?q=Redacted")]
    [InlineData("?flag&limit=5", "?flag=Redacted&limit=Redacted")]
    [InlineData("?q=a=b", "?q=Redacted")]
    public void Every_value_is_redacted_and_every_key_kept(string query, string expected) =>
        Assert.Equal(expected, Extensions.RedactQuery(query));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void No_query_is_nothing(string? query) => Assert.Equal(string.Empty, Extensions.RedactQuery(query));
}
