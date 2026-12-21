using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>The operator's commands for accounts: <c>create-invite</c> and <c>make-admin</c> (ADR 0017 section 3).</summary>
/// <remarks>
/// <c>create-invite</c> writes the invite's link, a secret, to standard output and nothing else there, so a script can take it. Everything else
/// goes to standard error, log lines included. It never goes through the logger, whose lines are exported with the telemetry.
/// Neither uses the object store, so neither checks whose it is.
/// </remarks>
public static class AccountCommands
{
    /// <summary>Makes an invite: <c>create-invite [--admin] [--url https://registry.example.com]</c>.</summary>
    public const string CreateInvite = "create-invite";

    /// <summary>Makes an account an administrator's: <c>make-admin ACCOUNT</c>.</summary>
    public const string MakeAdmin = "make-admin";

    /// <summary>Runs one of the two after preparing the schema as <paramref name="mode"/> says, and returns the exit code.</summary>
    /// <param name="services">The host's services.</param>
    /// <param name="mode">What to do about the schema first, as for serving.</param>
    /// <param name="args">The command and its arguments. One it does not know stops it before it changes anything.</param>
    /// <param name="output">For the link, and nothing else.</param>
    /// <param name="messages">For everything said to a person.</param>
    public static async Task<int> RunAsync(IServiceProvider services, MigrationMode mode, string[] args, TextWriter output, TextWriter messages)
    {
        return args switch
        {
            [CreateInvite, .. var options] => await CreateInviteAsync(services, mode, options, output, messages),
            [MakeAdmin, var account] when !account.StartsWith('-') && account.Trim().Length > 0 => await MakeAdminAsync(services, mode, account.Trim(), messages),
            _ => Usage(messages, $"{MakeAdmin} ACCOUNT, where ACCOUNT is the name the account is known by or its id"),
        };
    }

    private static async Task<int> CreateInviteAsync(IServiceProvider services, MigrationMode mode, string[] options, TextWriter output, TextWriter messages)
    {
        const string usage = $"{CreateInvite} [--admin] [--url https://registry.example.com]";
        var forAdministrator = false;
        Uri? origin = null;
        for (var i = 0; i < options.Length; i++)
        {
            if (options[i] == "--admin")
                forAdministrator = true;
            else if (options[i] == "--url" && i + 1 < options.Length && PublicOrigin.TryParse(options[++i], out origin))
                continue;
            else
                return Usage(messages, usage);
        }

        var configuration = services.GetRequiredService<IConfiguration>();
        origin ??= PublicOrigin.From(configuration);
        if (origin is null && Uri.TryCreate(configuration["OpenIddict:Issuer"], UriKind.Absolute, out var issuer))
            origin = new Uri(issuer.GetLeftPart(UriPartial.Authority));

        if (!await SchemaMigration.PrepareForStartAsync(services, mode))
            return 1;
        await using var scope = services.CreateAsyncScope();
        var (invite, code) = await scope.ServiceProvider.GetRequiredService<InviteService>().MakeForOperatorAsync(forAdministrator, CancellationToken.None);

        await output.WriteLineAsync(origin is null ? code.Value : InviteLink.Of(origin, code));
        await output.FlushAsync();
        await messages.WriteLineAsync(
            $"This invite makes one {(forAdministrator ? "administrator's account" : "account")}. It works once, until {invite.ExpiresAt.UtcDateTime:yyyy-MM-dd HH:mm} UTC. " +
            "Whoever has it can use it. " +
            (origin is null
                ? $"The registry's address is not configured ({PublicOrigin.Key}), so this is only the code: open {JoinPageEndpoints.Path} on the registry and paste it, or give the address with --url."
                : "Open the link in a browser."));
        return 0;
    }

    private static async Task<int> MakeAdminAsync(IServiceProvider services, MigrationMode mode, string account, TextWriter messages)
    {
        if (!await SchemaMigration.PrepareForStartAsync(services, mode))
            return 1;
        await using var scope = services.CreateAsyncScope();
        var (made, named) = await scope.ServiceProvider.GetRequiredService<AccountService>().MakeAdministratorAsync(account, CancellationToken.None);
        if (made)
        {
            await messages.WriteLineAsync($"{Describe(named[0])} is an administrator and can invite people at {InvitePageEndpoints.Path}.");
            return 0;
        }

        await messages.WriteLineAsync(named.Count == 0
            ? $"No account is known by that name or id. The person has to join first; `{CreateInvite} --admin` makes an invite for an administrator who has no account yet."
            : $"More than one account is known by that name, so none was changed. Run {MakeAdmin} again with the id of the right one:");
        foreach (var user in named)
            await messages.WriteLineAsync($"  {Describe(user)}");
        return 1;
    }

    private static string Describe(User user) =>
        $"{user.Login} ({user.Id}, {(user.GitHubId is { } gitHubId ? $"GitHub id {gitHubId}" : "no GitHub account")}, joined {user.CreatedAt.UtcDateTime:yyyy-MM-dd})";

    private static int Usage(TextWriter messages, string usage)
    {
        messages.WriteLine($"Nothing was changed. Usage: {usage}");
        return 1;
    }
}
