using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption;
using Microsoft.AspNetCore.DataProtection.AuthenticatedEncryption.ConfigurationModel;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Api.Infrastructure;

/// <summary>A Data Protection key ring of one key, made from <see cref="SignInKey"/>, that reads and writes nothing.</summary>
/// <remarks>
/// Data Protection asks for all keys again whenever it is given a value sealed with a key it does not know, which anyone can
/// make. Here the answer is always the same key from memory. That key never expires and no other is ever made: it is replaced by changing
/// the setting. What was sealed with a key in the database, before the setting, does not open.
/// </remarks>
public sealed class SignInKeyRing : IKeyManager
{
    private readonly IReadOnlyCollection<IKey> _keys;

    public SignInKeyRing(SignInKey key, ILoggerFactory loggers) => _keys = [new Key(key, loggers)];

    /// <inheritdoc />
    public IReadOnlyCollection<IKey> GetAllKeys() => _keys;

    /// <inheritdoc />
    public CancellationToken GetCacheExpirationToken() => CancellationToken.None;

    /// <inheritdoc />
    public IKey CreateNewKey(DateTimeOffset activationDate, DateTimeOffset expirationDate) => throw Fixed();

    /// <inheritdoc />
    public void RevokeKey(Guid keyId, string? reason = null) => throw Fixed();

    /// <inheritdoc />
    public void RevokeAllKeys(DateTimeOffset revocationDate, string? reason = null) => throw Fixed();

    private static InvalidOperationException Fixed() => new($"The Data Protection key comes from {SignInKey.Setting}. Change the setting instead.");

    private sealed class Key : IKey
    {
        private readonly AuthenticatedEncryptorFactory _encryptors;

        public Key(SignInKey key, ILoggerFactory loggers)
        {
            _encryptors = new AuthenticatedEncryptorFactory(loggers);
            KeyId = key.SealingKeyId;
            // The algorithms ASP.NET Core uses by default, named so that an upgrade cannot change them and sign everybody out.
            Descriptor = new AuthenticatedEncryptorDescriptor(
                new AuthenticatedEncryptorConfiguration
                {
                    EncryptionAlgorithm = EncryptionAlgorithm.AES_256_CBC,
                    ValidationAlgorithm = ValidationAlgorithm.HMACSHA256,
                },
                new Secret(key.SealingKey));
        }

        public Guid KeyId { get; }

        public DateTimeOffset CreationDate => DateTimeOffset.UnixEpoch;

        public DateTimeOffset ActivationDate => DateTimeOffset.UnixEpoch;

        // Not MaxValue, so that Data Protection can add a clock skew to it.
        public DateTimeOffset ExpirationDate { get; } = new(9000, 1, 1, 0, 0, 0, TimeSpan.Zero);

        public bool IsRevoked => false;

        public IAuthenticatedEncryptorDescriptor Descriptor { get; }

        public IAuthenticatedEncryptor? CreateEncryptor() => _encryptors.CreateEncryptorInstance(this);
    }
}
