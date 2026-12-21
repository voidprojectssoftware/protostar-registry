namespace Protostar.Registry.Api.Identity;

/// <summary>What a person calls one of their passkeys, so they can tell which device or password manager it is in.</summary>
/// <remarks>
/// Only its owner sees it, on the account page, so any letters will do: 1 to <see cref="MaxLength"/> characters with no control characters,
/// without the spaces around it.
/// </remarks>
public sealed class PasskeyName
{
    /// <summary>The longest name.</summary>
    public const int MaxLength = 60;

    /// <summary>The rule, for a person who broke it.</summary>
    public const string Rule = "A passkey's name is 1 to 60 characters.";

    private PasskeyName(string value) => Value = value;

    /// <summary>The name.</summary>
    public string Value { get; }

    /// <summary>The name in what a person typed, or <c>null</c> when it breaks the rule.</summary>
    public static PasskeyName? Read(string? typed)
    {
        var name = typed?.Trim();
        return name is { Length: > 0 and <= MaxLength } && !name.Any(char.IsControl) ? new PasskeyName(name) : null;
    }

    /// <inheritdoc />
    public override string ToString() => Value;
}
