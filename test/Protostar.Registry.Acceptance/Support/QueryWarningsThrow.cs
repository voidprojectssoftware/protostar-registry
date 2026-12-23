using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Turns EF Core's query-shape warnings into exceptions in every scenario's registry, so a query that would log one fails its scenario.</summary>
/// <remarks>
/// <para>
/// In production these are only warnings, and a query no scenario runs should not answer 500 for one, so the registry itself leaves them
/// at Warning. Here they fail the scenario that runs the query (registry#335):
/// </para>
/// <list type="bullet">
/// <item><see cref="RelationalEventId.MultipleCollectionIncludeWarning"/>: a query that includes two or more collections chooses
/// <c>AsSplitQuery</c> or <c>AsSingleQuery</c> itself.</item>
/// <item><see cref="CoreEventId.FirstWithoutOrderByAndFilterWarning"/>: a <c>First</c> or <c>FirstOrDefault</c> that is not narrowed to
/// one row by a filter orders the rows, so the row it returns is always the same one.</item>
/// </list>
/// </remarks>
public static class QueryWarningsThrow
{
    /// <summary>The warnings a scenario's registry throws for.</summary>
    public static readonly EventId[] Events = [RelationalEventId.MultipleCollectionIncludeWarning, CoreEventId.FirstWithoutOrderByAndFilterWarning];

    /// <summary>Whether <paramref name="exception"/>, or one inside it, is one of these warnings thrown.</summary>
    public static bool IsOne(Exception? exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            if (e is InvalidOperationException && Events.Any(id => e.Message.Contains($"warning '{id.Name}'", StringComparison.Ordinal)))
                return true;
        }

        return false;
    }

    /// <summary>Adds the warnings to the context options the registry builds.</summary>
    public static void AddTo(IServiceCollection services) =>
        services.ConfigureDbContext<RegistryDbContext>(options => options.ConfigureWarnings(warnings => warnings.Throw(Events)));
}
