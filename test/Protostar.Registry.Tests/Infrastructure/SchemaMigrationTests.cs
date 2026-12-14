using Protostar.Registry.Api.Infrastructure;
using Xunit;

namespace Protostar.Registry.Tests.Infrastructure;

/// <summary>Contract tests for <see cref="SchemaMigration.UnknownMigrations"/>.</summary>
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
}
