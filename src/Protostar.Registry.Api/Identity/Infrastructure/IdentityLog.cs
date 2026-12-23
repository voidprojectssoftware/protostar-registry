namespace Protostar.Registry.Api.Identity;

/// <summary>The Identity feature's log lines, source-generated (ADR 0011).</summary>
/// <remarks>Never a token, code, cookie or secret.</remarks>
internal static partial class IdentityLog
{
    /// <remarks>The client id is the public URL of the client's metadata document, which the client publishes as its name.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "Fetching the client metadata document {ClientId} failed.")]
    public static partial void ClientMetadataDocumentNotFetched(this ILogger logger, Exception exception, Uri clientId);

    /// <remarks>
    /// OpenIddict's own request lines ship at Warning, because they print a request's parameters (#337); this is their refusal, without
    /// them. Not a fault: an expired, redeemed or revoked refresh token is answered <c>invalid_grant</c> here. The client id is public.
    /// </remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "OpenIddict refused a request at {Endpoint} from client {ClientId} (grant type {GrantType}): " +
        "{Error}, {ErrorDescription} {ErrorUri}")]
    public static partial void OpenIddictRefused(this ILogger logger, string endpoint, string? clientId, string? grantType, string error,
        string? errorDescription, string? errorUri);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in offers {Providers}. Registration is open: any account these providers sign in may join.")]
    public static partial void SignInOffered(this ILogger logger, string providers);

    /// <remarks>Said at every start, and not only while there is no account, because looking would open a database connection.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in offers {Providers}. Registration is invite: a new account needs an invite. " +
        "Administrators make them at /invites. The command `{Command} --admin` makes one for the first administrator.")]
    public static partial void SignInOfferedByInvite(this ILogger logger, string providers, string command);

    [LoggerMessage(Level = LogLevel.Information, Message = "Sign-in offers {Providers}. Registration is open to GitHub: any GitHub account may join. " +
        "Joining with a passkey needs an invite, which administrators make at /invites. The command `{Command} --admin` makes one for the first administrator.")]
    public static partial void SignInOfferedOpenToGitHub(this ILogger logger, string providers, string command);

    /// <remarks>Said at every start, whether or not the registry has an account: looking would open a database connection (ADR 0020).</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "While this registry has no account, the first to join needs no invite and becomes its administrator. " +
        "Sign in to it now, with protostar auth login. SignIn__FirstAccountIsAdministrator=false turns this off.")]
    public static partial void FirstAccountIsAdministrator(this ILogger logger);

    /// <remarks>With a sign-in key, a passkey or a password join without an invite would look the registry up for a request that proves nothing.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "While this registry has no account, the first to join becomes its administrator. With SignIn__Key, " +
        "only a GitHub sign-in makes it without an invite; a passkey or a password needs one from `{Command} --admin`. SignIn__FirstAccountIsAdministrator=false turns this off.")]
    public static partial void FirstAccountIsAdministratorWithKey(this ILogger logger, string command);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Nobody can sign in: GitHub is the only sign-in this registry offers, and it needs {Settings}.")]
    public static partial void NobodyCanSignIn(this ILogger logger, string settings);

    /// <remarks>The error is one of GitHub's documented codes, never the callback's own text.</remarks>
    [LoggerMessage(Level = LogLevel.Warning, Message = "GitHub did not finish a sign-in. Its error code: {Error}.")]
    public static partial void GitHubSignInFailed(this ILogger logger, Exception? exception, string error);

    /// <remarks>Not a fault: the person cancelled, or the address was opened without a sign-in it belongs to.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "A browser came back from GitHub without a sign-in to finish: {Reason}.")]
    public static partial void GitHubSignInNotCompleted(this ILogger logger, string reason);

    /// <remarks>Without the GitHub account's name: nothing is stored about someone who was given no account.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "Someone signed in who has no account and was given none: {Refusal}.")]
    public static partial void SignInGivenNoAccount(this ILogger logger, JoinRefusal refusal);

    /// <remarks>
    /// Information, not a warning (registry#335). It is said at every start because which tokens have no tag cannot be told from what the
    /// database holds, and a start may not look anyway (ADR 0017 section 8). So it cannot tell the first start with the key, when it
    /// matters, from every start after, and on Lambda every cold start would repeat a warning that matters once. Whoever presents such
    /// a token is told at once, by the refusal, to make a new one.
    /// </remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "Access tokens made without {Settings} are refused, because a sign-in key is set. " +
        "Whoever has one from before then makes a new one. Browsers signed in before then sign in again.")]
    public static partial void SignInKeySet(this ILogger logger, string settings);

    /// <remarks>Not a fault: an answer from another registry or site, a ceremony that took too long or was used, or a passkey this registry does not know.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "A passkey sign-in signed nobody in: {Refusal}.")]
    public static partial void PasskeySignInRefused(this ILogger logger, PasskeyRefusal refusal);

    /// <remarks>
    /// The answer named a passkey this registry has, for that account, and did not verify: an answer made for another address or ceremony, a
    /// signature that does not match, or a signature counter that did not go up, which can mean the passkey was copied. Ids only.
    /// </remarks>
    [LoggerMessage(Level = LogLevel.Warning, Message = "A sign-in with the passkey {PasskeyId} of the account {AccountId} did not verify, so nobody was signed in.")]
    public static partial void PasskeyAnswerNotVerified(this ILogger logger, Guid accountId, Guid passkeyId);

    /// <remarks>Without the name or the invite: nothing is kept about someone who was given no account.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "Joining with a passkey made no account: {Refusal}.")]
    public static partial void PasskeyJoinRefused(this ILogger logger, string refusal);

    /// <remarks>Not a fault: a code mistyped, made up, used already, replaced, or a link too old. Never the code.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "A recovery code signed nobody in: {Refusal}.")]
    public static partial void RecoverySignInRefused(this ILogger logger, RecoveryRefusal refusal);

    /// <remarks>A warning, because it is how someone who stole a person's codes would get in, and the person may want to know.</remarks>
    [LoggerMessage(Level = LogLevel.Warning, Message = "The account {AccountId} was signed in to with a recovery {Kind}, which is now used up.")]
    public static partial void SignedInWithRecovery(this ILogger logger, Guid accountId, RecoveryKind kind);

    /// <remarks>The id only: never the link, nor the name the operator typed.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "A recovery link was made for the account {AccountId}. Signed out everywhere: {SignedOutEverywhere}.")]
    public static partial void RecoveryLinkMade(this ILogger logger, Guid accountId, bool signedOutEverywhere);

    /// <remarks>Not a fault: a password mistyped, made up, from another registry, or replaced by a newer one. Never the password.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "A password signed nobody in: {Refusal}.")]
    public static partial void PasswordSignInRefused(this ILogger logger, PasswordRefusal refusal);

    [LoggerMessage(Level = LogLevel.Information, Message = "The account {AccountId} was signed in to with its password.")]
    public static partial void SignedInWithPassword(this ILogger logger, Guid accountId);

    /// <remarks>The id only. The password it replaced no longer signs in.</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "The account {AccountId} has a new password; the one it had no longer signs in.")]
    public static partial void PasswordReplaced(this ILogger logger, Guid accountId);

    /// <remarks>Ids only (ADR 0021).</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "The account {AccountId} was made an administrator by the administrator {AdministratorId}.")]
    public static partial void AdministratorMade(this ILogger logger, Guid accountId, Guid administratorId);

    /// <remarks>Ids only (ADR 0021).</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "The account {AccountId} is no longer an administrator, by the administrator {AdministratorId}.")]
    public static partial void AdministratorRemoved(this ILogger logger, Guid accountId, Guid administratorId);

    /// <remarks>A warning, as the link gets into the account. The ids only: never the link (ADR 0021).</remarks>
    [LoggerMessage(Level = LogLevel.Warning, Message = "The administrator {AdministratorId} made a recovery link for the account {AccountId}.")]
    public static partial void RecoveryLinkMadeByAdministrator(this ILogger logger, Guid accountId, Guid administratorId);

    /// <remarks>A warning, as it ends everything the account holds. Ids only (ADR 0022).</remarks>
    [LoggerMessage(Level = LogLevel.Warning, Message = "The account {AccountId} was closed by the administrator {AdministratorId}.")]
    public static partial void AccountClosed(this ILogger logger, Guid accountId, Guid administratorId);

    /// <remarks>Ids only (ADR 0022).</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "The account {AccountId} was opened again by the administrator {AdministratorId}.")]
    public static partial void AccountReopened(this ILogger logger, Guid accountId, Guid administratorId);

    /// <remarks>Ids only (ADR 0022).</remarks>
    [LoggerMessage(Level = LogLevel.Warning, Message = "The account {AccountId} was closed by the operator's command.")]
    public static partial void AccountClosedByOperator(this ILogger logger, Guid accountId);

    /// <remarks>Ids only (ADR 0022).</remarks>
    [LoggerMessage(Level = LogLevel.Information, Message = "The account {AccountId} was opened again by the operator's command.")]
    public static partial void AccountReopenedByOperator(this ILogger logger, Guid accountId);
}
