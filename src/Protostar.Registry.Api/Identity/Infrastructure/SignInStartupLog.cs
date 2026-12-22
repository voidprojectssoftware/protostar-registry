namespace Protostar.Registry.Api.Identity;

/// <summary>Says once, as the registry starts, how people sign in and who may join. Touches nothing else.</summary>
internal sealed class SignInStartupLog : IHostedService
{
    private readonly AuthProviders _providers;
    private readonly SignInSettings _settings;
    private readonly ProofTags _tags;
    private readonly ILogger<SignInStartupLog> _logger;

    public SignInStartupLog(AuthProviders providers, SignInSettings settings, ProofTags tags, ILogger<SignInStartupLog> logger)
    {
        _providers = providers;
        _settings = settings;
        _tags = tags;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        var offered = string.Join(", ", _providers.All.Select(p => p.Hint));
        if (_settings.InviteOnly)
            _logger.SignInOfferedByInvite(offered, AccountCommands.CreateInvite);
        else if (_settings.Passkeys is not null)
            _logger.SignInOfferedOpenToGitHub(offered, AccountCommands.CreateInvite);
        else
            _logger.SignInOffered(offered);
        if (_settings.FirstAccountIsAdministrator && _tags.Required)
            _logger.FirstAccountIsAdministratorWithKey(AccountCommands.CreateInvite);
        else if (_settings.FirstAccountIsAdministrator)
            _logger.FirstAccountIsAdministrator();
        // Development signs in without GitHub, so there it is a normal way to run.
        if (_settings.MissingGitHubSettings.Count > 0 && !_providers.OffersDevelopmentSignIn)
            _logger.NobodyCanSignIn(string.Join(" and ", _settings.MissingGitHubSettings));
        if (_tags.Required)
            _logger.SignInKeySet(_tags.AcceptsPrevious ? $"{SignInKey.Setting} or {SignInKey.PreviousSetting}" : SignInKey.Setting);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
