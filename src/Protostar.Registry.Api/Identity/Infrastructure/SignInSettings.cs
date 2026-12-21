namespace Protostar.Registry.Api.Identity;

/// <summary>Which ways in the registry offers and who may join, as <c>SignIn__Providers</c> and <c>GitHub__*</c> say (ADR 0017 section 1).</summary>
/// <remarks>
/// <para>
/// With <c>SignIn__Providers</c> unset the registry offers GitHub and any GitHub account may join, as every release before it did.
/// That holds without a GitHub app too, until there is a built-in sign-in to offer instead: the registry starts, says in its log
/// that nobody can sign in, and works once the app is set.
/// </para>
/// <para>
/// A value this release cannot honor stops startup rather than being ignored. An operator who lists <c>passkey</c>, or who lists
/// <c>github</c> and expects ADR 0017's default of <c>invite</c>, would otherwise run a registry that anyone can join.
/// </para>
/// </remarks>
/// <param name="Providers">The hints of the providers to offer (<see cref="AuthProvider.Hint"/>), in the order the sign-in page shows them.</param>
/// <param name="MissingGitHubSettings">The GitHub settings that are not set, without which a GitHub sign-in cannot succeed; empty when none is.</param>
public sealed record SignInSettings(IReadOnlyList<string> Providers, IReadOnlyList<string> MissingGitHubSettings)
{
    /// <summary>The hint of the GitHub provider.</summary>
    public const string GitHub = "github";

    /// <summary>The value of <c>GitHub__Registration</c> that lets any GitHub account join, and the only one this release has.</summary>
    public const string OpenRegistration = "open";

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
        if (registration == InviteRegistration)
            throw new InvalidOperationException(
                "GitHub__Registration=invite is not available in this release: it has no invites yet, so nobody could join. Set it to open, or wait for the release that adds them.");

        if (string.IsNullOrWhiteSpace(section.Value))
            return new SignInSettings([GitHub], missing);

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
        if (registration != OpenRegistration)
            throw new InvalidOperationException(
                "SignIn__Providers is set and GitHub__Registration is not, which means that joining needs an invite, and this release has no invites yet. " +
                "Set GitHub__Registration=open to let any GitHub account join, or leave SignIn__Providers unset.");

        return new SignInSettings(listed, missing);
    }
}
