using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Holds one read of the registry's object store until the scenario lets it go on, so a step can act in between.</summary>
/// <remarks>
/// Installed over the registry's own <see cref="IBlobStore"/>, which it wraps, so every call still reaches the store as it
/// would. Only the first read after <see cref="HoldNextRead"/> waits; every other call passes straight through.
/// </remarks>
public sealed class ReadGate
{
    private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource? _held;

    /// <summary>Replaces the host's <see cref="IBlobStore"/> with one that goes through this gate.</summary>
    public void Install(IServiceCollection services)
    {
        var registered = services.Last(s => s.ServiceType == typeof(IBlobStore));
        var factory = registered.ImplementationFactory
            ?? throw new InvalidOperationException("The registry's IBlobStore is no longer registered through a factory.");
        services.AddSingleton<IBlobStore>(provider => new GatedStore((IBlobStore)factory(provider), this));
    }

    /// <summary>Arms the gate: the next read waits for <see cref="Release"/>. The task completes once that read is waiting.</summary>
    public Task HoldNextRead()
    {
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _held, held);
        return held.Task;
    }

    /// <summary>Lets the held read go on.</summary>
    public void Release() => _release.TrySetResult();

    private async Task PassAsync()
    {
        var held = Interlocked.Exchange(ref _held, null);
        if (held is null)
            return;
        held.TrySetResult();
        await _release.Task.WaitAsync(TimeSpan.FromSeconds(60));
    }

    private sealed class GatedStore(IBlobStore inner, ReadGate gate) : IBlobStore
    {
        public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) =>
            inner.PutAsync(key, content, cancellationToken);

        public async Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken)
        {
            await gate.PassAsync();
            await inner.CopyToAsync(key, destination, cancellationToken);
        }

        public Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken) =>
            inner.ListPageAsync(prefix, continuationToken, cancellationToken);

        public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);

        public Task<string?> ReadMarkerAsync(CancellationToken cancellationToken) => inner.ReadMarkerAsync(cancellationToken);

        public Task WriteMarkerAsync(string content, CancellationToken cancellationToken) => inner.WriteMarkerAsync(content, cancellationToken);
    }
}
