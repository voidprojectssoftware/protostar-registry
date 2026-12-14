namespace Protostar.Registry.Api.Memory;

/// <summary>Raised when an edit names a memory file whose versions were all erased: there is no version to edit from.</summary>
public sealed class MemoryFileErasedException(string reason) : Exception(reason);
