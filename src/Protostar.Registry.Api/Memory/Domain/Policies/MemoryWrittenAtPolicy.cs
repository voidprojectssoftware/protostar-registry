namespace Protostar.Registry.Api.Memory;

/// <summary>Which written time a pushed memory file version keeps (registry#227).</summary>
/// <remarks>
/// <para>
/// A client may say when a file's content was last written on its machine (the file's modification time), so a note
/// written months ago and backed up today is dated when it was written, not when the registry received it. That time
/// comes from the machine's clock, so it is checked against the registry's: a time later than now by more than
/// <see cref="AllowedSkew"/>, or before the Unix epoch, says something about the clock, not the note, and is dropped.
/// A dropped or absent time reads as the version's <see cref="MemoryFileVersion.CreatedAt"/>.
/// </para>
/// <para>
/// A time later than now by no more than <see cref="AllowedSkew"/> is the two clocks disagreeing a little; it is kept as
/// now, so no version is ever dated after the registry stored it.
/// </para>
/// </remarks>
public static class MemoryWrittenAtPolicy
{
    /// <summary>How far ahead of the registry's clock a machine's clock may be and still be believed.</summary>
    public static readonly TimeSpan AllowedSkew = TimeSpan.FromMinutes(5);

    /// <summary>The written time to keep for a version stored at <paramref name="now"/>, from the one a client sent.</summary>
    /// <param name="sent">When the client says the content was written; <c>null</c> when it did not say.</param>
    /// <param name="now">When the registry stores the version.</param>
    /// <returns>The time to keep, in UTC; <c>null</c> when none was sent or it was not believable.</returns>
    public static DateTimeOffset? Accept(DateTimeOffset? sent, DateTimeOffset now)
    {
        if (sent is not { } written)
            return null;
        if (written < DateTimeOffset.UnixEpoch || written > now + AllowedSkew)
            return null;
        return (written > now ? now : written).ToUniversalTime();
    }
}
