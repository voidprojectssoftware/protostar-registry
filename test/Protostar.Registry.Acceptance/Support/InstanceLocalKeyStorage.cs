using System.Xml.Linq;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>Gives a host its own key storage, in memory, whenever the registry has not configured where Data Protection keeps its keys.</summary>
/// <remarks>
/// <para>
/// Without a configured repository, Data Protection keeps its keys on local disk, under the user's home. Every in-process
/// host of this suite runs as the same user, so they would share that folder, and two hosts would share keys whatever the
/// registry configures. A real instance's disk is its own (on AWS Lambda it is a per-instance <c>/tmp</c>, ADR 0015). Here
/// that disk is a list held by the host, so a registry that kept its keys on local disk would fail
/// <c>SeveralInstances.feature</c>, and the run never writes keys under the user's home.
/// </para>
/// <para>
/// A post-configure runs after the registry's own configuration, so it replaces only the default: the registry's key ring
/// in the database stays as it ships.
/// </para>
/// </remarks>
public sealed class InstanceLocalKeyStorage : IPostConfigureOptions<KeyManagementOptions>, IXmlRepository
{
    private readonly List<XElement> _elements = [];
    private readonly Lock _gate = new();

    /// <summary>Adds the post-configure to a host's services.</summary>
    public static void AddTo(IServiceCollection services) =>
        services.AddSingleton<IPostConfigureOptions<KeyManagementOptions>, InstanceLocalKeyStorage>();

    public void PostConfigure(string? name, KeyManagementOptions options)
    {
        if (options.XmlRepository is null or FileSystemXmlRepository)
            options.XmlRepository = this;
    }

    public IReadOnlyCollection<XElement> GetAllElements()
    {
        lock (_gate)
            return _elements.Select(element => new XElement(element)).ToList();
    }

    public void StoreElement(XElement element, string friendlyName)
    {
        lock (_gate)
            _elements.Add(new XElement(element));
    }
}
