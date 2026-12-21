using System.Data.Common;
using System.Reflection;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Tests.Architecture;

/// <summary>Nothing in the API reaches the database or the object store around <see cref="StartupGate"/> (registry#287).</summary>
public sealed class StartupGateArchitectureTests
{
    private static readonly Assembly Api = typeof(StartupGate).Assembly;

    [Fact]
    public void Only_EF_Core_opens_database_connections()
    {
        // The gate stands in EF Core's connection interceptor, which none of these go through.
        var around = Api.GetTypes()
            .SelectMany(type => Il.MembersUsedBy(type).Select(member => (type, member)))
            .Where(use => use.member is MethodBase method && (
                method.DeclaringType is { } owner && (typeof(NpgsqlConnection).IsAssignableFrom(owner) || typeof(DbDataSource).IsAssignableFrom(owner) || owner == typeof(NpgsqlDataSourceBuilder)) ||
                method.DeclaringType == typeof(DbConnection) && method.Name.StartsWith("Open", StringComparison.Ordinal) ||
                method.DeclaringType == typeof(RelationalDatabaseFacadeExtensions) && method.Name == nameof(RelationalDatabaseFacadeExtensions.GetDbConnection)))
            .Select(use => $"{use.type.Name} calls {use.member.DeclaringType!.Name}.{use.member.Name}")
            .Distinct()
            .ToList();

        Assert.True(around.Count == 0,
            "Database connections the startup checks cannot hold back: " + string.Join("; ", around) + ". Go through RegistryDbContext.");
    }

    [Fact]
    public void Every_object_store_call_passes_the_gate()
    {
        var map = typeof(GatedBlobStore).GetInterfaceMap(typeof(IBlobStore));
        Assert.NotEmpty(map.TargetMethods);
        Assert.All(map.TargetMethods, method => Assert.Contains(Il.MembersUsedBy(Il.Body(method)), member =>
            member.DeclaringType == typeof(StartupGate) && member.Name == nameof(StartupGate.PassAsync)));
    }
}
