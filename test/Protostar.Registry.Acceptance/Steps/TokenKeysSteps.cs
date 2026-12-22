using System.Net;
using System.Net.Http.Headers;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for TokenKeys.feature: a registry that keeps the token keys it makes in a folder.</summary>
[Binding]
public sealed class TokenKeysSteps : IDisposable
{
    private readonly RegistryScenario _scenario;
    private readonly string _parent = Directory.CreateTempSubdirectory("protostar-token-keys-").FullName;
    private string _token = "";
    private Exception? _refusal;

    public TokenKeysSteps(RegistryScenario scenario) => _scenario = scenario;

    private string Kept => Path.Combine(_parent, "kept");

    private string Empty => Path.Combine(_parent, "empty");

    public void Dispose() => Directory.Delete(_parent, recursive: true);

    [Given("a registry that keeps its token keys in a new folder")]
    public Task GivenARegistry() => _scenario.StartAsync(settings: On(Kept));

    [Given("alice has signed in to it")]
    public async Task GivenAliceHasSignedIn() => _token = await _scenario.IssueTokenAsync("alice", "protostar-cli", "openid profile registry");

    [When("it restarts on the same folder of token keys")]
    public Task WhenItRestarts() => RestartAsync(Kept);

    [When("a second instance starts on the same folder of token keys")]
    public void WhenASecondInstanceStarts() => _scenario.StartSecondInstance(settings: On(Kept));

    [When("it restarts on an empty folder of token keys")]
    public async Task WhenItRestartsOnAnEmptyFolder()
    {
        Directory.CreateDirectory(Empty);
        _refusal = await Record.ExceptionAsync(() => RestartAsync(Empty));
    }

    [When("it restarts on the empty folder again")]
    public Task WhenItRestartsOnTheFormerlyEmptyFolder() => RestartAsync(Empty);

    [When("the operator runs make-token-keys on the empty folder")]
    public async Task WhenTheOperatorMakesKeys()
    {
        var ran = await _scenario.RunCommandAsync(TokenKeysFolder.MakeCommand, On(Empty));
        Assert.True(ran.ExitCode == 0, ran.Output);
        Assert.Contains("Everybody signs in again", ran.Output);
    }

    [Then("it refuses to start, saying to restore the token keys, and the folder is still empty")]
    public void ThenItRefuses()
    {
        var message = Assert.IsType<InvalidOperationException>(_refusal).Message;
        Assert.Contains("has no token keys, but the database has accounts", message);
        Assert.Contains("restore the folder from a backup", message);
        Assert.Empty(Directory.GetFileSystemEntries(Empty));
    }

    [Then("alice's token from before still works")]
    public async Task ThenTheTokenWorks() => Assert.Equal(HttpStatusCode.OK, await AskAsync(_scenario.CreateAnonymousClient()));

    [Then("the second instance takes alice's token")]
    public async Task ThenTheSecondInstanceTakesIt() =>
        Assert.Equal(HttpStatusCode.OK, await AskAsync(RegistryScenario.CreateBrowserOn(_scenario.SecondFactory, new CookieContainer())));

    [Then("alice's token from before no longer works")]
    public async Task ThenTheTokenDoesNotWork() => Assert.Equal(HttpStatusCode.Unauthorized, await AskAsync(_scenario.CreateAnonymousClient()));

    [Then("alice can sign in again")]
    public async Task ThenAliceCanSignIn()
    {
        await GivenAliceHasSignedIn();
        await ThenTheTokenWorks();
    }

    private async Task RestartAsync(string folder)
    {
        await _scenario.StopAsync();
        await _scenario.StartAsync(settings: On(folder));
    }

    private async Task<HttpStatusCode> AskAsync(HttpClient http)
    {
        using (http)
        {
            http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _token);
            return (await http.GetAsync("/v1/skills")).StatusCode;
        }
    }

    // The suite's registries have certificates configured, which win over the folder, so they are taken away here.
    private static Dictionary<string, string> On(string folder) => new()
    {
        ["OpenIddict:SigningCertificate:Path"] = "",
        ["OpenIddict:EncryptionCertificate:Path"] = "",
        ["OpenIddict:KeysFolder"] = folder,
    };
}
