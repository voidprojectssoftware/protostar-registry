namespace Protostar.Registry.Api.Identity;

/// <summary>Whether a browser signed in recently enough to change the account's ways in (ADR 0017 section 5).</summary>
/// <remarks>
/// <para>
/// A sign-in cookie lasts days, and anyone who sits at an unlocked browser has it. Adding or removing a passkey, or making recovery codes,
/// asks for a sign-in less than <see cref="Window"/> old, so that person has to sign in again first: with a passkey, GitHub or a recovery code.
/// </para>
/// <para>
/// The time is when the sign-in happened, which the cookie carries in a claim of its own (<see cref="BrowserSession"/>). Not the cookie's
/// issued time: a sliding cookie is issued again as it is used, so that time says only when the browser was last seen. A cookie from before
/// the claim existed is never recent.
/// </para>
/// </remarks>
public static class RecentSignIn
{
    /// <summary>How old a sign-in may be.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(10);

    /// <summary>Whether a sign-in at <paramref name="signedInAt"/> is recent at <paramref name="now"/>.</summary>
    /// <remarks>A time a little ahead of <paramref name="now"/>, from another instance's clock, counts as recent.</remarks>
    public static bool IsRecent(DateTimeOffset? signedInAt, DateTimeOffset now) => signedInAt is { } at && now - at < Window;
}
