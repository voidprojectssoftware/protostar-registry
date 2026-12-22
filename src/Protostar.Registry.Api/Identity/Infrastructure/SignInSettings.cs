namespace Protostar.Registry.Api.Identity;

/// <summary>Which ways in the registry offers and who may join, as <c>SignIn__Providers</c> and <c>GitHub__*</c> say (ADR 0017 section 1).</summary>
/// <remarks>
/// <para>
/// With <c>SignIn__Providers</c> unset and <c>GitHub__ClientId</c> set, the registry offers GitHub and any GitHub account may join, as every
/// release before it did. With both unset it offers the built-in sign-in, chosen by its address: a passkey where one can work (an https host
/// name, <see cref="PasskeySite"/>), otherwise a password the registry makes (plain HTTP, an IP address, or no fixed address at all). A name
/// that only a private network knows gets both, because a browser refuses passkeys there until the machine trusts the certificate, which
/// cannot be seen from here (ADR 0019).
/// </para>
/// <para>
/// Once <c>SignIn__Providers</c> is set, joining with GitHub needs an invite unless <c>GitHub__Registration</c> says <c>open</c>. Joining with a
/// passkey or a password always does. A value this release cannot honor stops startup rather than being ignored, and so does
/// <c>passkey</c> without an address a passkey can belong to.
/// </para>
/// </remarks>
/// <param name="Providers">The hints of the providers to offer (<see cref="AuthProvider.Hint"/>), in the order the sign-in page shows them.</param>
/// <param name="MissingGitHubSettings">The GitHub settings that are not set, without which a GitHub sign-in cannot succeed; empty when none is, or GitHub is not offered.</param>
/// <param name="InviteOnly">Whether every new account needs an <see cref="Invite"/>, a GitHub one included. A passkey or password account always does, and an account that exists never does.</param>
/// <param name="Passkeys">Where passkeys belong, when <c>passkey</c> is offered; <c>null</c> when it is not.</param>
public sealed record SignInSettings(IReadOnlyList<string> Providers, IReadOnlyList<string> MissingGitHubSettings, bool InviteOnly, PasskeySite? Passkeys = null)
{
    /// <summary>The configuration key of <see cref="FirstAccountIsAdministrator"/>.</summary>
    public const string FirstAccountSetting = "SignIn:FirstAccountIsAdministrator";

    /// <summary>Whether, while the registry has no account, the first one made needs no invite and is an administrator's (ADR 0020).</summary>
    /// <remarks>
    /// <c>SignIn__FirstAccountIsAdministrator</c>, <c>true</c> unless it says <c>false</c>. Whether there is an account is asked when one is made,
    /// in the transaction that makes it, never at startup: <c>Startup__Checks=first-use</c> promises a start without the database.
    /// </remarks>
    public bool FirstAccountIsAdministrator { get; init; } = true;

    /// <summary>The hint of the GitHub provider.</summary>
    public const string GitHub = "github";

    /// <summary>The hint of the passkey provider.</summary>
    public const string Passkey = "passkey";

    /// <summary>The hint of the password the registry makes.</summary>
    public const string Password = "password";

    // The values of GitHub__Registration: any GitHub account may join, or only one with an invite.
    private const string OpenRegistration = "open";
    private const string InviteRegistration = "invite";

    private static readonly string[] Available = [Passkey, Password, GitHub];

    /// <summary>Reads the settings.</summary>
    /// <param name="configuration">The registry's settings.</param>
    /// <param name="development">
    /// Whether the registry runs in Development. There, with neither <c>SignIn__Providers</c> nor a GitHub app, it stays as it was before the
    /// built-in sign-in: GitHub, open, beside the dev sign-in, so a local run signs in as <c>dev</c> without an invite.
    /// </param>
    /// <exception cref="InvalidOperationException">A value is unknown, contradicts another, or asks for what this release does not have. The message names the setting.</exception>
    public static SignInSettings From(IConfiguration configuration, bool development = false) =>
        Providing(configuration, development) with { FirstAccountIsAdministrator = FirstAccountFrom(configuration) };

    // SignIn__FirstAccountIsAdministrator: unset or empty is the default, true.
    private static bool FirstAccountFrom(IConfiguration configuration) => configuration[FirstAccountSetting]?.Trim().ToLowerInvariant() switch
    {
        null or "" or "true" => true,
        "false" => false,
        var other => throw new InvalidOperationException($"SignIn__FirstAccountIsAdministrator has '{other}'. It takes true or false."),
    };

    private static SignInSettings Providing(IConfiguration configuration, bool development)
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
        {
            if (development || !string.IsNullOrWhiteSpace(configuration["GitHub:ClientId"]))
                return new SignInSettings([GitHub], missing, InviteOnly: registration == InviteRegistration);

            // Neither the setting nor a GitHub app: the built-in sign-in, which always needs an invite.
            return PasskeySite.Where(configuration) switch
            {
                null => new SignInSettings([Password], [], InviteOnly: true),
                { IsPrivateName: true } site => new SignInSettings([Passkey, Password], [], InviteOnly: true, site),
                { } site => new SignInSettings([Passkey], [], InviteOnly: true, site),
            };
        }

        var listed = section.Value.Split(',', StringSplitOptions.TrimEntries).Select(name => name.ToLowerInvariant()).ToList();
        foreach (var name in listed)
        {
            if (!Available.Contains(name))
                throw new InvalidOperationException(
                    $"SignIn__Providers has '{section.Value}'. It takes a comma-separated list of providers; this release has {string.Join(", ", Available)}.");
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
