namespace Protostar.Registry.Api.Common;

/// <summary>The rule for a name the user types in a command and the registry puts in a URL: an access token's or a cluster's.</summary>
/// <remarks>Such a name needs no quoting or escaping anywhere, and cannot look like an option.</remarks>
public static class PlainName
{
    /// <summary>The longest name.</summary>
    public const int MaxLength = 64;

    /// <summary>The rule in words, to follow "A token's name is".</summary>
    public const string Rule = "1 to 64 letters, digits, '.', '_' or '-', starting with a letter or digit";

    /// <summary>Whether <paramref name="name"/> follows the rule.</summary>
    public static bool IsValid(string? name) =>
        name is { Length: > 0 and <= MaxLength } && char.IsAsciiLetterOrDigit(name[0]) &&
        name.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-');
}
