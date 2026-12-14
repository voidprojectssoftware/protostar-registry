namespace Protostar.Registry.Api.Configurations;

/// <summary>The domain rule that a configuration document's files stay under <see cref="MaxFileBytes"/> each and the whole under <see cref="MaxDocumentBytes"/>.</summary>
/// <remarks>
/// A harness setup is settings and small text files (ADR 0004). A setup larger than this is almost certainly carrying
/// something that should not be there, such as a cache or a log a hook command happens to name.
/// </remarks>
public static class ConfigurationSizePolicy
{
    /// <summary>Maximum size of one file entry's bytes.</summary>
    public const long MaxFileBytes = 1024 * 1024;

    /// <summary>Maximum size of a document: its canonical JSON plus every file's bytes.</summary>
    public const long MaxDocumentBytes = 10 * 1024 * 1024;

    /// <summary><c>null</c> when the file <paramref name="key"/> of <paramref name="size"/> bytes is within the limit, otherwise the reason it is not.</summary>
    public static string? FileExceeded(string key, long size) =>
        size > MaxFileBytes ? $"The file '{key}' is {size} bytes, over the {MaxFileBytes}-byte limit for one file." : null;

    /// <summary><c>null</c> when a document of <paramref name="size"/> bytes is within the limit, otherwise the reason it is not.</summary>
    public static string? DocumentExceeded(long size) =>
        size > MaxDocumentBytes ? $"The document is {size} bytes with its files, over the {MaxDocumentBytes}-byte limit." : null;
}
