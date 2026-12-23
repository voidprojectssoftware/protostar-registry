using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Identity;

/// <summary>The operator's commands for accounts: <c>create-invite</c>, <c>make-admin</c>, <c>create-recovery-link</c>, <c>close-account</c> and <c>reopen-account</c> (ADR 0017 sections 3 and 4, ADR 0022).</summary>
/// <remarks>
/// <c>create-invite</c> and <c>create-recovery-link</c> write their link, a secret, to standard output and nothing else there, so a script can take
/// it. Everything else goes to standard error, log lines included. A link never goes through the logger, whose lines are exported with the
/// telemetry. None of them uses the object store, so none checks whose it is.
/// </remarks>
public static class AccountCommands
{
    /// <summary>Makes an invite: <c>create-invite [--admin] [--url https://registry.example.com]</c>.</summary>
    public const string CreateInvite = "create-invite";

    /// <summary>Makes an account an administrator's: <c>make-admin ACCOUNT</c>.</summary>
    public const string MakeAdmin = "make-admin";

    /// <summary>Makes a link that signs in to an account once: <c>create-recovery-link ACCOUNT [--sign-out-everywhere] [--url https://registry.example.com]</c>.</summary>
    public const string CreateRecoveryLink = "create-recovery-link";

    /// <summary>Closes an account when somebody leaves, and ends everything it holds: <c>close-account ACCOUNT</c>.</summary>
    public const string CloseAccount = "close-account";

    /// <summary>Opens a closed account again: <c>reopen-account ACCOUNT</c>.</summary>
    public const string ReopenAccount = "reopen-account";

    /// <summary>Runs one of them after preparing the schema as <paramref name="mode"/> says, and returns the exit code.</summary>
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
            [MakeAdmin, ..] => Usage(messages, $"{MakeAdmin} ACCOUNT, where ACCOUNT is the name the account is known by or its id"),
            [CreateRecoveryLink, .. var options] => await CreateRecoveryLinkAsync(services, mode, options, output, messages),
            [CloseAccount or ReopenAccount, var account] when !account.StartsWith('-') && account.Trim().Length > 0 =>
                await CloseOrReopenAsync(services, mode, args[0] == CloseAccount, account.Trim(), messages),
            [CloseAccount or ReopenAccount, ..] => Usage(messages, $"{args[0]} ACCOUNT, where ACCOUNT is the name the account is known by or its id"),
            _ => Usage(messages, $"{MakeAdmin} ACCOUNT, where ACCOUNT is the name the account is known by or its id"),
        };
    }

    private static async Task<int> CreateRecoveryLinkAsync(IServiceProvider services, MigrationMode mode, string[] options, TextWriter output, TextWriter messages)
    {
        const string usage = $"{CreateRecoveryLink} ACCOUNT [--sign-out-everywhere] [--url https://registry.example.com], where ACCOUNT is the name the account is known by or its id";
        string? account = null;
        var signOutEverywhere = false;
        Uri? origin = null;
        for (var i = 0; i < options.Length; i++)
        {
            if (options[i] == "--sign-out-everywhere")
                signOutEverywhere = true;
            else if (options[i] == "--url" && i + 1 < options.Length && PublicOrigin.TryParse(options[++i], out origin))
                continue;
            else if (account is null && !options[i].StartsWith('-') && options[i].Trim().Length > 0)
                account = options[i].Trim();
            else
                return Usage(messages, usage);
        }

        if (account is null)
            return Usage(messages, usage);
        if (!services.GetRequiredService<AuthProviders>().OffersRecovery)
        {
            await messages.WriteLineAsync("Nothing was changed. This registry does not offer passkeys or a password (SignIn__Providers), so a recovery link would " +
                "sign in to nothing that lasts. An account that signs in with GitHub gets back in with GitHub's own account recovery.");
            return 1;
        }

        origin ??= OriginOf(services.GetRequiredService<IConfiguration>());
        if (!await SchemaMigration.PrepareForStartAsync(services, mode))
            return 1;
        await using var scope = services.CreateAsyncScope();
        var made = await scope.ServiceProvider.GetRequiredService<RecoveryService>().MakeLinkForOperatorAsync(account, signOutEverywhere, CancellationToken.None);
        if (made.AccountClosed)
        {
            await messages.WriteLineAsync($"Nothing was changed. {Describe(made.Named[0])} is closed, so nothing signs in to it. Run {ReopenAccount} first.");
            return 1;
        }

        if (made.Secret is not { } secret)
        {
            await messages.WriteLineAsync(made.Named.Count == 0
                ? "Nothing was changed. No account is known by that name or id."
                : $"Nothing was changed. More than one account is known by that name. Run {CreateRecoveryLink} again with the id of the right one:");
            foreach (var user in made.Named)
                await messages.WriteLineAsync($"  {Describe(user)}");
            return 1;
        }

        await output.WriteLineAsync(origin is null ? secret.Grouped : $"{origin.GetLeftPart(UriPartial.Authority)}{RecoveryEndpoints.Path}#{secret.Value}");
        await output.FlushAsync();
        await messages.WriteLineAsync(
            $"This link signs in to {Describe(made.Named[0])} once, until {made.ExpiresAt!.Value.UtcDateTime:yyyy-MM-dd HH:mm} UTC. Whoever has it can use it, " +
            "so give it to the person only. Any recovery link made for the account before stopped working. " +
            (origin is null
                ? $"The registry's address is not configured ({PublicOrigin.Key}), so this is only the code: open {RecoveryEndpoints.Path} on the registry and paste it, or give the address with --url."
                : "Open the link in a browser: it asks for a new passkey or password."));
        if (made.SignedOut is { } ended)
            await messages.WriteLineAsync(
                $"Signed out everywhere: every browser of the account signs in again, and {ended.AccessTokens} access token(s), {ended.ClientSignIns} client sign-in(s) " +
                $"and {ended.ClientTokens} client token(s) were revoked. If a deploy is in progress, an instance of the earlier release that is still serving " +
                "does not check this: run the command again once the deploy has finished, and give out the newest link.");
        return 0;
    }

    private static Uri? OriginOf(IConfiguration configuration) =>
        PublicOrigin.From(configuration) ?? (Uri.TryCreate(configuration["OpenIddict:Issuer"], UriKind.Absolute, out var issuer)
            ? new Uri(issuer.GetLeftPart(UriPartial.Authority))
            : null);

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

    private static async Task<int> CloseOrReopenAsync(IServiceProvider services, MigrationMode mode, bool close, string account, TextWriter messages)
    {
        if (!await SchemaMigration.PrepareForStartAsync(services, mode))
            return 1;
        await using var scope = services.CreateAsyncScope();
        var administration = scope.ServiceProvider.GetRequiredService<AdministrationService>();
        var done = close
            ? await administration.CloseForOperatorAsync(account, CancellationToken.None)
            : await administration.ReopenForOperatorAsync(account, CancellationToken.None);
        if (done.Named is not [var user])
        {
            await messages.WriteLineAsync(done.Named.Count == 0
                ? "Nothing was changed. No account is known by that name or id."
                : $"Nothing was changed. More than one account is known by that name. Run {(close ? CloseAccount : ReopenAccount)} again with the id of the right one:");
            foreach (var named in done.Named)
                await messages.WriteLineAsync($"  {Describe(named)}");
            return 1;
        }

        if (done.Refusal == AdministrationRefusal.LastAdministrator)
        {
            await messages.WriteLineAsync($"Nothing was changed. {Describe(user)} is the registry's last open administrator. Run {MakeAdmin} for another account first.");
            return 1;
        }

        await messages.WriteLineAsync((close, done.Changed) switch
        {
            (true, true) => $"{Describe(user)} is closed. Nothing signs in to it, and every browser, client sign-in and access token it had was ended. " +
                $"Its data stays. {ReopenAccount} opens it again. If a deploy is in progress, an instance of the earlier release that is still serving " +
                "does not check this: run the command again once the deploy has finished.",
            (true, false) => $"{Describe(user)} was closed already. Nothing was changed.",
            (false, true) => $"{Describe(user)} is open again. Its ways in sign in to it; what it held before it was closed stays ended.",
            (false, false) => $"{Describe(user)} is open. Nothing was changed.",
        });
        return 0;
    }

    private static string Describe(User user) =>
        $"{user.Login} ({user.Id}, {(user.GitHubId is { } gitHubId ? $"GitHub id {gitHubId}" : "no GitHub account")}, joined {user.CreatedAt.UtcDateTime:yyyy-MM-dd})";

    private static int Usage(TextWriter messages, string usage)
    {
        messages.WriteLine($"Nothing was changed. Usage: {usage}");
        return 1;
    }
}
