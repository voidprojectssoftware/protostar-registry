using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Identity;

/// <summary>A named credential a user made for a machine without a browser, such as a container (ADR 0006).</summary>
/// <remarks>
/// Acts as its owner until it expires or is revoked; a read-only one only on endpoints that opt in. Holds the hash of its
/// <see cref="AccessTokenSecret"/>, never the value. A revoked token is kept, so that a later one of the same name
/// can take over its <see cref="MachineId"/>.
/// </remarks>
public sealed class AccessToken
{
    /// <summary>How long a token lives when its creator does not say.</summary>
    public static readonly TimeSpan DefaultLifetime = TimeSpan.FromDays(90);

    /// <summary>The shortest lifetime a token may be given.</summary>
    public static readonly TimeSpan MinLifetime = TimeSpan.FromMinutes(1);

    /// <summary>The longest lifetime a token may be given. There is no token without an end.</summary>
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromDays(365);

    /// <summary>The longest name.</summary>
    public const int MaxNameLength = 64;

    private AccessToken()
    {
    }

    public Guid Id { get; private set; }

    public Guid OwnerId { get; private set; }

    /// <summary>The name its owner gave it, which is also its machine's name.</summary>
    public string Name { get; private set; } = default!;

    /// <summary>The hash of the value.</summary>
    public Sha256Hash Hash { get; private set; } = default!;

    /// <summary>Whether it is refused wherever an endpoint has not opted in to read-only tokens.</summary>
    public bool ReadOnly { get; private set; }

    /// <summary>The machine every client using this token reports as.</summary>
    public Guid MachineId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset ExpiresAt { get; private set; }

    /// <summary>When it was revoked; <c>null</c> while it has not been.</summary>
    public DateTimeOffset? RevokedAt { get; private set; }

    /// <summary>Creates a token and the value to show its owner once.</summary>
    /// <param name="ownerId">The user it acts as.</param>
    /// <param name="name">Its name; see <see cref="NameProblem"/>.</param>
    /// <param name="readOnly">Whether it may only read.</param>
    /// <param name="lifetime">How long it lives, from <see cref="MinLifetime"/> to <see cref="MaxLifetime"/>.</param>
    /// <param name="machineId">The machine id of an earlier token of this name, to take over; <c>null</c> for a new machine.</param>
    /// <param name="now">The time of creation.</param>
    /// <exception cref="ArgumentException">The name or the lifetime is not allowed.</exception>
    public static (AccessToken Token, AccessTokenSecret Secret) Create(
        Guid ownerId, string name, bool readOnly, TimeSpan lifetime, Guid? machineId, DateTimeOffset now)
    {
        if (NameProblem(name) is { } nameProblem)
            throw new ArgumentException(nameProblem, nameof(name));
        if (LifetimeProblem(lifetime) is { } lifetimeProblem)
            throw new ArgumentException(lifetimeProblem, nameof(lifetime));

        var secret = AccessTokenSecret.Generate();
        var token = new AccessToken
        {
            Id = Guid.NewGuid(),
            OwnerId = ownerId,
            Name = name,
            Hash = secret.Hash,
            ReadOnly = readOnly,
            MachineId = machineId ?? Guid.NewGuid(),
            CreatedAt = now,
            ExpiresAt = now + lifetime,
        };
        return (token, secret);
    }

    /// <summary>Why <paramref name="name"/> cannot name a token, or <c>null</c> when it can.</summary>
    /// <remarks>Plain characters only: the name becomes a machine name, which ends up in conflict copies' file names.</remarks>
    public static string? NameProblem(string? name) =>
        name is { Length: > 0 and <= MaxNameLength } && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-')
            ? null
            : $"A token's name is 1 to {MaxNameLength} letters, digits, '.', '_' or '-', starting with a letter or digit.";

    /// <summary>Why a token cannot live for <paramref name="lifetime"/>, or <c>null</c> when it can.</summary>
    public static string? LifetimeProblem(TimeSpan lifetime) =>
        lifetime >= MinLifetime && lifetime <= MaxLifetime
            ? null
            : $"A token lives between {MinLifetime.TotalMinutes:0} minute and {MaxLifetime.TotalDays:0} days.";

    /// <summary>Whether the token is accepted at <paramref name="now"/>: neither revoked nor expired.</summary>
    public bool IsUsable(DateTimeOffset now) => RevokedAt is null && now < ExpiresAt;

    /// <summary>Stops the token from being accepted. Revoking it again changes nothing.</summary>
    public void Revoke(DateTimeOffset now) => RevokedAt ??= now;
}
