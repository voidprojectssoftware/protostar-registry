using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Infrastructure;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Migrations.feature: the registry's first start against a database nothing has touched.</summary>
[Binding]
public sealed class MigrationSteps
{
    private readonly RegistryScenario _scenario;
    private Exception? _startFailure;
    private string? _rowCountsBeforeStart;
    private IReadOnlyList<string>? _migrationsBeforeStart;
    private IReadOnlyList<Exception?>? _togetherFailures;

    public MigrationSteps(RegistryScenario scenario) => _scenario = scenario;

    [Given("an empty database")]
    public async Task GivenAnEmptyDatabase()
    {
        await _scenario.CreateDatabaseAsync();
        Assert.Equal(0, await _scenario.CountTablesAsync());
    }

    [Given("a database the registry has migrated and stored a user in")]
    public async Task GivenADatabaseTheRegistryHasMigratedAndStoredAUserIn()
    {
        await _scenario.StartAsync();
        await _scenario.SignInAsync("alice");
        await _scenario.StopAsync();
        _rowCountsBeforeStart = await _scenario.TableRowCountsAsync();
        _migrationsBeforeStart = await _scenario.AppliedMigrationsAsync();
    }

    [Given("the database records a migration this build does not know, {string}")]
    [When("the database records a migration this build does not know, {string}")]
    public async Task GivenTheDatabaseRecordsAMigrationThisBuildDoesNotKnow(string migration)
    {
        await _scenario.ExecuteAsync(
            $"""INSERT INTO "__EFMigrationsHistory" ("MigrationId", "ProductVersion") VALUES ('{migration}', '10.0.8')""");
        _rowCountsBeforeStart = await _scenario.TableRowCountsAsync();
        _migrationsBeforeStart = await _scenario.AppliedMigrationsAsync();
    }

    [Given("a database migrated only to this build's first migration")]
    public async Task GivenADatabaseMigratedOnlyToTheFirstMigration()
    {
        await _scenario.CreateDatabaseAsync();
        await _scenario.MigrateToFirstMigrationAsync();
        _rowCountsBeforeStart = await _scenario.TableRowCountsAsync();
        _migrationsBeforeStart = await _scenario.AppliedMigrationsAsync();
        Assert.Single(await _scenario.AppliedMigrationsAsync());
    }

    [When("the registry starts against it")]
    public Task WhenTheRegistryStartsAgainstIt() => StartAsync(null);

    [When("the registry starts against it with Database:Migrate set to {string}")]
    public Task WhenTheRegistryStartsAgainstItWithMigrate(string mode) =>
        StartAsync(new Dictionary<string, string> { ["Database:Migrate"] = mode });

    private async Task StartAsync(IReadOnlyDictionary<string, string>? settings)
    {
        try
        {
            await _scenario.StartAsync(settings: settings);
        }
        catch (Exception failure)
        {
            _startFailure = failure;
        }
    }

    [When("{int} registries start against it together")]
    public async Task WhenRegistriesStartTogether(int count) =>
        _togetherFailures = await _scenario.StartTogetherAsync(count, new Dictionary<string, string>
        {
            // EF logs each migration it applies at Information, so the scenario can count who applied what.
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Migrations"] = "Information",
        });

    [Then("every one of them started")]
    public async Task ThenEveryOneOfThemStarted()
    {
        var factories = _scenario.TogetherFactories;
        for (var i = 0; i < factories.Count; i++)
        {
            Assert.True(_togetherFailures![i] is null, $"Registry {i + 1} of {factories.Count} failed to start: {_togetherFailures[i]}");
            Assert.True(factories[i].Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested,
                $"Registry {i + 1} of {factories.Count} returned before serving:\n{string.Join("\n", factories[i].Logs.Entries)}");
            using var http = factories[i].CreateClient();
            var response = await http.GetAsync("/health");
            Assert.True(response.IsSuccessStatusCode, $"Registry {i + 1} of {factories.Count}: /health answered {(int)response.StatusCode}.");
        }
    }

    [Then("every migration the registry ships is applied, by exactly one of them")]
    public Task ThenEveryMigrationIsAppliedOnce() => AssertAppliedOnceAsync(_scenario.ShippedMigrations());

    [Then("every migration after the first is applied, by exactly one of them")]
    public Task ThenEveryMigrationAfterTheFirstIsAppliedOnce() => AssertAppliedOnceAsync(_scenario.ShippedMigrations().Skip(1).ToList());

    private async Task AssertAppliedOnceAsync(IReadOnlyList<string> expected)
    {
        Assert.Equal(_scenario.ShippedMigrations(), await _scenario.AppliedMigrationsAsync());
        var applying = _scenario.TogetherFactories
            .SelectMany(factory => factory.Logs.Entries)
            .Where(entry => entry.EventId.Id == RelationalEventId.MigrationApplying.Id)
            .Select(entry => expected.FirstOrDefault(entry.Message.Contains) ?? entry.Message)
            .ToList();
        Assert.Equal(expected.Order(StringComparer.Ordinal), applying.Order(StringComparer.Ordinal));
    }

    [Then("none of them logged an error while starting")]
    public void ThenNoneOfThemLoggedAnError()
    {
        var errors = _scenario.TogetherFactories.SelectMany(factory => factory.Logs.Entries).Where(entry => entry.Level >= LogLevel.Error).ToList();
        Assert.True(errors.Count == 0, "Starting together logged errors:\n" + string.Join("\n", errors));
    }

    [Then("the registry refuses to start, naming {string}")]
    public void ThenTheRegistryRefusesToStartNaming(string migration)
    {
        // Program returns before app.Run, so under WebApplicationFactory the start does not throw: the host just never starts.
        Assert.Null(_startFailure);
        Assert.False(_scenario.Factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested,
            "The registry started on a database a newer build migrated.");
        var refusal = Assert.Single(_scenario.Factory.Logs.Entries, entry => entry.Level == LogLevel.Critical);
        Assert.Contains(migration, refusal.ToString());
    }

    [Then("the registry refuses to start, naming every migration after the first")]
    public void ThenTheRegistryRefusesToStartNamingEveryMigrationAfterTheFirst()
    {
        Assert.Null(_startFailure);
        Assert.False(_scenario.Factory.Services.GetRequiredService<IHostApplicationLifetime>().ApplicationStarted.IsCancellationRequested,
            "The registry started on a database with pending migrations.");
        var refusal = Assert.Single(_scenario.Factory.Logs.Entries, entry => entry.Level == LogLevel.Critical).ToString();
        Assert.Contains("validate", refusal);
        using var scope = _scenario.Factory.Services.CreateScope();
        var shipped = scope.ServiceProvider.GetRequiredService<RegistryDbContext>().Database.GetMigrations().ToList();
        Assert.DoesNotContain(shipped[0], refusal);
        Assert.All(shipped.Skip(1), migration => Assert.Contains(migration, refusal));
    }

    [Then("the database is exactly as it was before the start")]
    public async Task ThenTheDatabaseIsExactlyAsItWas()
    {
        Assert.Equal(_migrationsBeforeStart, await _scenario.AppliedMigrationsAsync());
        Assert.Equal(_rowCountsBeforeStart, await _scenario.TableRowCountsAsync());
    }

    [Then("every migration the registry ships is applied")]
    public async Task ThenEveryMigrationIsApplied()
    {
        Assert.Null(_startFailure);
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<RegistryDbContext>();
        var shipped = db.Database.GetMigrations().ToList();
        Assert.NotEmpty(shipped);
        Assert.Equal(shipped, await db.Database.GetAppliedMigrationsAsync());
    }

    [Then("the registry logged no errors while starting")]
    public void ThenTheRegistryLoggedNoErrorsWhileStarting()
    {
        var errors = _scenario.Factory.Logs.Entries.Where(entry => entry.Level >= LogLevel.Error).ToList();
        Assert.True(errors.Count == 0, "The first start logged errors:\n" + string.Join("\n", errors));
    }

    [Then("the model has no changes that lack a migration")]
    public async Task ThenTheModelHasNoChangesThatLackAMigration()
    {
        await using var scope = _scenario.Factory.Services.CreateAsyncScope();
        Assert.False(scope.ServiceProvider.GetRequiredService<RegistryDbContext>().Database.HasPendingModelChanges(),
            "The model has changed since the last migration: add one with dotnet ef migrations add.");
    }

    [Then("the registry reports itself healthy")]
    public async Task ThenTheRegistryReportsItselfHealthy()
    {
        using var http = _scenario.CreateAnonymousClient();
        var response = await http.GetAsync("/health");
        Assert.True(response.IsSuccessStatusCode, $"/health answered {(int)response.StatusCode}.");
        Assert.Equal("Healthy", await response.Content.ReadAsStringAsync());
    }
}
