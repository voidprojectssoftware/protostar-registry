using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Passkeys.feature, beside the invites' own: the same browsers, invites and registry, with a passkey as the way in.</summary>
/// <remarks>
/// Each ceremony is what <c>pages.js</c> does in a browser: the page's form, the options from the registry, the authenticator's answer in
/// the form's <c>credential</c> field, and the form posted. <see cref="SoftwareAuthenticator"/> stands in for the browser's own.
/// </remarks>
[Scope(Feature = "Someone with an invite joins with a passkey, and only that passkey signs in to the account")]
public sealed partial class InviteSteps
{
    private const string JoinCookie = "__Host-protostar.passkey-join";
    private const string SignInCookie = "__Host-protostar.passkey-sign-in";
    private const string CodesHeading = "<h1>Save your recovery codes</h1>";

    private readonly ShiftedTime _time = new();
    private readonly Dictionary<string, SoftwareAuthenticator> _authenticators = [];
    private readonly List<string> _sentOptions = [];
    private readonly Dictionary<string, List<string>> _recoveryCodes = [];
    private string _passkeyBefore = "";
    private string _login = "";

    // ── the registry ──────────────────────────────────────────────────────────────

    [Given("a registry that offers passkeys and GitHub, and needs an invite")]
    public Task GivenPasskeysAndGitHub()
    {
        OfferPasskeys("passkey,github");
        _settings["GitHub:Registration"] = "invite";
        return StartAsync(second: false);
    }

    [Given("a registry that offers passkeys, on two instances")]
    public Task GivenPasskeysOnTwoInstances()
    {
        OfferPasskeys("passkey");
        return StartAsync(second: true);
    }

    [Given("^a registry (with|without) a sign-in key that offers passkeys, on two instances$")]
    public Task GivenPasskeysWithKeyOnTwoInstances(string with)
    {
        if (with == "with")
            AddKey();
        return GivenPasskeysOnTwoInstances();
    }

    [Given("a registry with a sign-in key that offers passkeys, logs everything and exports its telemetry")]
    public Task GivenPasskeysThatTell()
    {
        OfferPasskeys("passkey,github");
        return GivenARegistryThatTells("with");
    }

    private void OfferPasskeys(string providers)
    {
        _settings["SignIn:Providers"] = providers;
        _settings["PublicOrigin"] = "https://localhost";
    }

    // ── joining ───────────────────────────────────────────────────────────────────

    [Given("{string} has joined with a passkey")]
    public async Task GivenJoinedWithPasskey(string person)
    {
        _code = await MakeAsync(false);
        _last = await JoinWithPasskeyAsync(person, person, person, _code);
        Assert.Equal(Done, _last.Location);
        _before = await scenario.TableRowCountsAsync();
    }

    [Given("{string} and {string} have joined with passkeys")]
    public async Task GivenBothJoined(string first, string second)
    {
        await GivenJoinedWithPasskey(first);
        await GivenJoinedWithPasskey(second);
        _passkeyBefore = await PasskeyRowAsync(first);
    }

    [When("{string} starts the CLI's sign-in, joins with the invite and a passkey, and calls herself {string}")]
    public async Task WhenJoinsFromTheCli(string person, string name)
    {
        _last = await GetAsync(person, CliRequest());
        Assert.StartsWith("/login?returnUrl=", _last.Location);
        _last = await GetAsync(person, _last.Location!);
        _last = await GetAsync(person, LinkTo("/join?returnUrl="));
        var returnUrl = Form()[JoinPages.ReturnUrlField];
        Assert.StartsWith("/connect/authorize?", returnUrl);
        _last = await FollowAsync(person, await JoinWithPasskeyAsync(person, person, name, _code, returnUrl));
    }

    [Then("the CLI is sent a code for the request {string} was waiting with")]
    public async Task ThenCodeFor(string person) => await AssertCodeAsync(person, person, _last);

    [Then("the invite was used by {string}, who has one passkey and no GitHub account")]
    public async Task ThenUsedByPasskeyAccount(string person) => Assert.Equal([person, "False", "", "", person.ToLowerInvariant(), "1"], Assert.Single(await scenario.QueryAsync($"""
        SELECT u."Login", u."IsAdministrator", coalesce(u."GitHubId", ''), coalesce(u."GitHubLogin", ''), u."ChosenName",
               (SELECT count(*) FROM "Passkeys" p WHERE p."UserId" = u."Id")
        FROM "Invites" i JOIN "Users" u ON u."Id" = i."UsedById" WHERE i."UsedAt" IS NOT NULL AND i."Hash" = '{HashOf(_code)}'
        """)));

    [When("{string} joins with it, asking for the options on one instance and answering on the other")]
    public async Task WhenJoinsAcrossInstances(string person)
    {
        _last = await JoinWithPasskeyAsync(person, person, person, _code, begin: scenario.Factory, finish: scenario.SecondFactory);
        Assert.Equal(Done, _last.Location);
    }

    [When("{string} starts the CLI's sign-in in a new browser, asking for the options on one instance and answering on the other")]
    public async Task WhenSignsInAcrossInstances(string person)
    {
        var browser = person + " 2";
        _last = await GetAsync(browser, CliRequest(), scenario.SecondFactory);
        // The only provider: its challenge sends the browser to the sign-in page, whose button starts the prompt.
        Assert.StartsWith("/login?returnUrl=", _last.Location);
        _last = await GetAsync(browser, _last.Location!, scenario.SecondFactory);
        _last = await FollowAsync(browser, await SignInWithPasskeyAsync(browser, person, begin: scenario.SecondFactory, finish: scenario.Factory));
        _browsers[person] = _browsers[browser];
    }

    [When("{int} people make passkeys with it at once")]
    public async Task WhenPeopleMakePasskeys(int count)
    {
        var ready = new List<(string Browser, Dictionary<string, string> Form, RegistryFactory Finish)>();
        for (var i = 0; i < count; i++)
        {
            var person = $"person-{i}";
            var begin = i % 2 == 0 ? scenario.Factory : scenario.SecondFactory;
            _last = await PostAsync(person, JoinPageEndpoints.Path, new() { ["code"] = _code, ["provider"] = "passkey", ["returnUrl"] = "" }, begin);
            var form = Form();
            form[PasskeyPages.NameField] = person;
            _last = await PostAsync(person, PasskeyEndpoints.NamePath, form, begin);
            form = Form();
            var options = await PostAsync(person, PasskeyEndpoints.JoinOptionsPath, form, begin);
            form[PasskeyPages.CredentialField] = Authenticator(person).Create(options.Page);
            ready.Add((person, form, i % 2 == 0 ? scenario.SecondFactory : scenario.Factory));
        }

        // Every answer reads the invite as not used before any of them writes it.
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(scenario.Database));
        await connection.OpenAsync();
        await using var holding = await connection.BeginTransactionAsync();
        await new NpgsqlCommand("""SELECT 1 FROM "Invites" FOR UPDATE""", connection, holding).ExecuteNonQueryAsync();
        var answers = Task.WhenAll(ready.Select(one => Task.Run(() => PostAsync(one.Browser, PasskeyEndpoints.JoinPath, one.Form, one.Finish))));
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await WaitingAsync() < count)
        {
            Assert.True(DateTime.UtcNow < deadline, "Not everyone came to write the invite.");
            await Task.Delay(50);
        }

        await holding.CommitAsync();
        _answers = [.. await answers];

        async Task<int> WaitingAsync() => int.Parse((await scenario.QueryAsync(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"))[0][0]!, CultureInfo.InvariantCulture);
    }

    [Then("one of them joins, and the others are told that it was already used")]
    public void ThenOneJoins()
    {
        Assert.Single(_answers, answer => answer.Status == HttpStatusCode.OK && answer.Page.Contains(CodesHeading, StringComparison.Ordinal));
        Assert.All(_answers.Where(answer => !answer.Page.Contains(CodesHeading, StringComparison.Ordinal)), answer =>
        {
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Contains("This invite was already used.", answer.Page);
        });
        Assert.DoesNotContain(scenario.SecondFactory.Logs.Entries, entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [Then("the registry has 1 account and 1 passkey, and the invite says that account used it")]
    public async Task ThenOneAccountAndPasskey()
    {
        await ThenAccounts(1);
        Assert.Equal("1", (await scenario.QueryAsync("""SELECT count(*) FROM "Invites" i JOIN "Users" u ON u."Id" = i."UsedById" WHERE i."UsedAt" IS NOT NULL"""))[0][0]);
        // A race that was lost is not a fault, so nothing about it is logged as one.
        Assert.DoesNotContain(scenario.Factory.Logs.Entries, entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
        Assert.Equal("1", (await scenario.QueryAsync("""SELECT count(*) FROM "Passkeys" p JOIN "Invites" i ON i."UsedById" = p."UserId" """))[0][0]);
        Assert.Equal("1", (await scenario.QueryAsync("""SELECT count(*) FROM "Passkeys" """))[0][0]);
    }

    // ── signing in ────────────────────────────────────────────────────────────────

    [When("claude.ai asks {string} to sign in in a new browser, and she signs in with her passkey and approves it")]
    public async Task WhenClaudeAsks(string person)
    {
        var browser = person + " 2";
        _person = browser;
        _last = await GetAsync(browser, ClaudeRequest());
        Assert.StartsWith("/login?returnUrl=", _last.Location);
        _last = await GetAsync(browser, _last.Location!);
        _last = await SignInWithPasskeyAsync(browser, person);
        Assert.StartsWith("/connect/authorize?", _last.Location);
        _last = await GetAsync(browser, _last.Location!);
        Assert.Contains("Approve", _last.Page);
        var form = Form();
        form[ConsentPages.DecisionField] = "approve";
        _last = await PostAsync(browser, WebUtility.HtmlDecode(FormAction()), form);
    }

    [Then("claude.ai is sent a code")]
    public void ThenClaudeIsSentACode() => AssertClaudeCode(_last);

    [Then("claude.ai's next request is sent a code at once")]
    public async Task ThenNextRequestPasses() => AssertClaudeCode(await GetAsync(_person, ClaudeRequest()));

    private static void AssertClaudeCode(Answer answer)
    {
        Assert.StartsWith(ServedClientMetadataDocuments.ClaudeAiCallback + "?", answer.Location);
        Assert.NotEmpty(QueryHelpers.ParseQuery(new Uri(answer.Location!).Query)["code"].ToString());
    }

    // ── forged, replayed and swapped sign-ins ─────────────────────────────────────

    [When("^someone signs in with (.*)$")]
    public async Task WhenSomeoneSignsIn(string what)
    {
        _person = "someone";
        var carol = Authenticator("carol");
        var carolsPasskey = carol.Credentials[^1];
        await OpenSignInPageAsync(_person);
        switch (what)
        {
            case "carol's sign-in's state altered":
                _last = await SignInWithPasskeyAsync(_person, "carol", between: () => Alter(_person, SignInCookie));
                break;
            case "carol's sign-in's state and answer, after she used them":
            {
                await OpenSignInPageAsync("carol");
                var form = Form();
                var options = await PostAsync("carol", PasskeyEndpoints.SignInOptionsPath, []);
                var state = _browsers["carol"].GetCookies(Origin)[SignInCookie]!.Value;
                form[PasskeyPages.CredentialField] = carol.Get(options.Page);
                Assert.Equal(HttpStatusCode.Redirect, (await PostAsync("carol", PasskeyEndpoints.SignInPath, form)).Status);
                _passkeyBefore = await PasskeyRowAsync("carol");
                _browsers[_person].Add(Origin, new Cookie(SignInCookie, state) { Secure = true, HttpOnly = true });
                _last = await PostAsync(_person, PasskeyEndpoints.SignInPath, form);
                break;
            }
            case "the state of a join, as a sign-in's":
            {
                var options = await PostAsync(_person, PasskeyEndpoints.JoinOptionsPath, new() { ["code"] = await MakeAsync(false), ["name"] = "someone" });
                var join = _browsers[_person].GetCookies(Origin)[JoinCookie]!.Value;
                _browsers[_person].Add(Origin, new Cookie(SignInCookie, join) { Secure = true, HttpOnly = true });
                // The join's challenge, answered by carol's passkey: the state opens as nothing but a join's.
                var challenge = JsonNode.Parse(options.Page)!["challenge"]!.GetValue<string>();
                var form = Form();
                form[PasskeyPages.CredentialField] = carol.Get(new JsonObject { ["rpId"] = "localhost", ["challenge"] = challenge }.ToJsonString());
                _last = await PostAsync(_person, PasskeyEndpoints.SignInPath, form);
                break;
            }
            case "a state that is more than 5 minutes old":
                _last = await SignInWithPasskeyAsync(_person, "carol", between: () => _time.Shift = TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1)));
                break;
            case "no state":
                _last = await SignInWithPasskeyAsync(_person, "carol", between: () => _browsers[_person].GetCookies(Origin)[SignInCookie]!.Expired = true);
                break;
            case "an answer from another origin":
                carol.Origin = "https://registry.example";
                _last = await SignInWithPasskeyAsync(_person, "carol");
                break;
            case "an answer for another RP ID":
                carol.RpId = "registry.example";
                _last = await SignInWithPasskeyAsync(_person, "carol");
                break;
            case "an answer from a page in another site's frame":
                carol.CrossOrigin = true;
                _last = await SignInWithPasskeyAsync(_person, "carol");
                break;
            case "an answer without user verification":
                carol.VerifiesUser = false;
                _last = await SignInWithPasskeyAsync(_person, "carol");
                break;
            case "an answer signed by another key":
                carolsPasskey.Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
                _last = await SignInWithPasskeyAsync(_person, "carol");
                break;
            case "an answer whose counter went back":
            {
                // An authenticator that counts: carol signs in twice, then a copy of her passkey answers with a count the registry has passed.
                carol.Counts = true;
                for (var i = 0; i < 2; i++)
                {
                    await OpenSignInPageAsync("carol");
                    Assert.Equal(HttpStatusCode.Redirect, (await SignInWithPasskeyAsync("carol", "carol")).Status);
                }

                _passkeyBefore = await PasskeyRowAsync("carol");
                carolsPasskey.Counter = 0;
                _last = await SignInWithPasskeyAsync(_person, "carol");
                break;
            }
            case "an answer with its signature altered":
                _last = await SignInWithPasskeyAsync(_person, "carol", answer: options => AlterField(carol.Get(options), "signature"));
                break;
            case "carol's passkey and dave's user handle":
                carolsPasskey.UserHandle = Authenticator("dave").Credentials[^1].UserHandle;
                _last = await SignInWithPasskeyAsync(_person, "carol");
                break;
            case "a user handle nobody has":
                carolsPasskey.UserHandle = Encoding.UTF8.GetBytes(PasskeyHandle.Of(Guid.NewGuid(), ProofTags.None));
                _last = await SignInWithPasskeyAsync(_person, "carol");
                break;
            case "an answer that is not JSON":
                _last = await SignInWithPasskeyAsync(_person, "carol", answer: _ => "{\"id\":");
                break;
            default:
                throw new ArgumentException(what);
        }
    }

    [Then("the page says {string}, and nobody is signed in")]
    public void ThenNobodySignedIn(string says)
    {
        Assert.Null(_last.Location);
        Assert.Contains(says, _last.Page);
        Assert.False(IsSignedIn(_person));
        Assert.Null(_browsers[_person].GetCookies(Origin)[SignInCookie]);
    }

    [Then("carol's passkey is as it was")]
    public async Task ThenPasskeyAsItWas() => Assert.Equal(_passkeyBefore, await PasskeyRowAsync("carol"));

    // ── forged, replayed and swapped joins ────────────────────────────────────────

    [When("^\"(.*)\" joins with it, with (.*)$")]
    public async Task WhenJoinsWith(string person, string what)
    {
        _person = person;
        var authenticator = Authenticator(person);
        Action? between = null;
        switch (what)
        {
            case "the join's state altered":
                between = () => Alter(person, JoinCookie);
                break;
            case "the state of a sign-in, as a join's":
            {
                // A sign-in's state, sealed by the same registry, in place of the join's.
                Assert.Equal(HttpStatusCode.OK, (await PostAsync(person + " elsewhere", PasskeyEndpoints.SignInOptionsPath, [])).Status);
                var signIn = _browsers[person + " elsewhere"].GetCookies(Origin)[SignInCookie]!.Value;
                between = () => _browsers[person].Add(Origin, new Cookie(JoinCookie, signIn) { Secure = true, HttpOnly = true });
                break;
            }
            case "a state that is more than 5 minutes old":
                between = () => _time.Shift = TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1));
                break;
            case "an answer from another origin":
                authenticator.Origin = "https://registry.example";
                break;
            case "an answer for another RP ID":
                authenticator.RpId = "registry.example";
                break;
            case "an answer without user verification":
                authenticator.VerifiesUser = false;
                break;
            case "carol's passkey id":
                _reuse = Authenticator("carol").Credentials[^1];
                break;
            default:
                throw new ArgumentException(what);
        }

        _last = await JoinWithPasskeyAsync(person, person, person, _code, between: between);
    }

    [Then("the page says {string}, and {string} is not signed in")]
    public void ThenPageSaysNotSignedIn(string says, string person)
    {
        Assert.Null(_last.Location);
        Assert.Contains(says, _last.Page);
        Assert.False(IsSignedIn(person));
    }

    [Then("the registry has 1 account and 1 passkey, and the invite can still be used")]
    public async Task ThenOneAndStillUsable()
    {
        await ThenAccounts(1);
        Assert.Equal("1", (await scenario.QueryAsync("""SELECT count(*) FROM "Passkeys" """))[0][0]);
        await ThenStillUsable();
    }

    [When("{string} joins with it, and sends the same state and answer again in another browser")]
    public async Task WhenJoinsAndReplays(string person)
    {
        string? state = null;
        Dictionary<string, string>? answered = null;
        _last = await JoinWithPasskeyAsync(person, person, person, _code, between: () => state = _browsers[person].GetCookies(Origin)[JoinCookie]!.Value,
            answered: form => answered = form);
        Assert.Equal(Done, _last.Location);

        _person = "someone";
        _browsers[_person] = new CookieContainer();
        _browsers[_person].Add(Origin, new Cookie(JoinCookie, state!) { Secure = true, HttpOnly = true });
        _last = await PostAsync(_person, PasskeyEndpoints.JoinPath, answered!);
    }

    [Then("the second is told that the invite was already used, and is not signed in")]
    public void ThenToldUsed()
    {
        Assert.Equal(HttpStatusCode.BadRequest, _last.Status);
        Assert.Contains("This invite was already used.", _last.Page);
        Assert.False(IsSignedIn(_person));
    }

    [When("{string} tries to join with it and a passkey")]
    public async Task WhenTriesToJoin(string person)
    {
        _person = person;
        _before = await scenario.TableRowCountsAsync();
        _last = await JoinWithPasskeyAsync(person, person, person, _code);
    }

    [Then("she is told {string}")]
    public void ThenSheIsTold(string says)
    {
        Assert.Equal(HttpStatusCode.BadRequest, _last.Status);
        Assert.Contains(says, _last.Page);
    }

    [When("someone asks for the options of a join with a code that is not an invite's")]
    public async Task WhenAsksForOptions()
    {
        _person = "someone";
        _last = await PostAsync(_person, PasskeyEndpoints.JoinOptionsPath, new() { ["code"] = "not-an-invite", ["name"] = "someone" });
    }

    [Then("they are refused with {string}")]
    public void ThenRefusedWith(string refusal)
    {
        Assert.Equal(HttpStatusCode.BadRequest, _last.Status);
        Assert.Equal(refusal, JsonNode.Parse(_last.Page)!["refusal"]!.GetValue<string>());
        Assert.Null(_browsers[_person].GetCookies(Origin)[JoinCookie]);
    }

    // ── names ─────────────────────────────────────────────────────────────────────

    [When("{string} opens the invite and calls himself {string}")]
    public async Task WhenCallsHimself(string person, string name)
    {
        _person = person;
        _login = name;
        _last = await PostAsync(person, JoinPageEndpoints.Path, new() { ["code"] = _code, ["provider"] = "passkey", ["returnUrl"] = "" });
        var form = Form();
        form[PasskeyPages.NameField] = name;
        _last = await PostAsync(person, PasskeyEndpoints.NamePath, form);
    }

    [Then("the page says {string}, beside the name")]
    public void ThenBesideTheName(string says)
    {
        Assert.Equal(HttpStatusCode.BadRequest, _last.Status);
        Assert.Contains(says, _last.Page);
        Assert.Contains($"value=\"{BrowserPage.H(_login)}\"", _last.Page);
        Assert.Contains("aria-invalid=\"true\"", _last.Page);
        Assert.DoesNotContain(PasskeyEndpoints.JoinOptionsPath, _last.Page);
    }

    // ── a registry without passkeys ───────────────────────────────────────────────

    [Then("every passkey address answers 404")]
    public async Task ThenEveryAddressIs404()
    {
        foreach (var path in new[] { PasskeyEndpoints.SignInOptionsPath, PasskeyEndpoints.SignInPath, PasskeyEndpoints.NamePath, PasskeyEndpoints.JoinOptionsPath, PasskeyEndpoints.JoinPath })
            Assert.Equal(HttpStatusCode.NotFound, (await PostAsync("someone", path, new() { ["code"] = new string('A', 26), ["name"] = "someone" })).Status);
    }

    [Then("the sign-in page has no passkey button")]
    public async Task ThenNoPasskeyButton()
    {
        var page = (await GetAsync("someone", "/login")).Page;
        Assert.Contains("Continue with GitHub", page);
        Assert.DoesNotContain("passkey", page, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("value=\"passkey\"", (await GetAsync("someone", JoinPageEndpoints.Path)).Page);
    }

    // ── what is never written down ────────────────────────────────────────────────

    [When("{string} joins with it with a passkey, signs in with it in a new browser, and someone forges an answer")]
    public async Task WhenJoinsSignsInAndForges(string person)
    {
        _login = person;
        Assert.Equal(Done, (await JoinWithPasskeyAsync(person, person, person, _code)).Location);
        var browser = person + " 2";
        await OpenSignInPageAsync(browser);
        Assert.Equal(Done, (await SignInWithPasskeyAsync(browser, person)).Location);
        await OpenSignInPageAsync("someone");
        Authenticator(person).Credentials[^1].Key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        Assert.Contains("could not be checked", (await SignInWithPasskeyAsync("someone", person)).Page);
        await OpenSignInPageAsync("someone");
        Authenticator(person).Credentials[^1].UserHandle = RandomNumberGenerator.GetBytes(32);
        Assert.Contains("does not know", (await SignInWithPasskeyAsync("someone", person)).Page);
    }

    [Then("no address, log line, console line or exported telemetry has the invite's code, the name, a credential id, a public key or a challenge")]
    public async Task ThenNothingIsWrittenDown()
    {
        var marker = "marker" + Guid.NewGuid().ToString("N");
        await GetAsync("someone", "/" + marker);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_telemetry!.CountHolding(Encoding.UTF8.GetBytes(marker)) == 0 && DateTime.UtcNow < deadline)
        {
            CollectedTelemetry.Flush(scenario.Factory.Services);
            await Task.Delay(50);
        }

        Assert.True(_telemetry.CountHolding("PasskeyService.FinishJoin"u8) > 0, "The join's span was not exported.");
        Assert.True(_telemetry.CountHolding("PasskeyService.FinishSignIn"u8) > 0, "The sign-in's span was not exported.");
        var credential = Authenticator(_login).Credentials[^1];
        var secrets = new List<string> { _code, _login, _login.ToLowerInvariant(), credential.IdText, Convert.ToBase64String(credential.Id), Convert.ToHexString(credential.Id) };
        secrets.AddRange(_sentOptions.Select(options => JsonNode.Parse(options)!["challenge"]!.GetValue<string>()));
        // The account's recovery codes, as shown and as typed.
        secrets.AddRange(_recoveryCodes[_login]);
        secrets.AddRange(_recoveryCodes[_login].Select(code => code.Replace("-", "")));
        var publicKey = credential.Key.ExportParameters(false).Q.X!;
        secrets.Add(Base64Url.EncodeToString(publicKey));
        secrets.Add(Convert.ToBase64String(publicKey));

        Assert.NotEmpty(CapturedConsole.Lines);
        Assert.NotEmpty(_addresses);
        foreach (var secret in secrets)
        {
            Assert.Equal(0, _telemetry.CountHolding(Encoding.UTF8.GetBytes(secret)));
            Assert.DoesNotContain(scenario.Factory.Logs.Entries, entry => entry.Message.Contains(secret, StringComparison.OrdinalIgnoreCase)
                || entry.Exception?.ToString().Contains(secret, StringComparison.OrdinalIgnoreCase) == true);
            Assert.DoesNotContain(CapturedConsole.Lines, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(_addresses, address => address.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }

    // ── ceremonies, as pages.js runs them ─────────────────────────────────────────

    private SoftwareAuthenticator.Credential? _reuse;

    private SoftwareAuthenticator Authenticator(string person) =>
        _authenticators.TryGetValue(person, out var known) ? known : _authenticators[person] = new SoftwareAuthenticator();

    // From the join page's button to the end: the invite, the name, then the passkey. Stops at the first page that is not the next step.
    private async Task<Answer> JoinWithPasskeyAsync(
        string browser, string person, string name, string code, string returnUrl = "", RegistryFactory? begin = null, RegistryFactory? finish = null,
        Action? between = null, Action<Dictionary<string, string>>? answered = null)
    {
        _last = await PostAsync(browser, JoinPageEndpoints.Path, new() { ["code"] = code, ["provider"] = "passkey", ["returnUrl"] = returnUrl }, begin);
        if (_last.Status != HttpStatusCode.OK)
            return _last;
        var form = Form();
        form[PasskeyPages.NameField] = name;
        _last = await PostAsync(browser, PasskeyEndpoints.NamePath, form, begin);
        if (_last.Status != HttpStatusCode.OK || !_last.Page.Contains("data-passkey=\"create\"", StringComparison.Ordinal))
            return _last;

        form = Form();
        var options = await PostAsync(browser, PasskeyEndpoints.JoinOptionsPath, form, begin);
        Assert.Equal(HttpStatusCode.OK, options.Status);
        _sentOptions.Add(options.Page);
        between?.Invoke();
        form[PasskeyPages.CredentialField] = Authenticator(person).Create(options.Page, _reuse);
        answered?.Invoke(new Dictionary<string, string>(form));
        return PastTheCodes(person, await PostAsync(browser, PasskeyEndpoints.JoinPath, form, finish));
    }

    // The page with the account's recovery codes, as a person who saves them sees it: the codes are kept, and its Continue link is where the
    // browser goes next, as a redirect would have sent it. Any other answer is as it was.
    private Answer PastTheCodes(string person, Answer answer)
    {
        if (answer.Status != HttpStatusCode.OK || !answer.Page.Contains(CodesHeading, StringComparison.Ordinal))
            return answer;
        _recoveryCodes[person] = CodesOn(answer.Page);
        Assert.Equal(8, _recoveryCodes[person].Count);
        return answer with { Status = HttpStatusCode.Redirect, Location = WebUtility.HtmlDecode(ContinueLink().Match(answer.Page).Groups[1].Value) };
    }

    private static List<string> CodesOn(string page) =>
        [.. WebUtility.HtmlDecode(CodesArea().Match(page).Groups[1].Value).Split('\n', StringSplitOptions.RemoveEmptyEntries)];

    private async Task OpenSignInPageAsync(string browser) => _last = await GetAsync(browser, "/login");

    // The sign-in page's passkey button, on the page the browser is at.
    private async Task<Answer> SignInWithPasskeyAsync(
        string browser, string person, RegistryFactory? begin = null, RegistryFactory? finish = null, Action? between = null, Func<string, string>? answer = null)
    {
        Assert.Contains("data-passkey=\"get\"", _last.Page);
        var form = Form();
        var options = await PostAsync(browser, PasskeyEndpoints.SignInOptionsPath, [], begin);
        Assert.Equal(HttpStatusCode.OK, options.Status);
        _sentOptions.Add(options.Page);
        between?.Invoke();
        form[PasskeyPages.CredentialField] = answer?.Invoke(options.Page) ?? Authenticator(person).Get(options.Page);
        return await PostAsync(browser, PasskeyEndpoints.SignInPath, form, finish);
    }

    // Follows the registry's own redirects, as a browser does, until one leaves it.
    private async Task<Answer> FollowAsync(string browser, Answer answer)
    {
        while (answer.Location is { } next && next.StartsWith('/'))
            answer = await GetAsync(browser, next);
        return answer;
    }

    private async Task AssertCodeAsync(string browser, string login, Answer answer)
    {
        Assert.StartsWith(CliRedirect + "?", answer.Location);
        var query = QueryHelpers.ParseQuery(new Uri(answer.Location!).Query);
        Assert.Equal("waiting", query["state"].ToString());
        Assert.NotEmpty(query["code"].ToString());
        Assert.True(IsSignedIn(browser));
        Assert.Contains($"as <strong>{login}</strong>", (await GetAsync(browser, Done)).Page);
    }

    // Flips one character in the middle of a cookie's value, as someone who edits it would.
    private void Alter(string browser, string cookie)
    {
        var value = _browsers[browser].GetCookies(Origin)[cookie]!.Value;
        var middle = value.Length / 2;
        _browsers[browser].Add(Origin, new Cookie(cookie, value[..middle] + (value[middle] == 'A' ? 'B' : 'A') + value[(middle + 1)..]) { Secure = true, HttpOnly = true });
    }

    private static string AlterField(string answerJson, string field)
    {
        var answer = JsonNode.Parse(answerJson)!;
        var bytes = Base64Url.DecodeFromChars(answer["response"]![field]!.GetValue<string>());
        bytes[^1] ^= 0x01;
        answer["response"]![field] = Base64Url.EncodeToString(bytes);
        return answer.ToJsonString();
    }

    private async Task<string> PasskeyRowAsync(string login) => string.Join('|', Assert.Single(await scenario.QueryAsync($"""
        SELECT p."SignCount", p."LastUsedAt", p."IsBackedUp" FROM "Passkeys" p JOIN "Users" u ON u."Id" = p."UserId" WHERE u."Login" = '{login}'
        """)));

    /// <summary>The time the registry sees, moved on by <see cref="Shift"/>, so a ceremony's state can grow old without waiting.</summary>
    private sealed class ShiftedTime : TimeProvider
    {
        public TimeSpan Shift { get; set; }

        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Shift;
    }

    [GeneratedRegex("""<textarea id="codes"[^>]*>([^<]*)</textarea>""")]
    private static partial Regex CodesArea();

    [GeneratedRegex("""<a class="provider" href="([^"]*)">I have saved them""")]
    private static partial Regex ContinueLink();
}
