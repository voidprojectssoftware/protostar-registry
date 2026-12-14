using Microsoft.Extensions.Configuration;
using Protostar.Registry.Api.Infrastructure;
using Xunit;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Contract tests for <see cref="SchemaMigration.UnknownMigrations"/> and <see cref="SchemaMigration.TryReadMode"/>.</summary>
public sealed class SchemaMigrationTests
{
    private static readonly string[] ThisBuild = ["20260101000000_First", "20260201000000_Second", "20260301000000_Third"];

    [Fact]
    public void A_database_with_every_migration_of_this_build_has_none_unknown() =>
        Assert.Empty(SchemaMigration.UnknownMigrations(ThisBuild, ThisBuild));

    [Fact]
    public void A_database_behind_this_build_has_none_unknown() =>
        Assert.Empty(SchemaMigration.UnknownMigrations(ThisBuild, ["20260101000000_First"]));

    [Fact]
    public void An_empty_database_has_none_unknown() =>
        Assert.Empty(SchemaMigration.UnknownMigrations(ThisBuild, []));

    [Fact]
    public void A_database_a_newer_build_migrated_has_its_migrations_unknown_in_history_order() =>
        Assert.Equal(
            ["20260401000000_Fourth", "20260501000000_Fifth"],
            SchemaMigration.UnknownMigrations(ThisBuild, [.. ThisBuild, "20260401000000_Fourth", "20260501000000_Fifth"]));

    [Fact]
    public void A_migration_this_build_does_not_have_is_unknown_even_when_the_database_lacks_some_it_does() =>
        Assert.Equal(
            ["20260215000000_FromABranch"],
            SchemaMigration.UnknownMigrations(ThisBuild, ["20260101000000_First", "20260215000000_FromABranch"]));

    [Theory]
    [InlineData(null, MigrationMode.Apply)]
    [InlineData("", MigrationMode.Apply)]
    [InlineData("apply", MigrationMode.Apply)]
    [InlineData("Validate", MigrationMode.Validate)]
    [InlineData(" OFF ", MigrationMode.Off)]
    public void The_mode_is_apply_unless_the_setting_names_another(string? value, MigrationMode expected)
    {
        Assert.True(SchemaMigration.TryReadMode(Configuration(value), out var mode, out var error));
        Assert.Equal(expected, mode);
        Assert.Null(error);
    }

    [Theory]
    [InlineData("manual")]
    [InlineData("1")]
    [InlineData("true")]
    public void Any_other_value_is_refused_with_the_three_it_takes(string value)
    {
        Assert.False(SchemaMigration.TryReadMode(Configuration(value), out _, out var error));
        Assert.Contains("Database:Migrate", error);
        Assert.Contains($"'{value}'", error);
        Assert.Contains("apply, validate or off", error);
    }

    private static IConfiguration Configuration(string? mode) =>
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Database:Migrate"] = mode }).Build();
}
