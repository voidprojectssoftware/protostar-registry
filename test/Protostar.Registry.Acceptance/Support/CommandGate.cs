using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Holds one database command of the registry until the scenario lets it go on, so a step can finish another request in between.</summary>
/// <remarks>
/// <para>
/// Installed in every scenario's registry (<see cref="RegistryFactory.Commands"/>), and passive until armed: only the first
/// command after <see cref="HoldNext"/> that matches waits, before it is sent; every other command passes straight through.
/// A scenario arms it, starts the request to hold, waits until that request is held, sends the other request and waits for
/// its answer, then lets the first go on. That makes an interleaving that would otherwise need luck happen every time
/// (registry#341).
/// </para>
/// <para>
/// The points a memory scenario holds at are named by <see cref="BetweenFileAndVersions"/> and <see cref="BeforeMemorySave"/>.
/// </para>
/// </remarks>
public sealed class CommandGate : DbCommandInterceptor
{
    private Armed? _armed;

    /// <summary>The second statement of a split load of whole memory files: the file rows are read, their versions not yet.</summary>
    public static bool BetweenFileAndVersions(string sql) =>
        sql.TrimStart().StartsWith("SELECT", StringComparison.Ordinal) && sql.Contains("JOIN \"MemoryFileVersions\"", StringComparison.Ordinal);

    /// <summary>A save that changes a memory file, a version or a copy: everything it decides on was read before it.</summary>
    public static bool BeforeMemorySave(string sql) =>
        sql.Contains("UPDATE \"MemoryFile", StringComparison.Ordinal)
        || sql.Contains("INSERT INTO \"MemoryFile", StringComparison.Ordinal)
        || sql.Contains("DELETE FROM \"MemoryFile", StringComparison.Ordinal);

    /// <summary>Adds the gate to the context options the registry builds.</summary>
    public void Install(IServiceCollection services) =>
        services.ConfigureDbContext<RegistryDbContext>(options => options.AddInterceptors(this));

    /// <summary>Arms the gate: the next command <paramref name="matches"/> waits for <see cref="Release"/>. The task completes once it is waiting.</summary>
    public Task HoldNext(Func<string, bool> matches)
    {
        var armed = new Armed(matches);
        if (Interlocked.CompareExchange(ref _armed, armed, null) is not null)
            throw new InvalidOperationException("The gate is already armed.");
        return armed.Held.Task;
    }

    /// <summary>Lets the held command go on.</summary>
    public void Release()
    {
        var armed = Volatile.Read(ref _armed) ?? throw new InvalidOperationException("The gate holds nothing.");
        if (!armed.Held.Task.IsCompleted)
            throw new InvalidOperationException("The gate was armed, but no command has reached it.");
        Interlocked.CompareExchange(ref _armed, null, armed);
        armed.Release.TrySetResult();
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        await PassAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        await PassAsync(command);
        return result;
    }

    public override async ValueTask<InterceptionResult<object>> ScalarExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
    {
        await PassAsync(command);
        return result;
    }

    private async Task PassAsync(DbCommand command)
    {
        if (Volatile.Read(ref _armed) is not { } armed || !armed.Matches(command.CommandText) || !armed.Take())
            return;
        armed.Held.TrySetResult();
        await armed.Release.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private sealed class Armed(Func<string, bool> matches)
    {
        private int _taken;

        public Func<string, bool> Matches { get; } = matches;

        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        // Only the first matching command is held.
        public bool Take() => Interlocked.Exchange(ref _taken, 1) == 0;
    }
}
