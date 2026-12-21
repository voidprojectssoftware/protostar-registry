using System.Text.RegularExpressions;

namespace Protostar.Registry.Api.Identity;

/// <summary>The name a person chooses for their account when they join without GitHub (ADR 0017 section 5).</summary>
/// <remarks>
/// <para>
/// The rules are a GitHub login's: 1 to 39 of the letters A to Z, the digits and <c>-</c>, <c>.</c> or <c>_</c> between them. So a name
/// has one spelling everywhere it is shown or typed (the CLI, <c>make-admin</c>, an administrator's page of invites), and two that look
/// alike are almost always the same name: no letters from other scripts that look like Latin ones, no spaces, nothing invisible. What
/// is left is the look-alikes of ASCII itself (<c>l</c> and <c>1</c>, <c>O</c> and <c>0</c>), which is why <c>make-admin</c> prints the id
/// of the account it changed.
/// </para>
/// <para>
/// Case is kept as typed and ignored when names are compared: <see cref="Key"/> is what no two chosen names share. A name that reads as
/// an account id is refused, because <c>make-admin</c> takes an id or a name.
/// </para>
/// </remarks>
public sealed partial class AccountName
{
    /// <summary>The longest name.</summary>
    public const int MaxLength = 39;

    /// <summary>The rules, for a person who broke one.</summary>
    public const string Rules =
        "Use 1 to 39 letters A to Z and digits. A dash, dot or underscore may go between them.";

    private AccountName(string value) => Value = value;

    /// <summary>The name as the person typed it.</summary>
    public string Value { get; }

    /// <summary>What no two chosen names share: the name in small letters.</summary>
    public string Key => Value.ToLowerInvariant();

    /// <summary>The name in what a person typed, without the spaces around it; <c>null</c> when it breaks a rule.</summary>
    public static AccountName? Read(string? typed)
    {
        var name = typed?.Trim();
        return name is { Length: > 0 and <= MaxLength } && Shape().IsMatch(name) && !Guid.TryParse(name, out _) ? new AccountName(name) : null;
    }

    /// <summary>A name from the database, which was read when it was chosen.</summary>
    public static AccountName FromTrusted(string value) => new(value);

    /// <inheritdoc />
    public override string ToString() => Value;

    [GeneratedRegex("^[A-Za-z0-9]+(?:[-._][A-Za-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex Shape();
}
