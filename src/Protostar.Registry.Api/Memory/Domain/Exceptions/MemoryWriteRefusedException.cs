namespace Protostar.Registry.Api.Memory;

/// <summary>Raised when a write names a base that is not the file's current version, or creates a path already in use.</summary>
/// <param name="currentVersion">The file's current version, which the writer should pull before trying again.</param>
/// <param name="exists">Whether the write was a create of a path in use, rather than an edit of an older version.</param>
/// <param name="reason">What to tell the writer.</param>
public sealed class MemoryWriteRefusedException(int currentVersion, bool exists, string reason) : Exception(reason)
{
    public int CurrentVersion { get; } = currentVersion;

    public bool Exists { get; } = exists;
}
