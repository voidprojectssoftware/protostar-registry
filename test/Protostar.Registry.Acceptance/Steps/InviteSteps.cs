using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Invites.feature: who gets an account on a registry that needs an invite, and what an invite's code touches.</summary>
[Binding]
[Scope(Feature = "A registry that needs an invite makes an account only for someone who has one")]
public sealed partial class InviteSteps(RegistryScenario scenario) : IAsyncDisposable
{
    private const string CliRedirect = "http://127.0.0.1:43117/callback";
    private const string CookieName = ".AspNetCore.Cookies";
    private const string Done = "/join/done";

    private static readonly Uri Origin = new("https://localhost");

    private readonly ServedGitHub _gitHub = new();
    private readonly Dictionary<string, CookieContainer> _browsers = [];
    private readonly List<string> _addresses = [];

    private readonly Dictionary<string, string> _settings = new() { ["Logging:LogLevel:Protostar"] = "Information" };
    private RecordingOtlpEndpoint? _telemetry;
    private string _before = "";
    private string _code = "";
    private string _codeWithoutKey = "";
    private string _person = "";
    private string _state = "";
    private Answer _last = null!;
    private List<Answer> _answers = [];
    private CommandRun _command = null!;

    /// <summary>What a browser was answered, with the page's text.</summary>
    private sealed record Answer(HttpStatusCode Status, string? Location, string Page);

    // ── the registry ──────────────────────────────────────────────────────────────

    [Given("^a registry (that needs an invite|that needs an invite, on two instances|with a sign-in key that needs an invite, on two instances)$")]
    public Task GivenARegistry(string what)
    {
        _settings["GitHub:Registration"] = "invite";
        if (what.StartsWith("with a sign-in key", StringComparison.Ordinal))
            AddKey();
        return StartAsync(second: what.EndsWith("two instances", StringComparison.Ordinal));
    }

    [Given("a registry that anyone can join")]
    public Task GivenAnOpenRegistry() => StartAsync(second: false);

    [When("the registry is restarted, needing an invite")]
    public async Task WhenRestarted()
    {
        await scenario.StopAsync();
        _settings["GitHub:Registration"] = "invite";
        await StartAsync(second: false);
    }

    [Given("^a registry (with|without) a sign-in key that logs everything, exports its telemetry and needs an invite$")]
    public async Task GivenARegistryThatTells(string with)
    {
        CapturedConsole.Install();
        _telemetry = new RecordingOtlpEndpoint();
        await _telemetry.StartAsync(answers: true);
        if (with == "with")
            AddKey();
        _settings["GitHub:Registration"] = "invite";
        _settings["Logging:LogLevel:Default"] = "Trace";
        // OpenIddict (#337) and EF's commands (#344) ship at Warning; everything means their lines too, as an operator could set them.
        _settings["Logging:LogLevel:OpenIddict.Server"] = "Trace";
        _settings["Logging:LogLevel:OpenIddict.Validation"] = "Trace";
        _settings["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Trace";
        _settings["OTEL_EXPORTER_OTLP_ENDPOINT"] = _telemetry.Url;
        _settings["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
        _settings["OTEL_BSP_SCHEDULE_DELAY"] = "100";
        _settings["OTEL_BLRP_SCHEDULE_DELAY"] = "100";
        await StartAsync(second: false);
    }

    private void AddKey() => _settings["SignIn:Key"] = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

    private async Task StartAsync(bool second)
    {
        void Services(IServiceCollection services)
        {
            _gitHub.AddTo(services);
            services.AddSingleton<TimeProvider>(_time);
            services.AddSingleton<ClientMetadataDocumentHandler>(new ServedClientMetadataDocuments());
        }

        await scenario.StartAsync(Services, _settings);
        if (second)
            scenario.StartSecondInstance(Services, _settings);
        // The registry keeps what claude.ai says about itself from the first request that names it, before anyone signs in. That is not
        // about the person, so it is there before they come.
        await GetAsync("nobody", ClaudeRequest());
        _before = await scenario.TableRowCountsAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_telemetry is not null)
            await _telemetry.DisposeAsync();
    }

    // ── someone who was not invited ───────────────────────────────────────────────

    [When("^\"(.*)\", who has no account, (.*)$")]
    public async Task WhenSomeoneSignsIn(string person, string how)
    {
        KnowOnGitHub(person);
        _person = person;
        switch (how)
        {
            case "signs in to the CLI":
                _last = await SignInFromAsync(person, CliRequest());
                break;
            case "is asked to sign in by claude.ai":
                _last = await SignInFromAsync(person, ClaudeRequest());
                break;
            case "cancels at GitHub, and tries again from the page":
                _state = StateOf(await GetAsync(person, CliRequest()));
                _last = await GetAsync(person, Callback(new() { ["error"] = "access_denied" }));
                _last = await SignInFromAsync(person, LinkTo("/login/challenge?provider=github&"));
                break;
            case "tries again in another browser from the page of a callback":
                _state = StateOf(await GetAsync("the first browser", CliRequest()));
                _last = await GetAsync(person, Callback(new() { ["code"] = person }));
                _last = await SignInFromAsync(person, LinkTo("/login/challenge?provider=github&"));
                break;
            case "opens the page of invites":
                _last = await SignInFromAsync(person, "/invites");
                break;
            case "starts the CLI's sign-in with a cookie from before accounts were made":
                UseCookieFromBefore(person);
                _last = await GetAsync(person, CliRequest());
                _browsers[person] = new CookieContainer();
                break;
            case "is asked to sign in by claude.ai with a cookie from before accounts were made":
                UseCookieFromBefore(person);
                _last = await GetAsync(person, ClaudeRequest());
                _browsers[person] = new CookieContainer();
                break;
            default:
                throw new ArgumentException(how);
        }
    }

    [Then("^(?:s?he) is told that the GitHub account \"(.*)\" has no account and that none was made$")]
    public void ThenToldNoAccount(string person)
    {
        Assert.Equal(HttpStatusCode.Forbidden, _last.Status);
        Assert.Contains("<h1>You need an invite</h1>", _last.Page);
        Assert.Contains($"The GitHub account <strong>{person}</strong> has no account on this registry.", _last.Page);
        Assert.Contains("No account was made, and nothing was stored.", _last.Page);
    }

    [Then("^(?:s?he) is told that the GitHub account \"(.*)\" has no account, and \"(.*)\"$")]
    public async Task ThenToldWhy(string person, string why)
    {
        Assert.Equal(HttpStatusCode.Forbidden, _last.Status);
        Assert.Contains($"The GitHub account <strong>{person}</strong> has no account on this registry.", _last.Page);
        Assert.Contains(why, _last.Page);
        Assert.False(IsSignedIn(person));
        await ThenAccounts(0);
    }

    [Then("the registry holds what it held before, and her browser is not signed in")]
    public async Task ThenNothingIsStored()
    {
        Assert.Equal(_before, await scenario.TableRowCountsAsync());
        Assert.False(IsSignedIn(_person));
    }

    [When("{string} signs in in {int} browsers at once")]
    public async Task WhenSignsInAtOnce(string person, int browsers)
    {
        KnowOnGitHub(person);
        await AtOnceAsync(Enumerable.Range(0, browsers).Select(i => ($"{person} {i}", person)), browser => GetAsync(browser, CliRequest(), InstanceOf(browser)));
    }

    [Then("none of them is signed in")]
    public void ThenNoneIsSignedIn() => Assert.All(_answers, answer => Assert.Equal(HttpStatusCode.Forbidden, answer.Status));

    [Then("^the registry has (\\d+) accounts?$")]
    public async Task ThenAccounts(int count) =>
        Assert.Equal(count.ToString(), (await scenario.QueryAsync("""SELECT count(*) FROM "Users" """))[0][0]);

    // ── someone with an account ───────────────────────────────────────────────────

    [Given("{string} has joined it")]
    public async Task GivenJoinedOpen(string person)
    {
        KnowOnGitHub(person);
        await AssertSentACodeAsync(person, await SignInFromAsync(person, CliRequest()));
    }

    [Given("{string} has joined")]
    public Task GivenJoined(string person) => JoinWithNewInviteAsync(person, false);

    [Given("{string} has joined as an administrator")]
    public Task GivenJoinedAsAdministrator(string person) => JoinWithNewInviteAsync(person, true);

    private async Task JoinWithNewInviteAsync(string person, bool administrator)
    {
        KnowOnGitHub(person);
        Assert.Equal(Done, (await JoinAsync(person, await MakeAsync(administrator))).Location);
    }

    [Then("{string} signs in to the CLI, in a new browser and with her cookie from before")]
    public async Task ThenStillSignsIn(string person)
    {
        await AssertSentACodeAsync(person, await GetAsync(person, CliRequest()));
        UseCookieFromBefore(person);
        await AssertSentACodeAsync(person, await GetAsync(person, CliRequest()));
        _browsers.Remove(person);
        await AssertSentACodeAsync(person, await SignInFromAsync(person, CliRequest()));
    }

    [When("{string} signs in with an invite")]
    public async Task WhenSignsInWithAnInvite(string person)
    {
        await GivenAnInvite("an invite");
        _last = await JoinAsync(person, _code);
        Assert.Equal(Done, _last.Location);
        Assert.Contains($"as <strong>{person}</strong>", (await GetAsync(person, Done)).Page);
    }

    // ── invites ───────────────────────────────────────────────────────────────────

    [Given("^(an invite|an invite for an administrator)$")]
    public async Task GivenAnInvite(string what) => _code = await MakeAsync(what != "an invite");

    [Given("an invite the operator made without the sign-in key")]
    public async Task GivenAnInviteWithoutTheKey()
    {
        await using var scope = scenario.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<Api.Infrastructure.RegistryDbContext>();
        var (invite, code) = Invite.ByOperator(false, DateTimeOffset.UtcNow, ProofTags.None);
        db.Invites.Add(invite);
        await db.SaveChangesAsync();
        _codeWithoutKey = code.Value;
    }

    [Given("^an invite (that was used|that was revoked|that has expired|nobody made)$")]
    public async Task GivenAnInviteThatDoesNotWork(string what)
    {
        if (what == "nobody made")
        {
            _code = new string('A', 26);
            return;
        }

        if (what == "that was revoked")
            await GivenJoinedAsAdministrator("ada");
        await GivenAnInvite("an invite");
        if (what == "that was used")
        {
            KnowOnGitHub("carol");
            Assert.Equal(Done, (await JoinAsync("carol", _code)).Location);
        }
        else
        {
            await WhenItStopsWorking(what == "that was revoked" ? "is revoked" : "expires");
        }
    }

    [When("^it (is revoked|expires)$")]
    public Task WhenItStopsWorking(string how) => scenario.ExecuteAsync(how == "expires"
        ? $"""UPDATE "Invites" SET "ExpiresAt" = now() - interval '1 second' WHERE "Hash" = '{HashOf(_code)}'"""
        : $"""UPDATE "Invites" SET "RevokedAt" = now() WHERE "Hash" = '{HashOf(_code)}'""");

    [When("{string} signs in to the CLI, is told that he needs an invite, and pastes it there")]
    public async Task WhenPastesIt(string person)
    {
        KnowOnGitHub(person);
        _last = await SignInFromAsync(person, CliRequest());
        ThenToldNoAccount(person);
        _last = await GetAsync(person, LinkTo("/join?returnUrl="));
        _last = await GiveAsync(person, Form(), $"{Origin}join#{_code.ToLowerInvariant()}");
        _last = await FromGitHubAsync(person, _last);
    }

    [Then("the CLI is sent a code for the request it was waiting with")]
    public Task ThenTheCliIsSentACode() => AssertSentACodeAsync("bob", _last);

    [Then("the invite was used by {string}, who is not an administrator")]
    public async Task ThenUsedBy(string person) => Assert.Equal([person, "False"], Assert.Single(await scenario.QueryAsync(
        $"""SELECT u."Login", u."IsAdministrator" FROM "Invites" i JOIN "Users" u ON u."Id" = i."UsedById" WHERE i."UsedAt" IS NOT NULL AND i."Hash" = '{HashOf(_code)}'""")));

    [Then("the invite can still be used")]
    public async Task ThenStillUsable() => Assert.Equal("1", (await scenario.QueryAsync(
        $"""SELECT count(*) FROM "Invites" WHERE "Hash" = '{HashOf(_code)}' AND "UsedAt" IS NULL AND "UsedById" IS NULL AND "RevokedAt" IS NULL"""))[0][0]);

    [When("{int} people sign in with it at once")]
    public async Task WhenPeopleSignIn(int count)
    {
        var people = Enumerable.Range(0, count).Select(i => $"person-{i}").ToList();
        people.ForEach(KnowOnGitHub);
        await AtOnceAsync(people.Select(person => (person, person)), browser => GiveAsync(browser, [], _code, InstanceOf(browser)), holdTheInviteFor: count);
    }

    [When("{string} signs in with it in {int} browsers at once")]
    public async Task WhenSignsInWithItAtOnce(string person, int browsers)
    {
        KnowOnGitHub(person);
        await AtOnceAsync(Enumerable.Range(0, browsers).Select(i => ($"{person} {i}", person)), browser => GiveAsync(browser, [], _code, InstanceOf(browser)));
    }

    [Then("one of them is signed in, and the others are told that it was already used")]
    public void ThenOneIsSignedIn()
    {
        Assert.Single(_answers, answer => answer is { Status: HttpStatusCode.Redirect, Location: Done });
        Assert.All(_answers.Where(answer => answer.Location is null), answer =>
        {
            Assert.Equal(HttpStatusCode.Forbidden, answer.Status);
            Assert.Contains("This invite was already used.", answer.Page);
        });
    }

    [Then("every one of them is signed in")]
    public void ThenAllAreSignedIn() => Assert.All(_answers, answer => Assert.Equal((HttpStatusCode.Redirect, Done), (answer.Status, answer.Location)));

    [Then("the registry has 1 account, which the invite says used it")]
    public async Task ThenOneAccountUsedIt()
    {
        await ThenAccounts(1);
        Assert.Equal(["1"], Assert.Single(await scenario.QueryAsync(
            """SELECT count(*) FROM "Invites" i JOIN "Users" u ON u."Id" = i."UsedById" WHERE i."UsedAt" IS NOT NULL AND u."IsAdministrator" = i."ForAdministrator" """)));
        // A race that was lost is not a fault, so nothing about it is logged as one.
        Assert.DoesNotContain(scenario.Factory.Logs.Entries.Concat(scenario.SecondFactory.Logs.Entries), entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }

    [When("{string} opens the join page and gives it")]
    public async Task WhenGivesIt(string person)
    {
        KnowOnGitHub(person);
        _last = await GetAsync(person, "/join");
        Assert.Equal(HttpStatusCode.OK, _last.Status);
        _last = await GiveAsync(person, Form(), _code);
    }

    [Then("the page says {string}, beside what he gave")]
    public void ThenThePageSays(string why)
    {
        Assert.Equal(HttpStatusCode.BadRequest, _last.Status);
        Assert.Contains(why, _last.Page);
        Assert.Contains($"value=\"{_code}\"", _last.Page);
        Assert.Contains("aria-invalid=\"true\"", _last.Page);
    }

    [Given("{string} has given it and is at GitHub")]
    public async Task GivenAtGitHub(string person)
    {
        KnowOnGitHub(person);
        _person = person;
        _state = StateOf(await GiveAsync(person, [], _code));
    }

    [When("{string} comes back from GitHub")]
    public async Task WhenComesBack(string person) => _last = await GetAsync(person, Callback(new() { ["code"] = person }));

    [When("he presses Cancel at GitHub, and tries again from the page")]
    public async Task WhenCancelsAndTriesAgain()
    {
        _last = await GetAsync(_person, Callback(new() { ["error"] = "access_denied" }));
        Assert.Contains("<h1>Sign-in cancelled</h1>", _last.Page);
        Assert.DoesNotMatch($"(href|action)=\"[^\"]*{_code}", _last.Page);
        var form = Form();
        form["provider"] = Assert.Single(ProviderButton().Matches(_last.Page)).Groups[1].Value;
        _last = await FromGitHubAsync(_person, await SendAsync(_person, new HttpRequestMessage(HttpMethod.Post, FormAction()) { Content = new FormUrlEncodedContent(form) }));
    }

    [Then("he is signed in")]
    public void ThenIsSignedIn()
    {
        Assert.Equal((HttpStatusCode.Redirect, Done), (_last.Status, _last.Location));
        Assert.True(IsSignedIn(_person));
    }

    [When("someone who read the callback's address in a log opens it")]
    public async Task WhenSomeoneElseOpensTheCallback() => _last = await GetAsync("a stranger", Callback(new() { ["code"] = "whatever" }));

    [Then("the page they are shown has no invite in it, and asks for one")]
    public async Task ThenThePageHasNoInvite()
    {
        Assert.Contains("<h1>This sign-in cannot be finished</h1>", _last.Page);
        Assert.DoesNotContain(_code, _last.Page);
        var join = await GetAsync("a stranger", LinkTo("/join?returnUrl="));
        Assert.DoesNotContain(_code, join.Page);
        Assert.Contains("name=\"code\" value=\"\"", join.Page);
    }

    // ── what the code touches ─────────────────────────────────────────────────────

    [When("{string} joins with it from the join page")]
    public async Task WhenJoinsFromThePage(string person)
    {
        await WhenGivesIt(person);
        _state = StateOf(_last);
        _last = await GetAsync(person, Callback(new() { ["code"] = person }));
        Assert.Equal(Done, _last.Location);
        // Too late for this invite, so the refusal is logged as well.
        KnowOnGitHub("dave");
        Assert.Equal(HttpStatusCode.BadRequest, (await GiveAsync("dave", [], _code)).Status);
    }

    [Then("no address, log line, console line, exported telemetry, cookie or table has the code")]
    public async Task ThenTheCodeIsNowhere()
    {
        var marker = "marker" + Guid.NewGuid().ToString("N");
        await GetAsync("bob", "/" + marker);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_telemetry!.CountHolding(Encoding.UTF8.GetBytes(marker)) == 0 && DateTime.UtcNow < deadline)
        {
            CollectedTelemetry.Flush(scenario.Factory.Services);
            await Task.Delay(50);
        }

        Assert.True(_telemetry.CountHolding("InviteService.Check"u8) > 0, "The check's span was not exported.");
        Assert.True(_telemetry.CountHolding("AccountService.SignInWithGitHub"u8) > 0, "The sign-in's span was not exported.");
        Assert.Equal(0, _telemetry.CountHolding(Encoding.UTF8.GetBytes(_code)));
        Assert.DoesNotContain(scenario.Factory.Logs.Entries, entry => entry.Message.Contains(_code) || entry.Exception?.ToString().Contains(_code) == true);
        Assert.NotEmpty(CapturedConsole.Lines);
        Assert.DoesNotContain(CapturedConsole.Lines, line => line.Contains(_code));
        Assert.NotEmpty(_addresses);
        Assert.DoesNotContain(_addresses, address => address.Contains(_code, StringComparison.OrdinalIgnoreCase));

        var ticket = Tickets().Unprotect(_browsers["bob"].GetCookies(Origin)[CookieName]!.Value)!;
        Assert.DoesNotContain(ticket.Properties.Items, item => item.Value?.Contains(_code) == true || item.Key is "invite" or "return_url");
        Assert.DoesNotContain(ticket.Principal.Claims, claim => claim.Value.Contains(_code));
        Assert.DoesNotContain(await scenario.QueryAsync("""SELECT i::text FROM "Invites" i UNION ALL SELECT u::text FROM "Users" u"""), row => row[0]!.Contains(_code));
    }

    // ── the page of invites ───────────────────────────────────────────────────────

    [When("{string} makes an invite on the page of invites")]
    public async Task WhenMakesAnInvite(string person)
    {
        _last = await GetAsync(person, "/invites");
        Assert.Equal(HttpStatusCode.OK, _last.Status);
        _last = await PostAsync(person, "/invites", new() { ["__RequestVerificationToken"] = Token() });
        Assert.Equal(HttpStatusCode.OK, _last.Status);
        _code = InviteLinkOn().Match(_last.Page).Groups[1].Value;
    }

    [Then("the page shows its link once, and lists it as not used")]
    public async Task ThenShownOnce()
    {
        Assert.NotEmpty(_code);
        await ThenStillUsable();
        var again = await GetAsync("ada", "/invites");
        Assert.DoesNotContain(_code, again.Page);
        Assert.Matches("(?s)Not used yet.*by <strong>ada</strong>.*Revoke</button>", again.Page);
    }

    [When("{string} joins with that link")]
    public async Task WhenJoinsWithThatLink(string person)
    {
        KnowOnGitHub(person);
        if (_command?.Output is { Length: > 0 } printed)
            _code = printed.Trim().Split('#')[1];
        Assert.Equal(Done, (await JoinAsync(person, _code)).Location);
    }

    [Then("the page of invites says that {string} joined with it")]
    public async Task ThenSaysWhoJoined(string person) => Assert.Contains($"<strong>{person}</strong> joined with it.", (await GetAsync("ada", "/invites")).Page);

    [When("{string} makes another invite and revokes it")]
    public async Task WhenRevokes(string person)
    {
        await WhenMakesAnInvite(person);
        var revoke = Assert.Single(RevokeAction().Matches(_last.Page)).Groups[1].Value;
        _last = await PostAsync(person, revoke, new() { ["__RequestVerificationToken"] = Token() });
        Assert.Equal("/invites?revoked=true", _last.Location);
        Assert.Contains("Revoked. Nobody can join with that invite.", (await GetAsync(person, _last.Location!)).Page);
    }

    [Then("nobody can join with it")]
    public async Task ThenNobodyCanJoin() => Assert.Contains("This invite was revoked.", (await GiveAsync("someone", [], _code)).Page);

    [Then("the page of invites, making one and revoking one are refused to {string}")]
    public async Task ThenRefusedTo(string person)
    {
        var id = (await scenario.QueryAsync($"""SELECT "Id" FROM "Invites" WHERE "Hash" = '{HashOf(_code)}'"""))[0][0];
        _before = await scenario.TableRowCountsAsync();
        _last = await GetAsync(person, "/invites");
        Assert.Equal(HttpStatusCode.Forbidden, _last.Status);
        // He has a token of his own sign-in, from a page he may see.
        _last = await GetAsync(person, "/connect/authorize" + ClaudeRequest()["/connect/authorize".Length..]);
        var token = Form()["__RequestVerificationToken"];
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(person, "/invites", new() { ["__RequestVerificationToken"] = token, ["administrator"] = "true" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await PostAsync(person, $"/invites/{id}/revoke", new() { ["__RequestVerificationToken"] = token })).Status);
        Assert.Equal(_before, await scenario.TableRowCountsAsync());
        await ThenStillUsable();
    }

    [Then("a form without the page's token, or with another browser's, does nothing for {string}")]
    public async Task ThenFormsNeedTheToken(string person)
    {
        var id = (await scenario.QueryAsync($"""SELECT "Id" FROM "Invites" WHERE "Hash" = '{HashOf(_code)}'"""))[0][0];
        // Another sign-in of the same person.
        _browsers["another browser"] = new CookieContainer();
        await FromGitHubAsync(person, await GetAsync("another browser", CliRequest()), "another browser");
        _last = await GetAsync("another browser", "/invites");
        _before = await scenario.TableRowCountsAsync();
        foreach (var form in new Dictionary<string, string>[] { [], new() { ["__RequestVerificationToken"] = Token() } })
        {
            Assert.Contains("<h1>Start again</h1>", (await PostAsync(person, "/invites", new(form))).Page);
            Assert.Contains("<h1>Start again</h1>", (await PostAsync(person, $"/invites/{id}/revoke", new(form))).Page);
        }

        Assert.Equal(_before, await scenario.TableRowCountsAsync());
    }

    // ── the commands ──────────────────────────────────────────────────────────────

    [Then("its log says how to make the first administrator's invite")]
    public void ThenTheLogSaysHow() =>
        Assert.Contains("`create-invite --admin`", Assert.Single(scenario.Factory.Logs.Entries, entry => entry.EventId.Name == "SignInOfferedByInvite").Message);

    [When("the operator runs {string}")]
    public async Task WhenTheOperatorRuns(string command) => _command = await scenario.RunCommandLineAsync(
        command.Split(' '), new Dictionary<string, string>
        {
            ["Logging:LogLevel:Default"] = "Trace",
            // EF's commands ship at Warning (#344); the SQL is what the code must stay out of.
            ["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Trace",
            ["Startup:Checks"] = "first-use",
        });

    [When("the operator runs {string} with {string} set to {string}")]
    public async Task WhenTheOperatorRunsWith(string command, string setting, string value) =>
        _command = await scenario.RunCommandLineAsync([command], new Dictionary<string, string> { [setting] = value });

    [When("the operator runs {string} with a collector")]
    public Task WhenTheOperatorRunsWithACollector(string command) => RunWithACollectorAsync(command, []);

    // The write itself fails, so the command crashes with whatever the database's exception says about it.
    [When("the operator runs {string} with a collector and the table {string} missing")]
    public async Task WhenTheTableIsMissing(string command, string table)
    {
        await scenario.QueryAsync($"""ALTER TABLE "{table}" RENAME TO "Gone" """);
        await RunWithACollectorAsync(command, new() { ["Database:Migrate"] = "off" });
    }

    private async Task RunWithACollectorAsync(string command, Dictionary<string, string> settings)
    {
        _telemetry = new RecordingOtlpEndpoint();
        await _telemetry.StartAsync(answers: true);
        settings["Logging:LogLevel:Default"] = "Trace";
        settings["Logging:LogLevel:OpenIddict.Server"] = "Trace";
        settings["Logging:LogLevel:OpenIddict.Validation"] = "Trace";
        settings["Logging:LogLevel:Microsoft.EntityFrameworkCore.Database.Command"] = "Trace";
        settings["OTEL_EXPORTER_OTLP_ENDPOINT"] = _telemetry.Url;
        settings["OTEL_EXPORTER_OTLP_PROTOCOL"] = "http/protobuf";
        _command = await scenario.RunCommandLineAsync(command.Split(' '), settings);
    }

    [Then("the collector has the command's trace {string} and its span {string}, and nowhere {string} or an invite's code")]
    public void ThenTheCollectorHas(string root, string span, string canary)
    {
        Assert.Equal(["logs", "metrics", "traces"], _telemetry!.Signals.Distinct());
        var received = _telemetry.ReceivedText;
        Assert.Contains(root, received);
        Assert.Contains(span, received);
        // The database's own spans and log lines are there, with the statement and without its values.
        Assert.Contains("db.query.text", received);
        Assert.DoesNotContain(canary, received, StringComparison.OrdinalIgnoreCase);
        // Any run of the code's alphabet as long as a code, so that this holds when the command printed none. A hash would match as well.
        Assert.Empty(Regex.Matches(received, "[0-9A-HJKMNP-TV-Z]{26,}").Select(match => match.Value));
        if (_command.Output is { Length: > 0 } printed)
            Assert.DoesNotContain(printed.Trim().Split('#')[^1], received);
    }

    [Then("the command crashed, which the collector has as {string}")]
    public void ThenItCrashed(string message)
    {
        Assert.True(_command.ExitCode is not (0 or 1), $"It exited {_command.ExitCode}: {_command.Error}");
        Assert.Empty(_command.Output);
        Assert.Contains(message, _telemetry!.ReceivedText);
        Assert.Contains("Npgsql.PostgresException", _telemetry.ReceivedText);
    }

    [When("the operator runs make-admin with the id of the second")]
    public async Task WhenTheOperatorNamesTheId() =>
        await WhenTheOperatorRuns($"make-admin {(await scenario.QueryAsync("""SELECT "Id" FROM "Users" WHERE "GitHubId" = '999' """))[0][0]}");

    [Then("^the command prints a link at \"(.*)\" to standard output, and nothing else there$")]
    public void ThenPrintsALink(string start)
    {
        Assert.True(_command.ExitCode == 0, _command.Error);
        Assert.Matches($"^{Regex.Escape(start)}[0-9A-Z]{{26}}\n$", _command.Output.ReplaceLineEndings("\n"));
    }

    [Then("^the command prints a code alone to standard output, and nothing else there$")]
    public void ThenPrintsACode()
    {
        Assert.True(_command.ExitCode == 0, _command.Error);
        Assert.Matches("^[0-9A-Z]{26}\n$", _command.Output.ReplaceLineEndings("\n"));
        Assert.Contains("open /join on the registry and paste it", _command.Error);
    }

    [Then("the code is not among what it says or logs")]
    public void ThenTheCodeIsNotSaid()
    {
        Assert.Contains("administrator's account", _command.Error);
        // At Trace, so the commands' SQL and its parameters' names are there.
        Assert.Contains("INSERT INTO", _command.Error);
        Assert.DoesNotContain(_command.Output.Trim().Split('#')[1], _command.Error);
    }

    [Then("the command exits {int}, saying {string}")]
    public void ThenExits(int code, string saying)
    {
        Assert.True(_command.ExitCode == code, $"It exited {_command.ExitCode}: {_command.Error}");
        Assert.Contains(saying, _command.Error);
        Assert.True(_command.Output.Length == 0, $"Output: {_command.Output}");
    }

    [Then("the registry has no invite")]
    public async Task ThenNoInvite() => Assert.Equal("0", (await scenario.QueryAsync("""SELECT count(*) FROM "Invites" """))[0][0]);

    [Then("{string} is an administrator")]
    public async Task ThenIsAnAdministrator(string person)
    {
        Assert.Equal([person], Assert.Single(await scenario.QueryAsync("""SELECT "Login" FROM "Users" WHERE "IsAdministrator" """)));
        Assert.Contains("<h1>Invites</h1>", (await GetAsync(person, "/invites")).Page);
    }

    [Given("someone else on GitHub took the name {string} and joined it")]
    public async Task GivenTheNameWasTaken(string name)
    {
        _gitHub.Set("the other", 999, name, name);
        _last = await FromGitHubAsync("the other", await GetAsync("the other", CliRequest()));
    }

    [Then("no account is an administrator")]
    public async Task ThenNoAdministrator() => Assert.Empty(await scenario.QueryAsync("""SELECT 1 FROM "Users" WHERE "IsAdministrator" """));

    [Then("only the second is an administrator")]
    public async Task ThenOnlyTheSecond() =>
        Assert.Equal(["999"], Assert.Single(await scenario.QueryAsync("""SELECT "GitHubId" FROM "Users" WHERE "IsAdministrator" """)));

    [Then("the second instance takes the first and not the second")]
    public async Task ThenTheSecondInstanceTakesOne()
    {
        KnowOnGitHub("bob");
        Assert.Contains("This is not an invite this registry made.", (await GiveAsync("bob", [], _codeWithoutKey, scenario.SecondFactory)).Page);
        var toGitHub = await GiveAsync("bob", [], _code, scenario.SecondFactory);
        // The callback goes to the first.
        Assert.Equal(Done, (await FromGitHubAsync("bob", toGitHub)).Location);
    }

    // ── helpers ───────────────────────────────────────────────────────────────────

    private void KnowOnGitHub(string person) => _gitHub.Set(person, 1000 + Math.Abs(person.Aggregate(7, (sum, c) => (sum * 31 + c) % 1_000_003)), person, person);

    private RegistryFactory InstanceOf(string browser) => browser[^1] % 2 == 0 ? scenario.Factory : scenario.SecondFactory;

    private async Task<string> MakeAsync(bool administrator)
    {
        await using var scope = scenario.Factory.Services.CreateAsyncScope();
        return (await scope.ServiceProvider.GetRequiredService<InviteService>().MakeForOperatorAsync(administrator, CancellationToken.None)).Code.Value;
    }

    private static string HashOf(string code) => Convert.ToHexString(SHA256.HashData(Encoding.ASCII.GetBytes(code)));

    // Everyone goes to GitHub first, then all of them come back at the same moment. Holding the invite's row until that many wait to write it
    // makes sure that each has read it as not used.
    private async Task AtOnceAsync(IEnumerable<(string Browser, string Person)> people, Func<string, Task<Answer>> begin, int holdTheInviteFor = 0)
    {
        var atGitHub = new List<(string Browser, string Person, string State)>();
        foreach (var (browser, person) in people)
            atGitHub.Add((browser, person, StateOf(await begin(browser))));

        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(scenario.Database));
        await connection.OpenAsync();
        await using var holding = await connection.BeginTransactionAsync();
        if (holdTheInviteFor > 0)
            await new NpgsqlCommand("""SELECT 1 FROM "Invites" FOR UPDATE""", connection, holding).ExecuteNonQueryAsync();

        var answers = Task.WhenAll(atGitHub.Select(one => Task.Run(() => GetAsync(one.Browser,
            QueryHelpers.AddQueryString("/signin-github", new Dictionary<string, string?> { ["code"] = one.Person, ["state"] = one.State }), InstanceOf(one.Browser)))));
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await WaitingAsync() < holdTheInviteFor)
        {
            Assert.True(DateTime.UtcNow < deadline, "Not everyone came to write the invite.");
            await Task.Delay(50);
        }

        await holding.CommitAsync();
        _answers = [.. await answers];

        async Task<int> WaitingAsync() => int.Parse((await scenario.QueryAsync(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"))[0][0]!, CultureInfo.InvariantCulture);
    }

    private async Task<Answer> SignInFromAsync(string person, string address)
    {
        var back = await FromGitHubAsync(person, await GetAsync(person, address));
        return back.Location is { } next && next.StartsWith('/') ? await GetAsync(person, next) : back;
    }

    // Signs in at GitHub and comes back, following the registry's own redirect to a request that was waiting for the CLI.
    private async Task<Answer> FromGitHubAsync(string person, Answer toGitHub, string? browser = null)
    {
        _state = StateOf(toGitHub);
        var back = await GetAsync(browser ?? person, Callback(new() { ["code"] = person }));
        return back.Location?.StartsWith("/connect/authorize?", StringComparison.Ordinal) == true ? await GetAsync(browser ?? person, back.Location) : back;
    }

    private async Task<Answer> JoinAsync(string person, string code) => await FromGitHubAsync(person, await GiveAsync(person, [], code));

    private Task<Answer> GiveAsync(string browser, Dictionary<string, string> form, string code, RegistryFactory? instance = null)
    {
        form["code"] = code;
        form["provider"] = "github";
        return PostAsync(browser, "/join", form, instance);
    }

    private Task<Answer> GetAsync(string browser, string address, RegistryFactory? instance = null) =>
        SendAsync(browser, new HttpRequestMessage(HttpMethod.Get, address), instance);

    private Task<Answer> PostAsync(string browser, string address, Dictionary<string, string> form, RegistryFactory? instance = null) =>
        SendAsync(browser, new HttpRequestMessage(HttpMethod.Post, address) { Content = new FormUrlEncodedContent(form) }, instance);

    private async Task<Answer> SendAsync(string browser, HttpRequestMessage request, RegistryFactory? instance = null)
    {
        CookieContainer cookies;
        lock (_browsers)
        {
            cookies = _browsers.TryGetValue(browser, out var known) ? known : _browsers[browser] = new CookieContainer();
            _addresses.Add(request.RequestUri!.ToString());
        }

        var response = await RegistryScenario.CreateBrowserOn(instance ?? scenario.Factory, cookies).SendAsync(request);
        var answer = new Answer(response.StatusCode, response.Headers.Location?.ToString(), await response.Content.ReadAsStringAsync());
        lock (_browsers)
            _addresses.Add(answer.Location ?? "");
        return answer;
    }

    private bool IsSignedIn(string browser) => _browsers.TryGetValue(browser, out var cookies) && cookies.GetCookies(Origin)[CookieName] is not null;

    private string Callback(Dictionary<string, string?> answer)
    {
        answer["state"] = _state;
        return QueryHelpers.AddQueryString("/signin-github", answer);
    }

    private static string StateOf(Answer toGitHub)
    {
        Assert.StartsWith("https://github.com/login/oauth/authorize?", toGitHub.Location);
        return QueryHelpers.ParseQuery(new Uri(toGitHub.Location!).Query)["state"].ToString();
    }

    private async Task AssertSentACodeAsync(string person, Answer answer)
    {
        Assert.StartsWith(CliRedirect + "?", answer.Location);
        var query = QueryHelpers.ParseQuery(new Uri(answer.Location!).Query);
        Assert.Equal("waiting", query["state"].ToString());
        Assert.NotEmpty(query["code"].ToString());
        Assert.True(IsSignedIn(person));
        Assert.Contains($"as <strong>{person}</strong>", (await GetAsync(person, Done)).Page);
    }

    private string LinkTo(string start) =>
        Assert.Single(Link().Matches(_last.Page).Select(link => WebUtility.HtmlDecode(link.Groups[1].Value)), href => href.StartsWith(start, StringComparison.Ordinal));

    private Dictionary<string, string> Form() => HiddenInput().Matches(_last.Page).DistinctBy(field => field.Groups[1].Value)
        .ToDictionary(field => WebUtility.HtmlDecode(field.Groups[1].Value), field => WebUtility.HtmlDecode(field.Groups[2].Value));

    private string FormAction() => Assert.Single(Action().Matches(_last.Page)).Groups[1].Value;

    private string Token() => Form()["__RequestVerificationToken"];

    // What release 0.19.0 puts in the cookie of a GitHub sign-in, which did not make the account: that came with the first authorize request.
    private void UseCookieFromBefore(string person)
    {
        KnowOnGitHub(person);
        var gitHubId = 1000 + Math.Abs(person.Aggregate(7, (sum, c) => (sum * 31 + c) % 1_000_003));
        var cookie = Tickets().Protect(new AuthenticationTicket(
            new ClaimsPrincipal(new ClaimsIdentity(
            [
                new Claim(ClaimTypes.NameIdentifier, gitHubId.ToString()), new Claim(ClaimTypes.Name, person),
                new Claim("registry_session", Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16))),
            ], "GitHub")),
            new AuthenticationProperties { IssuedUtc = DateTimeOffset.UtcNow.AddHours(-1), ExpiresUtc = DateTimeOffset.UtcNow.AddDays(13) },
            CookieAuthenticationDefaults.AuthenticationScheme));
        var cookies = _browsers[person] = new CookieContainer();
        cookies.Add(Origin, new Cookie(CookieName, cookie) { Secure = true });
    }

    private ISecureDataFormat<AuthenticationTicket> Tickets() => scenario.Factory.Services
        .GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(CookieAuthenticationDefaults.AuthenticationScheme).TicketDataFormat;

    private static string CliRequest() => Request("protostar-cli", CliRedirect, "openid profile registry offline_access", null);

    private static string ClaudeRequest() => Request(
        ServedClientMetadataDocuments.ClaudeAi, ServedClientMetadataDocuments.ClaudeAiCallback, "registry:read offline_access", "https://localhost/mcp");

    private static string Request(string client, string redirect, string scope, string? resource)
    {
        var parameters = new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = client,
            ["redirect_uri"] = redirect,
            ["scope"] = scope,
            ["state"] = "waiting",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData("a verifier that is never exchanged"u8)),
            ["code_challenge_method"] = "S256",
        };
        if (resource is not null)
            parameters["resource"] = resource;
        return QueryHelpers.AddQueryString("/connect/authorize", parameters);
    }

    [GeneratedRegex("<a\\s[^>]*?href=\"([^\"]*)\"")]
    private static partial Regex Link();

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenInput();

    [GeneratedRegex("<form [^>]*action=\"([^\"]*)\"")]
    private static partial Regex Action();

    [GeneratedRegex("name=\"provider\" value=\"([^\"]*)\"")]
    private static partial Regex ProviderButton();

    [GeneratedRegex("id=\"link\" value=\"https://localhost/join#([0-9A-Z]+)\" readonly")]
    private static partial Regex InviteLinkOn();

    [GeneratedRegex("action=\"(/invites/[^\"]*/revoke)\"")]
    private static partial Regex RevokeAction();
}
