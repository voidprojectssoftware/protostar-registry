using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Migrations.feature's script rule: what <c>migrate --script</c> prints, applied with psql (registry#327).</summary>
[Binding]
public sealed class MigrationScriptSteps
{
    private const string UpToDate = "-- The database is up to date; there is nothing to apply.";

    private readonly RegistryScenario _scenario;
    private string? _script;
    private (long ExitCode, string Output)? _applied;

    public MigrationScriptSteps(RegistryScenario scenario) => _scenario = scenario;

    private string Script => _script ?? throw new InvalidOperationException("No script has been made.");

    [Given("a database migrated to {string}, the last migration v0.12.0 shipped")]
    public async Task GivenADatabaseMigratedTo(string migration)
    {
        await _scenario.CreateDatabaseAsync();
        await _scenario.MigrateToAsync(migration);
        Assert.Equal(migration, (await _scenario.AppliedMigrationsAsync())[^1]);
    }

    [When("the operator applies what \"migrate --script\" prints for it with psql")]
    public async Task WhenTheOperatorAppliesTheScript()
    {
        _script = await PrintScriptAsync();
        Assert.DoesNotContain(UpToDate, _script);
        _applied = await RegistryInfrastructure.RunPsqlAsync(_scenario.Database, _script);
    }

    [Then("psql applied it without an error")]
    public void ThenPsqlAppliedItWithoutAnError()
    {
        var (exitCode, output) = _applied ?? throw new InvalidOperationException("No script has been applied.");
        Assert.True(exitCode == 0, $"psql exited {exitCode} applying the script migrate --script printed:\n{output}");
    }

    [Then("the database records every migration the registry ships")]
    public async Task ThenTheDatabaseRecordsEveryMigration() =>
        Assert.Equal(_scenario.ShippedMigrations(), await _scenario.AppliedMigrationsAsync());

    [Then("\"migrate --script\" now says the database is up to date")]
    public async Task ThenTheScriptSaysUpToDate() =>
        Assert.Equal(UpToDate, (await PrintScriptAsync()).Trim());

    [Then("applying the same script again with psql changes nothing")]
    public async Task ThenApplyingTheScriptAgainChangesNothing()
    {
        var schema = await SchemaAsync();
        var rows = await _scenario.TableRowCountsAsync();
        var migrations = await _scenario.AppliedMigrationsAsync();

        var (exitCode, output) = await RegistryInfrastructure.RunPsqlAsync(_scenario.Database, Script);

        Assert.True(exitCode == 0, $"psql exited {exitCode} applying the script a second time:\n{output}");
        Assert.Equal(schema, await SchemaAsync());
        Assert.Equal(rows, await _scenario.TableRowCountsAsync());
        Assert.Equal(migrations, await _scenario.AppliedMigrationsAsync());
    }

    private async Task<string> PrintScriptAsync()
    {
        var run = await _scenario.RunCommandLineAsync(["migrate", "--script"]);
        Assert.True(run.ExitCode == 0, $"migrate --script exited {run.ExitCode}:\n{run.Error}");
        return run.Output;
    }

    // Every column with its type, nullability and default, every index, and every constraint, in the public schema.
    private async Task<string> SchemaAsync()
    {
        var columns = await _scenario.QueryAsync(
            """
            SELECT table_name, column_name, data_type, is_nullable, coalesce(column_default, '')
            FROM information_schema.columns WHERE table_schema = 'public' ORDER BY table_name, column_name
            """);
        var indexes = await _scenario.QueryAsync("""SELECT indexdef FROM pg_indexes WHERE schemaname = 'public' ORDER BY indexdef""");
        var constraints = await _scenario.QueryAsync(
            """
            SELECT conrelid::regclass::text, conname, pg_get_constraintdef(oid)
            FROM pg_constraint WHERE connamespace = 'public'::regnamespace ORDER BY 1, 2
            """);
        return string.Join("\n", columns.Concat(indexes).Concat(constraints).Select(row => string.Join("|", row)));
    }
}
