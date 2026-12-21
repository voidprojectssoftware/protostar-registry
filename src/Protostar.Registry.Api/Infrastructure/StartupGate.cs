using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>Holds the database and the object store shut until the startup checks have passed in this instance, for a registry that checks on first use (<c>Startup:Checks=first-use</c>).</summary>
/// <remarks>
/// <para>
/// Normally the checks (<see cref="SchemaMigration.PrepareForStartAsync"/>, <see cref="ObjectStoreOwnership.CheckAsync"/>) run before the
/// registry serves, and a failure exits. On AWS Lambda an instance starts for whatever request comes next, and any connection
/// wakes a paused Aurora for at least five minutes, so there the checks wait for the first use of what they protect (ADR 0017,
/// section 8). They are the same checks, and this class is why deferring them loses no guarantee.
/// </para>
/// <para>
/// <b>It stands where a connection opens, not in front of routes.</b> <see cref="StartupGateInterceptor"/> asks it before every
/// connection of <see cref="RegistryDbContext"/> and <see cref="GatedBlobStore"/> before every call to the store, so an endpoint, a
/// tool, a background worker or a library (OpenIddict, Data Protection) cannot reach either one around it. Only the checks
/// themselves pass while it is shut, and only inside <see cref="AttemptAsync"/>: that is also what keeps them from waiting for
/// themselves.
/// </para>
/// <para>
/// <b>The checks run once.</b> Everyone who comes while they run waits for that one attempt, which no request can cancel. Passed, the
/// gate is open for the life of the process. <i>Refused</i> (a schema this build does not know, another database's bucket), it says so
/// at once to everyone, without a connection, and looks again after <see cref="RefusalStands"/>, so an operator's fix takes hold by
/// itself as it does when a refused registry restarts. <i>Not completed</i> (the database is still waking, the store did not
/// answer), the next request tries again.
/// </para>
/// </remarks>
public sealed class StartupGate(
    IServiceScopeFactory scopes, MigrationMode mode, TimeProvider time, IHttpContextAccessor requests, IHostApplicationLifetime lifetime, ILogger<StartupGate> logger)
{
    /// <summary>The configuration key that says when the checks run: <c>start</c> (or unset) or <c>first-use</c>.</summary>
    public const string Setting = "Startup:Checks";

    /// <summary>How long a refusal is repeated before the checks look again.</summary>
    public static readonly TimeSpan RefusalStands = TimeSpan.FromMinutes(1);

    /// <summary>How long a caller waits for the checks. A paused Aurora takes 15 to 30 seconds to answer, so a longer wait is a failure; the attempt goes on for the next caller.</summary>
    public static readonly TimeSpan LongestWait = TimeSpan.FromMinutes(1);

    // Set only inside AttemptAsync, and so only for what the checks themselves call.
    private readonly AsyncLocal<bool> _checking = new();
    private readonly Lock _lock = new();
    private Task<StartupRefusal?>? _attempt;
    private DateTimeOffset _refusedAt;
    private bool _schemaPassed;
    private volatile bool _open;

    /// <summary>Whether <see cref="Setting"/> asks for the checks on first use.</summary>
    /// <exception cref="InvalidOperationException">The setting has another value than the two it takes.</exception>
    public static bool ChecksOnFirstUse(IConfiguration configuration) => configuration[Setting]?.Trim().ToLowerInvariant() switch
    {
        null or "" or "start" => false,
        "first-use" => true,
        _ => throw new InvalidOperationException($"{Setting} is '{configuration[Setting]}'; it takes start or first-use. Refusing to start."),
    };

    /// <summary>Returns once the checks have passed, running them if nobody has.</summary>
    /// <exception cref="StartupRefusedException">They refused, or could not be completed. Nothing was read or written for the caller.</exception>
    public async Task PassAsync(CancellationToken cancellationToken)
    {
        if (_open || _checking.Value)
            return;

        // One request gets one answer, however many connections it tries: libraries swallow the first refusal and go on.
        var request = requests.HttpContext;
        if (request?.Features.Get<StartupRefusal>() is { } earlier)
            throw new StartupRefusedException(earlier);

        StartupRefusal? refusal;
        try
        {
            refusal = await CurrentAttempt().WaitAsync(LongestWait, time, cancellationToken);
        }
        catch (TimeoutException)
        {
            refusal = StartupRefusal.NotCompleted;
        }

        if (refusal is null)
            return;
        request?.Features.Set(refusal);
        throw new StartupRefusedException(refusal);
    }

    private Task<StartupRefusal?> CurrentAttempt()
    {
        lock (_lock)
        {
            var over = _attempt is { IsCompleted: true } done && done.Result switch
            {
                null => false,
                { Final: true } => time.GetUtcNow() - _refusedAt >= RefusalStands,
                _ => true,
            };
            if (_attempt is null || over)
                _attempt = Task.Run(AttemptAsync);
            return _attempt;
        }
    }

    /// <summary>One run of the checks, then of the client seeding, which needs the same connection. Never throws.</summary>
    private async Task<StartupRefusal?> AttemptAsync()
    {
        _checking.Value = true;
        using var activity = ProtostarTelemetry.StartPass<StartupGate>();
        var stopping = lifetime.ApplicationStopping;
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var services = scope.ServiceProvider;
            if (!_schemaPassed)
            {
                // Held open for the whole attempt, so that all of it costs one connection. Not when it may migrate, which can create the database.
                if (mode == MigrationMode.Validate)
                {
                    // Through the retry strategy, as every query goes, so a database that turns the first connections away is asked again.
                    var database = services.GetRequiredService<RegistryDbContext>().Database;
                    await database.CreateExecutionStrategy().ExecuteAsync(database.OpenConnectionAsync, stopping);
                }

                if (!await SchemaMigration.PrepareScopeAsync(services, mode, stopping))
                    return Refused(activity);
                // A store that does not answer is asked again without another connection to the database.
                _schemaPassed = true;
            }

            switch (await ObjectStoreOwnership.CheckScopeAsync(services, mayTake: true, storeWait: TimeSpan.Zero, stopping))
            {
                case ObjectStoreCheck.Refused:
                    return Refused(activity);
                case ObjectStoreCheck.Unreadable:
                    return NotCompleted(activity, null);
            }

            await OpenIddictClientSeeder.SeedAsync(services.GetRequiredService<IOpenIddictApplicationManager>(), stopping);
            _open = true;
            activity.Outcome(ProtostarOutcome.Ok);
            return null;
        }
        catch (Exception exception)
        {
            return NotCompleted(activity, exception);
        }
    }

    private StartupRefusal Refused(System.Diagnostics.Activity? activity)
    {
        _schemaPassed = false;
        _refusedAt = time.GetUtcNow();
        activity.Refused(StartupRefusal.Slug);
        logger.StartupChecksRefused((int)RefusalStands.TotalSeconds);
        return StartupRefusal.Refused;
    }

    private StartupRefusal NotCompleted(System.Diagnostics.Activity? activity, Exception? exception)
    {
        if (exception is null)
            activity.Outcome(ProtostarOutcome.Failed);
        else
            ProtostarTelemetry.RecordFailure(activity, exception);
        logger.StartupChecksNotCompleted(exception);
        return StartupRefusal.NotCompleted;
    }
}

/// <summary>Why <see cref="StartupGate"/> let nothing through, as clients are told it. What was wrong is only in the log.</summary>
/// <param name="Final">Whether the checks refused; otherwise they could not be completed and the next request tries again.</param>
/// <param name="Type">The problem <c>type</c>.</param>
/// <param name="Title">The problem's title.</param>
public sealed record StartupRefusal(bool Final, string Type, string Title)
{
    /// <summary>The refusal's name on spans.</summary>
    public const string Slug = "startup-checks";

    /// <summary>The database or the object store is not one this build may use.</summary>
    public static readonly StartupRefusal Refused = new(true, "https://protostar.dev/problems/startup-refused",
        "The registry refuses to use its database or object store, and changed nothing. Its operator finds the reason in its log.");

    /// <summary>The database or the object store did not answer in time.</summary>
    public static readonly StartupRefusal NotCompleted = new(false, "https://protostar.dev/problems/registry-starting",
        "The registry is still starting: its database or object store has not answered yet. Try again.");
}

/// <summary>Thrown instead of opening a connection or calling the object store before the startup checks have passed.</summary>
/// <remarks>Not a transient failure to EF Core, so its retry strategy does not ask again.</remarks>
public sealed class StartupRefusedException(StartupRefusal refusal) : Exception(refusal.Title)
{
    /// <summary>What to tell the client.</summary>
    public StartupRefusal Refusal { get; } = refusal;
}

/// <summary>Asks <see cref="StartupGate"/> before EF Core opens a connection, sync or async.</summary>
public sealed class StartupGateInterceptor(StartupGate gate) : DbConnectionInterceptor
{
    /// <remarks>Data Protection reads its keys synchronously. The checks run on a thread of their own, so waiting here cannot stop them.</remarks>
    public override InterceptionResult ConnectionOpening(DbConnection connection, ConnectionEventData eventData, InterceptionResult result)
    {
        gate.PassAsync(CancellationToken.None).GetAwaiter().GetResult();
        return result;
    }

    public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection, ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default)
    {
        await gate.PassAsync(cancellationToken);
        return result;
    }
}

/// <summary>The object store behind <see cref="StartupGate"/>: every call waits for the checks, or is refused.</summary>
public sealed class GatedBlobStore(IBlobStore inner, StartupGate gate) : IBlobStore
{
    /// <inheritdoc />
    public async Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken)
    {
        await gate.PassAsync(cancellationToken);
        await inner.PutAsync(key, content, cancellationToken);
    }

    /// <inheritdoc />
    public async Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken)
    {
        await gate.PassAsync(cancellationToken);
        await inner.CopyToAsync(key, destination, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken)
    {
        await gate.PassAsync(cancellationToken);
        return await inner.ListPageAsync(prefix, continuationToken, cancellationToken);
    }

    /// <inheritdoc />
    public async Task DeleteAsync(string key, CancellationToken cancellationToken)
    {
        await gate.PassAsync(cancellationToken);
        await inner.DeleteAsync(key, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<string?> ReadMarkerAsync(CancellationToken cancellationToken)
    {
        await gate.PassAsync(cancellationToken);
        return await inner.ReadMarkerAsync(cancellationToken);
    }

    /// <inheritdoc />
    public async Task WriteMarkerAsync(string content, CancellationToken cancellationToken)
    {
        await gate.PassAsync(cancellationToken);
        await inner.WriteMarkerAsync(content, cancellationToken);
    }
}

/// <summary>Puts <see cref="StartupGate"/> in a host and turns its refusals into answers.</summary>
public static class StartupGateRegistration
{
    // Internal to ASP.NET Core. It reads the key ring as the host starts, only to have it ready.
    private const string KeyRingWarmUp = "Microsoft.AspNetCore.DataProtection.Internal.DataProtectionHostedService";

    /// <summary>Shuts the database and the object store until the checks have passed, and stops the host reading Data Protection's keys as it starts.</summary>
    /// <remarks>Call it after both, and Data Protection, are registered. Without the warm-up, the keys are read by the first request that brings or is given a protected cookie.</remarks>
    public static IServiceCollection AddStartupGate(this IServiceCollection services, MigrationMode mode)
    {
        services.AddHttpContextAccessor();
        services.AddSingleton(provider => ActivatorUtilities.CreateInstance<StartupGate>(provider, mode, provider.GetService<TimeProvider>() ?? TimeProvider.System));
        services.ConfigureDbContext<RegistryDbContext>((provider, options) =>
            options.AddInterceptors(new StartupGateInterceptor(provider.GetRequiredService<StartupGate>())));

        var store = services.Single(service => service.ServiceType == typeof(IBlobStore));
        services.Remove(store);
        services.AddSingleton<IBlobStore>(provider =>
            new GatedBlobStore((IBlobStore)store.ImplementationFactory!(provider), provider.GetRequiredService<StartupGate>()));

        services.Remove(services.Single(service => service.ImplementationType?.FullName == KeyRingWarmUp));
        return services;
    }

    /// <summary>Answers <c>503</c> to a request that <see cref="StartupGate"/> refused, whatever became of the refusal on the way; does nothing without a gate.</summary>
    /// <remarks>Goes around everything that may need the database.</remarks>
    public static IApplicationBuilder UseStartupGate(this WebApplication app) =>
        app.Services.GetService<StartupGate>() is null ? app : app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (Exception) when (context.Features.Get<StartupRefusal>() is not null && !context.Response.HasStarted)
            {
            }

            if (context.Features.Get<StartupRefusal>() is { } refusal && !context.Response.HasStarted)
                await AnswerAsync(context, refusal);
        });

    /// <summary>Stops a request that was refused while it was being authenticated; does nothing without a gate.</summary>
    /// <remarks>
    /// Goes right after authentication. The cookie handler takes any failure to read its keys for a cookie that is not valid, so
    /// the request would go on as if its user were signed out.
    /// </remarks>
    public static IApplicationBuilder UseStartupGateAfterAuthentication(this WebApplication app) =>
        app.Services.GetService<StartupGate>() is null ? app : app.Use((context, next) =>
            context.Features.Get<StartupRefusal>() is { } refusal ? AnswerAsync(context, refusal) : next(context));

    private static Task AnswerAsync(HttpContext context, StartupRefusal refusal)
    {
        context.Response.Clear();
        if (!refusal.Final)
            context.Response.Headers.RetryAfter = "5";
        System.Diagnostics.Activity.Current?.Refused(StartupRefusal.Slug);
        return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, type: refusal.Type, title: refusal.Title).ExecuteAsync(context);
    }
}
