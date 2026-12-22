namespace Protostar.Registry.Api.Identity;

/// <summary>A registry account. Everything a person keeps in the registry belongs to its <see cref="Id"/>, which never changes.</summary>
/// <remarks>
/// GitHub is one way into an account, not what it is (ADR 0017 section 5): an account may have no GitHub id at all. An account is made
/// by its first GitHub sign-in (or the Development one, which stands in for it), or by joining with a passkey, which gives it a name its owner
/// chose (<see cref="ChosenName"/>) and no GitHub id.
/// </remarks>
public sealed class User
{
    private User()
    {
    }

    /// <summary>The registry's own id for the account.</summary>
    public Guid Id { get; private set; }

    /// <summary>The numeric id of the GitHub account that signs in to this one (stable across login renames), or <c>null</c> when none does.</summary>
    public string? GitHubId { get; private set; }

    /// <summary>The GitHub login as the last GitHub sign-in gave it, or <c>null</c>.</summary>
    /// <remarks>
    /// Also <c>null</c> on an account that has a <see cref="GitHubId"/>, when an instance of the release before this column made it
    /// during a deploy. Read <see cref="GitHubName"/> instead, which covers that.
    /// </remarks>
    public string? GitHubLogin { get; private set; }

    /// <summary>The name the account is known by. For an account GitHub made, its GitHub login, refreshed on each sign-in.</summary>
    public string Login { get; private set; } = default!;

    /// <summary>The name its owner chose, in small letters (<see cref="AccountName.Key"/>), or <c>null</c> for an account GitHub named.</summary>
    /// <remarks>No two accounts have the same one. A GitHub login is not checked against it: GitHub decides those, and they change.</remarks>
    public string? ChosenName { get; private set; }

    /// <summary>The user's display name, if any.</summary>
    public string? Name { get; private set; }

    public string? AvatarUrl { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>Whether the person administers the registry: invites others, makes and removes administrators, and makes recovery links for accounts.</summary>
    /// <remarks>
    /// False for every account from before invites, until the operator's <c>make-admin</c> changes it (ADR 0017 section 3). It gives no access
    /// to anyone's data, but a recovery link gets into any account, so an administrator is trusted as the operator is (ADR 0021).
    /// </remarks>
    public bool IsAdministrator { get; private set; }

    /// <summary>The time before which the account's browser sign-ins no longer count, or <c>null</c> while every one does (ADR 0017 section 4).</summary>
    /// <remarks>
    /// Set by the operator's <c>create-recovery-link --sign-out-everywhere</c>. A cookie names when its sign-in happened, and one from that time
    /// or before is refused wherever the registry turns a cookie into an account (<see cref="CountsSignInAt"/>). Whole milliseconds, as a cookie
    /// keeps the time. <c>null</c> on every account an instance of the release before this column makes.
    /// </remarks>
    public DateTimeOffset? SessionsEndedAt { get; private set; }

    /// <summary>Changes whenever the account's ways in change: a passkey added or removed, a new set of recovery codes. A concurrency token.</summary>
    /// <remarks>
    /// So that two changes made at the same moment from two tabs, each fine on its own, cannot together leave the account without a way in or
    /// with more passkeys than it may have: the second save finds it changed, and is refused. <c>null</c> until the first change.
    /// </remarks>
    public Guid? WaysInVersion { get; private set; }

    /// <summary>The GitHub login to tell a client about, or <c>null</c> for an account without GitHub.</summary>
    public string? GitHubName => GitHubId is null ? null : GitHubLogin ?? Login;

    /// <summary>A new account for a GitHub account that has none.</summary>
    public static User FromGitHub(GitHubProfile profile, DateTimeOffset now)
    {
        var user = new User { Id = Guid.NewGuid(), GitHubId = profile.Id, CreatedAt = now };
        user.RefreshFromGitHub(profile);
        return user;
    }

    /// <summary>A new account without GitHub, named <paramref name="name"/> by its owner.</summary>
    /// <param name="id">Its id, chosen as its first passkey's ceremony began, because the passkey holds it (<see cref="PasskeyHandle"/>).</param>
    /// <param name="name">The name its owner chose.</param>
    /// <param name="now">When it was made.</param>
    public static User Named(Guid id, AccountName name, DateTimeOffset now) => new() { Id = id, Login = name.Value, ChosenName = name.Key, CreatedAt = now };

    /// <summary>Whether a browser that signed in at <paramref name="signedInAt"/> is still signed in to this account.</summary>
    /// <param name="signedInAt">When its sign-in happened, as its cookie says; <c>null</c> for a cookie from before cookies said so.</param>
    public bool CountsSignInAt(DateTimeOffset? signedInAt) => SessionsEndedAt is not { } ended || signedInAt is { } at && at > ended;

    /// <summary>Ends every browser sign-in to the account made until now. The operator's command ends its other sign-ins and tokens beside it.</summary>
    public void EndSessions(DateTimeOffset now) => SessionsEndedAt = DateTimeOffset.FromUnixTimeMilliseconds(now.ToUnixTimeMilliseconds());

    /// <summary>Marks a change to the account's ways in, which is saved only if nobody else changed them since it was read (<see cref="WaysInVersion"/>).</summary>
    internal void ChangeWaysIn() => WaysInVersion = Guid.NewGuid();

    /// <summary>Lets the person administer the registry: invite others, and manage accounts (ADR 0021).</summary>
    public void MakeAdministrator() => IsAdministrator = true;

    /// <summary>Takes administering away from the account, unless it is the last administrator's.</summary>
    /// <param name="administrators">How many accounts are administrators' now, this one included when it is one.</param>
    /// <returns>Whether the account is not an administrator's now; <c>false</c>, and nothing changed, when it was the last one (ADR 0021).</returns>
    /// <remarks>The count has to hold until the change is saved, or two administrators removing each other at once could leave none.</remarks>
    public bool RemoveAdministrator(int administrators)
    {
        if (IsAdministrator && administrators <= 1)
            return false;

        IsAdministrator = false;
        return true;
    }

    /// <summary>Takes the names and avatar GitHub has now, on a sign-in with the account's own GitHub account.</summary>
    /// <exception cref="InvalidOperationException"><paramref name="profile"/> is another GitHub account's.</exception>
    public void RefreshFromGitHub(GitHubProfile profile)
    {
        if (profile.Id != GitHubId)
            throw new InvalidOperationException("The GitHub profile belongs to another GitHub account.");

        GitHubLogin = profile.Login;
        Login = profile.Login;
        Name = profile.Name;
        AvatarUrl = profile.AvatarUrl;
    }
}
