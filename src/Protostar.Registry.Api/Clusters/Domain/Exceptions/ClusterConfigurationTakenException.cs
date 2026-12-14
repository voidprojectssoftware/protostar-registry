namespace Protostar.Registry.Api.Clusters;

/// <summary>A second configuration was added to a cluster that carries one; the service refuses this before it gets here.</summary>
public sealed class ClusterConfigurationTakenException(Guid clusterId, Guid heldConfigurationId)
    : InvalidOperationException($"The cluster {clusterId} already carries the configuration {heldConfigurationId}.");
