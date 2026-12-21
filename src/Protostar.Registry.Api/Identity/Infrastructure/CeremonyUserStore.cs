using Microsoft.AspNetCore.Identity;

namespace Protostar.Registry.Api.Identity;

/// <summary>The store <see cref="PasskeyHandler{TUser}"/> is given for one ceremony: the one account and the passkeys of it the caller looked up, or none.</summary>
/// <remarks>
/// It answers from memory and never reads or writes the database. The caller looks up what the browser's answer names, before the handler
/// runs, and saves what changed, after. Everything else the interface asks for is something no ceremony here does.
/// </remarks>
internal sealed class CeremonyUserStore(string? handle, User? account, IReadOnlyList<Passkey> passkeys) : IUserPasskeyStore<User>
{
    public Task<User?> FindByIdAsync(string userId, CancellationToken cancellationToken) =>
        Task.FromResult(handle is not null && string.Equals(userId, handle, StringComparison.Ordinal) ? account : null);

    public Task<string> GetUserIdAsync(User user, CancellationToken cancellationToken) =>
        Task.FromResult(ReferenceEquals(user, account) ? handle! : throw new InvalidOperationException("The ceremony is not for this account."));

    public Task<UserPasskeyInfo?> FindPasskeyAsync(User user, byte[] credentialId, CancellationToken cancellationToken) =>
        Task.FromResult(ReferenceEquals(user, account) && Find(credentialId) is { } passkey ? Info(passkey) : null);

    public Task<IList<UserPasskeyInfo>> GetPasskeysAsync(User user, CancellationToken cancellationToken) =>
        Task.FromResult<IList<UserPasskeyInfo>>(ReferenceEquals(user, account) ? [.. passkeys.Select(Info)] : []);

    public Task<User?> FindByPasskeyIdAsync(byte[] credentialId, CancellationToken cancellationToken) =>
        Task.FromResult(Find(credentialId) is not null ? account : null);

    public Task<string?> GetUserNameAsync(User user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.Login);

    public Task<string?> GetNormalizedUserNameAsync(User user, CancellationToken cancellationToken) => Task.FromResult<string?>(user.Login.ToUpperInvariant());

    public Task SetUserNameAsync(User user, string? userName, CancellationToken cancellationToken) => throw Unused();

    public Task SetNormalizedUserNameAsync(User user, string? normalizedName, CancellationToken cancellationToken) => throw Unused();

    public Task<IdentityResult> CreateAsync(User user, CancellationToken cancellationToken) => throw Unused();

    public Task<IdentityResult> UpdateAsync(User user, CancellationToken cancellationToken) => throw Unused();

    public Task<IdentityResult> DeleteAsync(User user, CancellationToken cancellationToken) => throw Unused();

    public Task<User?> FindByNameAsync(string normalizedUserName, CancellationToken cancellationToken) => throw Unused();

    public Task AddOrUpdatePasskeyAsync(User user, UserPasskeyInfo passkey, CancellationToken cancellationToken) => throw Unused();

    public Task RemovePasskeyAsync(User user, byte[] credentialId, CancellationToken cancellationToken) => throw Unused();

    public void Dispose()
    {
    }

    private Passkey? Find(byte[] credentialId) => passkeys.FirstOrDefault(p => credentialId.AsSpan().SequenceEqual(p.CredentialId));

    // The attestation and client data are not kept (Passkey), and nothing the handler checks reads them.
    private static UserPasskeyInfo Info(Passkey passkey) => new(
        passkey.CredentialId, passkey.PublicKey, passkey.CreatedAt, (uint)passkey.SignCount, passkey.Transports, isUserVerified: true,
        passkey.IsBackupEligible, passkey.IsBackedUp, attestationObject: [], clientDataJson: []);

    private static NotSupportedException Unused() => new("A passkey ceremony does not do this.");
}
