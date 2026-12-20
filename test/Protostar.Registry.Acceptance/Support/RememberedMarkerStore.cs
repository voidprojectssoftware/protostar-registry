using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>The registry's own object store, except that its marker is already known, for a store that goes away after the registry started on it.</summary>
/// <remarks>The registry does not start without reading the marker (ADR 0016); with this, every other call still reaches the store and fails as it would.</remarks>
public sealed class RememberedMarkerStore(IBlobStore inner, string marker) : IBlobStore
{
    /// <summary>Puts it around the host's store.</summary>
    public static void AddTo(IServiceCollection services, string marker)
    {
        var registered = services.Last(s => s.ServiceType == typeof(IBlobStore));
        services.Remove(registered);
        services.AddSingleton<IBlobStore>(provider => new RememberedMarkerStore((IBlobStore)registered.ImplementationFactory!(provider), marker));
    }

    public Task PutAsync(string key, ReadOnlyMemory<byte> content, CancellationToken cancellationToken) => inner.PutAsync(key, content, cancellationToken);

    public Task CopyToAsync(string key, Stream destination, CancellationToken cancellationToken) => inner.CopyToAsync(key, destination, cancellationToken);

    public Task<BlobPage> ListPageAsync(string prefix, string? continuationToken, CancellationToken cancellationToken) =>
        inner.ListPageAsync(prefix, continuationToken, cancellationToken);

    public Task DeleteAsync(string key, CancellationToken cancellationToken) => inner.DeleteAsync(key, cancellationToken);

    public Task<string?> ReadMarkerAsync(CancellationToken cancellationToken) => Task.FromResult<string?>(marker);

    public Task WriteMarkerAsync(string content, CancellationToken cancellationToken) => inner.WriteMarkerAsync(content, cancellationToken);
}
