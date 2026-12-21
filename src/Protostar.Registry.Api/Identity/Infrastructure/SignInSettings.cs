namespace Protostar.Registry.Api.Identity;

/// <summary>Which ways in the registry offers and who may join, as <c>SignIn__Providers</c> and <c>GitHub__*</c> say (ADR 0017 section 1).</summary>
/// <remarks>
/// <para>
/// With <c>SignIn__Providers</c> unset the registry offers GitHub and any GitHub account may join, as every release before it did.
/// That holds without a GitHub app too, until there is a built-in sign-in to offer instead: the registry starts, says in its log
/// that nobody can sign in, and works once the app is set.
/// </para>
/// <para>
/// Once <c>SignIn__Providers</c> is set, joining with GitHub needs an invite unless <c>GitHub__Registration</c> says <c>open</c>. Joining with a
/// passkey always does. A value this release cannot honor, such as <c>password</c>, stops startup rather than being ignored, and so does
/// <c>passkey</c> without an address a passkey can belong to (<see cref="PasskeySite"/>).
/// </para>
/// </remarks>
/// <param name="Providers">The hints of the providers to offer (<see cref="AuthProvider.Hint"/>), in the order the sign-in page shows them.</param>
/// <param name="MissingGitHubSettings">The GitHub settings that are not set, without which a GitHub sign-in cannot succeed; empty when none is, or GitHub is not offered.</param>
/// <param name="InviteOnly">Whether every new account needs an <see cref="Invite"/>: a GitHub account that has no account here, when GitHub is offered. An account that exists never does.</param>
/// <param name="Passkeys">Where passkeys belong, when <c>passkey</c> is offered; <c>null</c> when it is not.</param>
public sealed record SignInSettings(IReadOnlyList<string> Providers, IReadOnlyList<string> MissingGitHubSettings, bool InviteOnly, PasskeySite? Passkeys = null)
{
    /// <summary>The hint of the GitHub provider.</summary>
    public const string GitHub = "github";

    /// <summary>The hint of the passkey provider.</summary>
    public const string Passkey = "passkey";

    // The values of GitHub__Registration: any GitHub account may join, or only one with an invite.
    private const string OpenRegistration = "open";
    private const string InviteRegistration = "invite";

    // Named by ADR 0017 and built by a story after this one.
    private static readonly string[] NotYetAvailable = ["password"];

    private static readonly string[] Available = [Passkey, GitHub];

    /// <summary>Reads the settings.</summary>
    /// <exception cref="InvalidOperationException">A value is unknown, contradicts another, or asks for what this release does not have. The message names the setting.</exception>
    public static SignInSettings From(IConfiguration configuration)
    {
        string[] missing =
        [
            .. string.IsNullOrWhiteSpace(configuration["GitHub:ClientId"]) ? ["GitHub__ClientId"] : Array.Empty<string>(),
            .. string.IsNullOrWhiteSpace(configuration["GitHub:ClientSecret"]) ? ["GitHub__ClientSecret"] : Array.Empty<string>(),
        ];

        var section = configuration.GetSection("SignIn:Providers");
        if (section.GetChildren().Any())
            throw new InvalidOperationException("SignIn__Providers is one comma-separated value, such as passkey,github, not a list of settings.");

        var registration = configuration["GitHub:Registration"]?.Trim().ToLowerInvariant();
        if (registration is not (null or "" or OpenRegistration or InviteRegistration))
            throw new InvalidOperationException($"GitHub__Registration has '{registration}'. It takes open or invite.");

        if (string.IsNullOrWhiteSpace(section.Value))
            return new SignInSettings([GitHub], missing, InviteOnly: registration == InviteRegistration);

        var listed = section.Value.Split(',', StringSplitOptions.TrimEntries).Select(name => name.ToLowerInvariant()).ToList();
        foreach (var name in listed)
        {
            if (NotYetAvailable.Contains(name))
                throw new InvalidOperationException(
                    $"SignIn__Providers lists {name}, which is not available in this release. The providers it has are {string.Join(" and ", Available)}.");
            if (!Available.Contains(name))
                throw new InvalidOperationException(
                    $"SignIn__Providers has '{section.Value}'. It takes a comma-separated list of providers; this release has {string.Join(" and ", Available)}.");
        }

        if (listed.Distinct().Count() < listed.Count)
            throw new InvalidOperationException($"SignIn__Providers lists {listed.GroupBy(name => name).First(group => group.Count() > 1).Key} more than once.");

        var gitHub = listed.Contains(GitHub);
        if (gitHub && missing.Length > 0)
            throw new InvalidOperationException($"SignIn__Providers lists github, which needs {string.Join(" and ", missing)}.");

        // Read last, so the message about the address comes after any about the list itself.
        var passkeys = listed.Contains(Passkey) ? PasskeySite.From(configuration) : null;
        return new SignInSettings(listed, [], InviteOnly: !gitHub || registration != OpenRegistration, passkeys);
    }
}
