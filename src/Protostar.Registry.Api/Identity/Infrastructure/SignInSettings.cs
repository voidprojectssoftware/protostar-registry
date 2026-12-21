namespace Protostar.Registry.Api.Identity;

/// <summary>Which ways in the registry offers and who may join, as <c>SignIn__Providers</c> and <c>GitHub__*</c> say (ADR 0017 section 1).</summary>
/// <remarks>
/// <para>
/// With <c>SignIn__Providers</c> unset the registry offers GitHub and any GitHub account may join, as every release before it did.
/// That holds without a GitHub app too, until there is a built-in sign-in to offer instead: the registry starts, says in its log
/// that nobody can sign in, and works once the app is set.
/// </para>
/// <para>
/// Once <c>SignIn__Providers</c> is set, joining needs an invite unless <c>GitHub__Registration</c> says <c>open</c>. A value this release
/// cannot honor, such as <c>passkey</c>, stops startup rather than being ignored.
/// </para>
/// </remarks>
/// <param name="Providers">The hints of the providers to offer (<see cref="AuthProvider.Hint"/>), in the order the sign-in page shows them.</param>
/// <param name="MissingGitHubSettings">The GitHub settings that are not set, without which a GitHub sign-in cannot succeed; empty when none is.</param>
/// <param name="InviteOnly">Whether a GitHub account that has no account here needs an <see cref="Invite"/> to get one. An account that exists never does.</param>
public sealed record SignInSettings(IReadOnlyList<string> Providers, IReadOnlyList<string> MissingGitHubSettings, bool InviteOnly)
{
    /// <summary>The hint of the GitHub provider.</summary>
    public const string GitHub = "github";

    // The values of GitHub__Registration: any GitHub account may join, or only one with an invite.
    private const string OpenRegistration = "open";
    private const string InviteRegistration = "invite";

    // Named by ADR 0017 and built by the stories after this one.
    private static readonly string[] NotYetAvailable = ["passkey", "password"];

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
            throw new InvalidOperationException("SignIn__Providers is one comma-separated value, such as github, not a list of settings.");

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
                    $"SignIn__Providers lists {name}, which is not available in this release. The only provider it has is github.");
            if (name != GitHub)
                throw new InvalidOperationException($"SignIn__Providers has '{section.Value}'. It takes a comma-separated list of providers; the only one this release has is github.");
        }

        if (listed.Count > 1)
            throw new InvalidOperationException("SignIn__Providers lists github more than once.");
        if (missing.Length > 0)
            throw new InvalidOperationException($"SignIn__Providers lists github, which needs {string.Join(" and ", missing)}.");

        return new SignInSettings(listed, missing, InviteOnly: registration != OpenRegistration);
    }
}
