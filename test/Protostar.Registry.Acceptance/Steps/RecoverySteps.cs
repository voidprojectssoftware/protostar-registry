using System.Buffers.Text;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Recovery.feature, beside the invites' and passkeys' own: the same browsers, authenticators and registry.</summary>
/// <remarks>
/// A recovery code is typed into the page's form, as a person does; an operator's link is opened as a browser opens it, which sends
/// nothing after <c>#</c>, and the code is put in the form as <c>pages.js</c> puts it there.
/// </remarks>
[Scope(Feature = "Someone who lost their passkeys gets back in, and nobody gets into another person's account that way")]
public sealed partial class InviteSteps
{
    private const string CodeAlphabet = "0123456789ABCDEFGHJKMNPQRSTVWXYZ";

    private readonly Dictionary<string, (string Access, string Refresh, string Personal, string Cookie)> _signIns = [];
    private string _codesBefore = "";
    private string _waysInBefore = "";
    private string _link = "";

    // ── the registry ──────────────────────────────────────────────────────────────

    [Given("a registry with a sign-in key that offers passkeys")]
    public Task GivenPasskeysWithAKey()
    {
        OfferPasskeys("passkey");
        AddKey();
        return StartAsync(second: false);
    }

    [Given("{string} has joined with a passkey, and added another called {string}")]
    public async Task GivenJoinedAndAdded(string person, string name)
    {
        await GivenJoinedWithPasskey(person);
        Assert.Equal(AccountPages.Self(null, "added"), (await AddPasskeyAsync(person, person, name)).Location);
    }

    [Given("{string} has joined with a passkey, and added {int} more")]
    public async Task GivenJoinedAndAddedMore(string person, int more)
    {
        await GivenJoinedWithPasskey(person);
        for (var i = 0; i < more; i++)
            Assert.Equal(AccountPages.Self(null, "added"), (await AddPasskeyAsync(person, person, $"Key {i}")).Location);
    }

    // ── using a code ──────────────────────────────────────────────────────────────

    [Then("her recovery codes are on no page she can open again")]
    public async Task ThenCodesAreShownOnce()
    {
        var codes = _recoveryCodes["carol"];
        foreach (var page in new[] { (await GetAsync("carol", AccountPageEndpoints.Path)).Page, (await GetAsync("carol", Done)).Page })
        {
            Assert.Contains("carol", page);
            Assert.All(codes, code => Assert.DoesNotContain(code.Replace("-", ""), page.Replace("-", "")));
        }
    }

    [When("{string} uses one of her recovery codes in a new browser, typed in small letters without its dashes")]
    public async Task WhenUsesACodeTyped(string person)
    {
        _person = person + " 2";
        _last = await UseCodeAsync(_person, _recoveryCodes[person][0].Replace("-", "").ToLowerInvariant());
    }

    [Then("that browser is at carol's account page, which says she used a recovery code and asks for a new passkey")]
    public async Task ThenAtTheAccountPage()
    {
        Assert.Equal(AccountPages.Self(null, "recovered"), _last.Location);
        _last = await GetAsync(_person, _last.Location!);
        Assert.Equal(HttpStatusCode.OK, _last.Status);
        Assert.Contains("You are signed in as <strong>carol</strong>.", _last.Page);
        Assert.Contains("You signed in with a recovery code", _last.Page);
        Assert.Contains("data-passkey=\"create\"", _last.Page);
    }

    [When("she adds a passkey called {string} there")]
    public async Task WhenAddsThere(string name) => Assert.Equal(AccountPages.Self(null, "added"), (await AddPasskeyAsync(_person, "carol", name)).Location);

    [Then("carol has {int} passkeys, one called {string}, and {int} recovery codes left")]
    public async Task ThenHasPasskeysAndCodes(int passkeys, string name, int codes)
    {
        Assert.Equal(passkeys.ToString(CultureInfo.InvariantCulture), await ScalarAsync("""SELECT count(*) FROM "Passkeys" p JOIN "Users" u ON u."Id" = p."UserId" WHERE u."Login" = 'carol'"""));
        Assert.Equal("1", await ScalarAsync($"""SELECT count(*) FROM "Passkeys" p JOIN "Users" u ON u."Id" = p."UserId" WHERE u."Login" = 'carol' AND p."Name" = '{name}'"""));
        await ThenCodesLeft(codes);
    }

    [Then("carol has {int} recovery codes left")]
    public async Task ThenCodesLeft(int codes) => Assert.Equal(codes.ToString(CultureInfo.InvariantCulture), await ScalarAsync("""
        SELECT count(*) FROM "RecoveryCodes" c JOIN "Users" u ON u."Id" = c."UserId" WHERE u."Login" = 'carol' AND c."Kind" = 'Code' AND c."UsedAt" IS NULL
        """));

    [Then("her first passkey still signs in")]
    public Task ThenFirstStillSignsIn() => AssertSignsInAsync("carol", Authenticator("carol").Credentials[0]);

    [Then("the code she used signs nobody in again")]
    public Task ThenCodeIsUsedUp() => AssertUsedAsync(_recoveryCodes["carol"][0]);

    [Then("the link signs nobody in again")]
    public Task ThenLinkIsUsedUp() => AssertUsedAsync(_link);

    [When("{string} starts the CLI's sign-in in a new browser, uses a recovery code, adds a passkey and continues")]
    public async Task WhenRecoversFromTheCli(string person)
    {
        var browser = _person = person + " 2";
        _last = await GetAsync(browser, CliRequest());
        Assert.StartsWith("/login?returnUrl=", _last.Location);
        _last = await GetAsync(browser, _last.Location!);
        _last = await GetAsync(browser, LinkTo(RecoveryEndpoints.Path + "?returnUrl="));
        var form = Form();
        Assert.StartsWith("/connect/authorize?", form[JoinPages.ReturnUrlField]);
        form[RecoveryPages.CodeField] = _recoveryCodes[person][1];
        _last = await PostAsync(browser, RecoveryEndpoints.Path, form);
        Assert.StartsWith(AccountPageEndpoints.Path + "?done=recovered&returnUrl=", _last.Location);
        _last = await GetAsync(browser, _last.Location!);
        _last = await AddPasskeyAsync(browser, person, "Phone", openPage: false);
        Assert.StartsWith(AccountPageEndpoints.Path + "?done=added&returnUrl=", _last.Location);
        _last = await GetAsync(browser, _last.Location!);
        _last = await GetAsync(browser, LinkTo("/connect/authorize?"));
    }

    [Then("the CLI is sent a code for carol's request")]
    public void ThenTheCliIsSentACodeForCarol()
    {
        Assert.StartsWith(CliRedirect + "?", _last.Location);
        var query = QueryHelpers.ParseQuery(new Uri(_last.Location!).Query);
        Assert.Equal("waiting", query["state"].ToString());
        Assert.NotEmpty(query["code"].ToString());
    }

    // ── codes that do not work ────────────────────────────────────────────────────

    [When("^someone uses (.*)$")]
    public async Task WhenSomeoneUses(string what)
    {
        _person = "someone";
        var carols = _recoveryCodes["carol"];
        string code;
        switch (what)
        {
            case "a code nobody made":
                code = RandomNumberGenerator.GetString(CodeAlphabet, 28);
                break;
            case "a code of the right length without the key's tag":
                code = RandomNumberGenerator.GetString(CodeAlphabet, 20);
                break;
            case "carol's code with one character changed":
            {
                var plain = carols[0].Replace("-", "");
                code = plain[..3] + (plain[3] == 'A' ? 'B' : 'A') + plain[4..];
                break;
            }
            case "carol's code that she used already":
                Assert.Equal(AccountPages.Self(null, "recovered"), (await UseCodeAsync("carol elsewhere", carols[0])).Location);
                code = carols[0];
                break;
            case "carol's code from the set she replaced":
            {
                _last = await GetAsync("carol", AccountPageEndpoints.Path);
                var replaced = await PostAsync("carol", AccountPageEndpoints.Path + "/recovery-codes", new() { ["__RequestVerificationToken"] = Token() });
                Assert.Equal(8, CodesOn(replaced.Page).Count);
                code = carols[0];
                break;
            }
            case "carol's code, in a form from another browser's page":
            {
                await GetAsync(_person, RecoveryEndpoints.Path);
                _last = await GetAsync("another browser", RecoveryEndpoints.Path);
                var form = Form();
                form[RecoveryPages.CodeField] = carols[0];
                await SnapshotAsync();
                _last = await PostAsync(_person, RecoveryEndpoints.Path, form);
                return;
            }
            case "carol's code, posted without the page's form":
                await GetAsync(_person, RecoveryEndpoints.Path);
                await SnapshotAsync();
                _last = await PostAsync(_person, RecoveryEndpoints.Path, new() { [RecoveryPages.CodeField] = carols[0] });
                return;
            case "a link the operator made for carol more than 24 hours ago":
                code = await MakeLinkAsync("carol");
                _time.Shift = TimeSpan.FromHours(24).Add(TimeSpan.FromMinutes(1));
                break;
            case "a link the operator made for carol before a newer one":
                code = await MakeLinkAsync("carol");
                await MakeLinkAsync("carol");
                break;
            case "nothing":
                code = "";
                break;
            default:
                throw new ArgumentException(what);
        }

        await SnapshotAsync();
        _last = await UseCodeAsync(_person, code);
    }

    [Then("the recovery page says {string}, and nobody is signed in")]
    public void ThenTheRecoveryPageSays(string says)
    {
        Assert.Equal(HttpStatusCode.BadRequest, _last.Status);
        Assert.Null(_last.Location);
        Assert.Contains(says, _last.Page);
        Assert.False(IsSignedIn(_person));
    }

    [Then("carol's and dave's recovery codes are as they were")]
    public async Task ThenCodesAsTheyWere() => Assert.Equal(_codesBefore, await CodesAsync());

    [When("{int} browsers use one of carol's codes at once")]
    public async Task WhenBrowsersUseOneCode(int count)
    {
        var ready = new List<(string Browser, Dictionary<string, string> Form, RegistryFactory Instance)>();
        for (var i = 0; i < count; i++)
        {
            var browser = $"browser-{i}";
            var instance = i % 2 == 0 ? scenario.Factory : scenario.SecondFactory;
            _last = await GetAsync(browser, RecoveryEndpoints.Path, instance);
            var form = Form();
            form[RecoveryPages.CodeField] = _recoveryCodes["carol"][2];
            ready.Add((browser, form, i % 2 == 0 ? scenario.SecondFactory : scenario.Factory));
        }

        // Every one reads the code as not used before any of them writes it.
        _answers = await HoldingAsync("RecoveryCodes", count,
            () => Task.WhenAll(ready.Select(one => Task.Run(() => PostAsync(one.Browser, RecoveryEndpoints.Path, one.Form, one.Instance)))));
        _person = Assert.Single(ready, one => IsSignedIn(one.Browser)).Browser;
    }

    [Then("one of them is signed in to carol's account, and the others are told that it was used already")]
    public async Task ThenOneIsSignedInWithTheCode()
    {
        Assert.Single(_answers, answer => answer.Location == AccountPages.Self(null, "recovered"));
        Assert.All(_answers.Where(answer => answer.Location is null), answer =>
        {
            Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
            Assert.Contains("This code was used already", answer.Page);
        });
        Assert.Equal(_answers.Count - 1, _answers.Count(answer => answer.Location is null));
        Assert.Contains("as <strong>carol</strong>", (await GetAsync(_person, AccountPageEndpoints.Path)).Page);
        // A race that was lost is not a fault, so nothing about it is logged as one.
        Assert.DoesNotContain(scenario.Factory.Logs.Entries.Concat(scenario.SecondFactory.Logs.Entries), entry => entry.Level >= Microsoft.Extensions.Logging.LogLevel.Error);
    }

    // ── the last way in ───────────────────────────────────────────────────────────

    [When("carol opens her account page")]
    public async Task WhenOpensTheAccountPage() => _last = await GetAsync(_person = "carol", AccountPageEndpoints.Path);

    [Then("it has no button that removes her passkey")]
    public void ThenNoRemoveButton()
    {
        Assert.Empty(RemoveAction().Matches(_last.Page));
        Assert.Contains("This is your only way in, so it cannot be removed.", _last.Page);
    }

    [When("she sends the form that removes it anyway")]
    public async Task WhenRemovesAnyway()
    {
        var id = await ScalarAsync("""SELECT p."Id" FROM "Passkeys" p JOIN "Users" u ON u."Id" = p."UserId" WHERE u."Login" = 'carol'""");
        _last = await PostAsync("carol", $"{AccountPageEndpoints.Path}/passkeys/{id}/remove", new() { ["__RequestVerificationToken"] = Token() });
    }

    [Then("the page says {string}, and carol has {int} passkey that signs in")]
    public async Task ThenSaysAndHasPasskeys(string says, int count)
    {
        Assert.Equal(HttpStatusCode.Conflict, _last.Status);
        Assert.Contains(says, _last.Page);
        await ThenHasOnePasskeyThatSignsIn(count);
    }

    [When("she removes each of her two passkeys in two tabs at once")]
    public async Task WhenRemovesInTwoTabs()
    {
        _last = await GetAsync("carol", AccountPageEndpoints.Path);
        var token = Token();
        var removes = RemoveAction().Matches(_last.Page).Select(match => match.Groups[1].Value).ToList();
        Assert.Equal(2, removes.Count);

        // Both tabs read the two passkeys before either writes.
        _answers = await HoldingAsync("Users", 2, () => Task.WhenAll(removes.Select(remove =>
            Task.Run(() => PostAsync("carol", remove, new() { ["__RequestVerificationToken"] = token })))));
    }

    [Then("one tab removed one, the other is told that her passkeys changed in another tab, and carol has {int} passkey that signs in")]
    public async Task ThenOneTabRemovedOne(int count)
    {
        Assert.Single(_answers, answer => answer.Location == AccountPages.Self(null, "removed"));
        var refused = Assert.Single(_answers, answer => answer.Location is null);
        Assert.Equal(HttpStatusCode.Conflict, refused.Status);
        Assert.Contains("changed in another tab or browser just now", refused.Page);
        await ThenHasOnePasskeyThatSignsIn(count);
    }

    private async Task ThenHasOnePasskeyThatSignsIn(int count)
    {
        Assert.Equal(count.ToString(CultureInfo.InvariantCulture), await ScalarAsync("""SELECT count(*) FROM "Passkeys" """));
        var left = await ScalarAsync("""SELECT encode(p."CredentialId", 'base64') FROM "Passkeys" p""");
        await AssertSignsInAsync("carol", Assert.Single(Authenticator("carol").Credentials, c => Convert.ToBase64String(c.Id) == left));
    }

    [When("{string} uses a recovery code in a new browser, adds a passkey called {string} and removes every other passkey")]
    public async Task WhenRecoversAndRemovesOthers(string person, string name)
    {
        _person = person + " 2";
        Assert.Equal(AccountPages.Self(null, "recovered"), (await UseCodeAsync(_person, _recoveryCodes[person][3])).Location);
        Assert.Equal(AccountPages.Self(null, "added"), (await AddPasskeyAsync(_person, person, name)).Location);
        _last = await GetAsync(_person, AccountPageEndpoints.Path);
        Assert.Contains("Remove every passkey but the one you signed in with or added since: 2 of them.", _last.Page);
        _last = await PostAsync(_person, AccountPageEndpoints.Path + "/passkeys/remove-others", new() { ["__RequestVerificationToken"] = Token() });
        Assert.Equal(AccountPages.Self(null, "removed-others"), _last.Location);
    }

    [Then("carol has 1 passkey, called {string}, and it signs in")]
    public async Task ThenOnlyTheNewOne(string name)
    {
        Assert.Equal(name, await ScalarAsync("""SELECT string_agg(p."Name", ',') FROM "Passkeys" p"""));
        await AssertSignsInAsync("carol", Authenticator("carol").Credentials[^1]);
    }

    [Then("neither of her old passkeys signs in")]
    public async Task ThenOldOnesDoNot()
    {
        foreach (var old in Authenticator("carol").Credentials.Take(2))
        {
            var browser = "old passkey " + old.IdText;
            await OpenSignInPageAsync(browser);
            var answer = await SignInWithPasskeyAsync(browser, "carol", answer: options => Authenticator("carol").Get(options, old));
            Assert.Equal(HttpStatusCode.Forbidden, answer.Status);
            Assert.False(IsSignedIn(browser));
        }
    }

    [Then("it says that an account can have 20 passkeys, and has no button that adds one")]
    public void ThenSaysTwenty()
    {
        Assert.Contains("An account can have 20 passkeys. Remove one to add another.", _last.Page);
        Assert.DoesNotContain("data-passkey=\"create\"", _last.Page);
    }

    [Then("asking for the options of another is refused with {string}")]
    public async Task ThenOptionsRefused(string refusal)
    {
        var answer = await PostAsync("carol", AccountPageEndpoints.Path + "/passkeys/options", new() { ["__RequestVerificationToken"] = Token() });
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.Equal(refusal, JsonNode.Parse(answer.Page)!["refusal"]!.GetValue<string>());
        Assert.Equal("20", await ScalarAsync("""SELECT count(*) FROM "Passkeys" """));
    }

    [When("she renames her passkey {string}")]
    public async Task WhenRenames(string name)
    {
        _last = await GetAsync("carol", AccountPageEndpoints.Path);
        var form = Form();
        form[AccountPages.NameField] = name;
        _last = await PostAsync("carol", Assert.Single(RenameAction().Matches(_last.Page)).Groups[1].Value, form);
    }

    [Then("the page answers {int}, and her passkey is called {string}")]
    public async Task ThenCalled(int status, string called)
    {
        Assert.Equal(status, (int)_last.Status);
        Assert.Equal(called, await ScalarAsync("""SELECT coalesce(p."Name", '') FROM "Passkeys" p"""));
        if (called.Length > 0)
            Assert.Contains(WebUtility.HtmlEncode(called), (await GetAsync("carol", AccountPageEndpoints.Path)).Page);
    }

    // ── a recent sign-in ──────────────────────────────────────────────────────────

    [When("11 minutes pass")]
    public void WhenElevenMinutesPass() => _time.Shift = TimeSpan.FromMinutes(11);

    [When("carol's browser has a cookie as the release before made it")]
    public void WhenCookieFromBefore()
    {
        var cookies = _browsers["carol"];
        var ticket = Tickets().Unprotect(cookies.GetCookies(Origin)[CookieName]!.Value)!;
        var identity = (ClaimsIdentity)ticket.Principal.Identity!;
        foreach (var claim in identity.FindAll(BrowserSession.SignedInAtClaim).Concat(identity.FindAll(BrowserSession.PasskeyClaim)).ToList())
            identity.RemoveClaim(claim);
        cookies.Add(Origin, new Cookie(CookieName, Tickets().Protect(ticket)) { Secure = true });
    }

    [Then("carol's account page asks her to sign in again")]
    public async Task ThenAsksToSignInAgain()
    {
        _last = await GetAsync("carol", AccountPageEndpoints.Path);
        Assert.Equal(HttpStatusCode.OK, _last.Status);
        Assert.Contains("You signed in more than 10 minutes ago.", _last.Page);
        Assert.Contains(">sign in again</a>", _last.Page);
    }

    [Then("removing a passkey, renaming one, adding one, removing every other one and making new codes are each refused, and change nothing")]
    public async Task ThenEveryChangeIsRefused()
    {
        var before = await WaysInAsync();
        var page = _last.Page;
        var token = Token();
        var remove = RemoveAction().Matches(page).First().Groups[1].Value;
        var rename = RenameAction().Matches(page).First().Groups[1].Value;
        foreach (var (address, form) in new (string, Dictionary<string, string>)[]
        {
            (remove, new() { ["__RequestVerificationToken"] = token }),
            (rename, new() { ["__RequestVerificationToken"] = token, [AccountPages.NameField] = "Stolen" }),
            (AccountPageEndpoints.Path + "/passkeys", new() { ["__RequestVerificationToken"] = token, [PasskeyPages.CredentialField] = "{}", [AccountPages.NameField] = "Stolen" }),
            (AccountPageEndpoints.Path + "/passkeys/remove-others", new() { ["__RequestVerificationToken"] = token }),
            (AccountPageEndpoints.Path + "/recovery-codes", new() { ["__RequestVerificationToken"] = token }),
        })
        {
            var answer = await PostAsync("carol", address, form);
            Assert.True(answer.Status == HttpStatusCode.BadRequest, $"{address} answered {(int)answer.Status}.");
            Assert.Contains("Nothing was changed. You signed in more than 10 minutes ago: sign in again first.", answer.Page);
        }

        var options = await PostAsync("carol", AccountPageEndpoints.Path + "/passkeys/options", new() { ["__RequestVerificationToken"] = token });
        Assert.Equal(HttpStatusCode.BadRequest, options.Status);
        Assert.Equal("not-recent", JsonNode.Parse(options.Page)!["refusal"]!.GetValue<string>());
        Assert.Equal(before, await WaysInAsync());
    }

    [When("she signs in again with her passkey")]
    public async Task WhenSignsInAgain()
    {
        await OpenSignInPageAsync("carol");
        Assert.Equal(Done, (await SignInWithPasskeyAsync("carol", "carol", answer: options => Authenticator("carol").Get(options, Authenticator("carol").Credentials[0]))).Location);
    }

    [Then("she can rename it {string}")]
    public async Task ThenCanRename(string name)
    {
        _last = await GetAsync("carol", AccountPageEndpoints.Path);
        Assert.DoesNotContain("You signed in more than", _last.Page);
        var form = Form();
        form[AccountPages.NameField] = name;
        _last = await PostAsync("carol", RenameAction().Matches(_last.Page).First().Groups[1].Value, form);
        Assert.Equal(AccountPages.Self(null, "renamed"), _last.Location);
    }

    // ── the operator's link ───────────────────────────────────────────────────────

    [Then("^the command prints a recovery link at \"(.*)\" to standard output, and nothing else there$")]
    public void ThenPrintsARecoveryLink(string start)
    {
        Assert.True(_command.ExitCode == 0, _command.Error);
        Assert.True(Regex.IsMatch(_command.Output.ReplaceLineEndings("\n"), $"^{Regex.Escape(start)}[0-9A-Z]{{28}}\n$"), $"Output: {_command.Output}\nError: {_command.Error}");
        _link = _command.Output.Trim().Split('#')[1];
        Assert.DoesNotContain(_link, _command.Error);
        Assert.Contains("This link signs in to carol (", _command.Error);
    }

    [Then("the command prints a recovery link, saying {string}")]
    public void ThenPrintsALinkSaying(string saying)
    {
        ThenPrintsARecoveryLink("https://localhost/recover#");
        Assert.Contains(saying, _command.Error);
    }

    [When("{string} opens the link in a new browser and signs in with it")]
    public async Task WhenOpensTheLink(string person)
    {
        _person = person + " 2";
        _last = await UseCodeAsync(_person, _link);
    }

    [Then("the registry has no recovery link")]
    public async Task ThenNoLink() => Assert.Equal("0", await ScalarAsync("""SELECT count(*) FROM "RecoveryCodes" WHERE "Kind" = 'Link'"""));

    [Given("{string} and {string} have each joined with a passkey, signed in to the CLI and made an access token")]
    public async Task GivenBothSignedInEverywhere(string first, string second)
    {
        foreach (var person in new[] { first, second })
        {
            await GivenJoinedWithPasskey(person);
            var (access, refresh) = await CliTokensAsync(person);
            using var api = Api(access);
            var made = await api.PostAsJsonAsync("/v1/access-tokens", new { name = "ci", readOnly = false });
            Assert.Equal(HttpStatusCode.Created, made.StatusCode);
            var personal = (await made.Content.ReadFromJsonAsync<JsonObject>())!["value"]!.GetValue<string>();
            _signIns[person] = (access, refresh, personal, _browsers[person].GetCookies(Origin)[CookieName]!.Value);
            await AssertSignedInEverywhereAsync(person, still: true);
        }
    }

    [Then("carol's browser is signed out, her CLI's refresh token and access token are refused, and so is her access token")]
    public Task ThenCarolIsSignedOut() => AssertSignedInEverywhereAsync("carol", still: false);

    [Then("dave's browser, refresh token, CLI access token and access token all still work")]
    public Task ThenDaveIsNot() => AssertSignedInEverywhereAsync("dave", still: true);

    [Then("carol signs in with the link in her old browser, and her old cookie, tokens and access token stay refused")]
    public async Task ThenCarolSignsInAgain()
    {
        _person = "carol";
        _last = await UseCodeAsync("carol", _link);
        Assert.Equal(AccountPages.Self(null, "recovered"), _last.Location);
        Assert.Contains("as <strong>carol</strong>", (await GetAsync("carol", AccountPageEndpoints.Path)).Page);
        var signedIn = _browsers["carol"];
        _browsers["carol"] = new CookieContainer();
        _browsers["carol"].Add(Origin, new Cookie(CookieName, _signIns["carol"].Cookie) { Secure = true });
        await AssertSignedInEverywhereAsync("carol", still: false);
        _browsers["carol"] = signedIn;
    }

    // ── a registry without passkeys ───────────────────────────────────────────────

    [Then("every recovery and account address answers 404")]
    public async Task ThenEveryRecoveryAddressIs404()
    {
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync("someone", RecoveryEndpoints.Path)).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await GetAsync("someone", AccountPageEndpoints.Path)).Status);
        foreach (var path in new[]
        {
            RecoveryEndpoints.Path, AccountPageEndpoints.Path + "/passkeys/options", AccountPageEndpoints.Path + "/passkeys",
            $"{AccountPageEndpoints.Path}/passkeys/{Guid.NewGuid()}/rename", $"{AccountPageEndpoints.Path}/passkeys/{Guid.NewGuid()}/remove",
            AccountPageEndpoints.Path + "/passkeys/remove-others", AccountPageEndpoints.Path + "/recovery-codes",
        })
        {
            Assert.Equal(HttpStatusCode.NotFound, (await PostAsync("someone", path, new() { ["code"] = new string('A', 20), ["name"] = "laptop" })).Status);
        }
    }

    [Then("the sign-in page does not mention recovery")]
    public async Task ThenNoRecoveryOnTheSignInPage()
    {
        var page = (await GetAsync("someone", "/login")).Page;
        Assert.Contains("Continue with GitHub", page);
        Assert.DoesNotContain("recover", page, StringComparison.OrdinalIgnoreCase);
    }

    // ── what is never written down ────────────────────────────────────────────────

    [When("{string} joins with it with a passkey, uses a recovery code in a new browser, someone forges one, and the operator makes a link for her that she uses")]
    public async Task WhenEveryKindOfCodeIsUsed(string person)
    {
        _login = person;
        Assert.Equal(Done, (await JoinWithPasskeyAsync(person, person, person, _code)).Location);
        Assert.Equal(AccountPages.Self(null, "recovered"), (await UseCodeAsync(person + " 2", _recoveryCodes[person][0])).Location);
        _link = RandomNumberGenerator.GetString(CodeAlphabet, 28);
        Assert.Equal(HttpStatusCode.BadRequest, (await UseCodeAsync("someone", _link)).Status);
        _recoveryCodes[person].Add(_link);
        _link = await MakeLinkAsync(person.ToLowerInvariant());
        Assert.Equal(AccountPages.Self(null, "recovered"), (await UseCodeAsync(person + " 3", _link)).Location);
        Assert.Equal(HttpStatusCode.BadRequest, (await UseCodeAsync("someone", _link)).Status);
    }

    [Then("no address, log line, console line or exported telemetry has a recovery code or link")]
    public async Task ThenNoCodeIsWrittenDown()
    {
        var marker = "marker" + Guid.NewGuid().ToString("N");
        await GetAsync("someone", "/" + marker);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_telemetry!.CountHolding(Encoding.UTF8.GetBytes(marker)) == 0 && DateTime.UtcNow < deadline)
        {
            CollectedTelemetry.Flush(scenario.Factory.Services);
            await Task.Delay(50);
        }

        Assert.True(_telemetry.CountHolding("RecoveryService.SignIn"u8) > 0, "The recovery sign-in's span was not exported.");
        Assert.True(_telemetry.CountHolding("RecoveryService.MakeLinkForOperator"u8) > 0, "The link's span was not exported.");
        Assert.Contains(scenario.Factory.Logs.Entries, entry => entry.EventId.Name == "SignedInWithRecovery");
        var secrets = _recoveryCodes[_login].Concat([_link]).SelectMany(code => new[] { code, code.Replace("-", "") }).ToList();
        Assert.Equal(20, secrets.Count);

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

    // ── helpers ───────────────────────────────────────────────────────────────────

    // The recovery page's form, as a person fills it in: opened in this browser, with the code typed or put there from a link.
    private async Task<Answer> UseCodeAsync(string browser, string code, RegistryFactory? instance = null)
    {
        _last = await GetAsync(browser, RecoveryEndpoints.Path, instance);
        Assert.Equal(HttpStatusCode.OK, _last.Status);
        var form = Form();
        form[RecoveryPages.CodeField] = code;
        return await PostAsync(browser, RecoveryEndpoints.Path, form, instance);
    }

    private async Task AssertUsedAsync(string code)
    {
        var answer = await UseCodeAsync("someone", code);
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.Contains("This code was used already", answer.Page);
        Assert.False(IsSignedIn("someone"));
    }

    // The account page's Add a passkey button, as pages.js runs it: the options, the device's answer, and the form posted.
    private async Task<Answer> AddPasskeyAsync(string browser, string person, string name, bool openPage = true)
    {
        if (openPage)
            _last = await GetAsync(browser, AccountPageEndpoints.Path);
        Assert.Contains("data-passkey=\"create\"", _last.Page);
        var form = Form();
        var options = await PostAsync(browser, AccountPageEndpoints.Path + "/passkeys/options", form);
        Assert.True(options.Status == HttpStatusCode.OK, options.Page);
        _sentOptions.Add(options.Page);
        form[PasskeyPages.CredentialField] = Authenticator(person).Create(options.Page);
        form[AccountPages.NameField] = name;
        return await PostAsync(browser, AccountPageEndpoints.Path + "/passkeys", form);
    }

    private async Task AssertSignsInAsync(string person, SoftwareAuthenticator.Credential credential)
    {
        var browser = "signing in with " + credential.IdText;
        _browsers.Remove(browser);
        await OpenSignInPageAsync(browser);
        var answer = await SignInWithPasskeyAsync(browser, person, answer: options => Authenticator(person).Get(options, credential));
        Assert.True(answer.Location == Done, answer.Page);
    }

    private async Task<string> MakeLinkAsync(string account)
    {
        await using var scope = scenario.Factory.Services.CreateAsyncScope();
        var made = await scope.ServiceProvider.GetRequiredService<RecoveryService>().MakeLinkForOperatorAsync(account, false, CancellationToken.None);
        return made.Secret!.Value;
    }

    // The CLI's sign-in in the person's browser, which is signed in, then the code exchanged for its tokens as the CLI exchanges it.
    private async Task<(string Access, string Refresh)> CliTokensAsync(string person)
    {
        var verifier = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
        var authorize = QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = "protostar-cli",
            ["redirect_uri"] = CliRedirect,
            ["scope"] = "openid profile registry offline_access",
            ["state"] = "waiting",
            ["code_challenge"] = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))),
            ["code_challenge_method"] = "S256",
        });
        var sent = await GetAsync(person, authorize);
        Assert.StartsWith(CliRedirect + "?", sent.Location);
        using var http = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        var exchange = await http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code",
            ["client_id"] = "protostar-cli",
            ["code"] = QueryHelpers.ParseQuery(new Uri(sent.Location!).Query)["code"].ToString(),
            ["redirect_uri"] = CliRedirect,
            ["code_verifier"] = verifier,
        }));
        var tokens = (await exchange.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.True(exchange.IsSuccessStatusCode, tokens.ToJsonString());
        return (tokens["access_token"]!.GetValue<string>(), tokens["refresh_token"]!.GetValue<string>());
    }

    private async Task AssertSignedInEverywhereAsync(string person, bool still)
    {
        var (access, refresh, personal, _) = _signIns[person];
        var account = await GetAsync(person, AccountPageEndpoints.Path);
        Assert.Equal(still, account.Status == HttpStatusCode.OK);
        if (!still)
            Assert.StartsWith("/login?returnUrl=", account.Location);
        // The CLI's sign-in in the browser: at once while signed in, through the sign-in page once not.
        Assert.Equal(still, (await GetAsync(person, CliRequest())).Location?.StartsWith(CliRedirect, StringComparison.Ordinal) == true);

        using (var api = Api(access))
        {
            var answered = await api.GetAsync("/v1/projects");
            Assert.True(answered.StatusCode == (still ? HttpStatusCode.OK : HttpStatusCode.Unauthorized), $"{(int)answered.StatusCode} {answered.Headers.WwwAuthenticate} {await answered.Content.ReadAsStringAsync()}");
        }
        using (var api = Api(personal))
            Assert.Equal(still ? HttpStatusCode.OK : HttpStatusCode.Unauthorized, (await api.GetAsync("/v1/projects")).StatusCode);

        using var http = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        var refreshed = await http.PostAsync("/connect/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token",
            ["client_id"] = "protostar-cli",
            ["refresh_token"] = refresh,
        }));
        var body = (await refreshed.Content.ReadFromJsonAsync<JsonObject>())!;
        if (still)
        {
            Assert.True(refreshed.IsSuccessStatusCode, body.ToJsonString());
            _signIns[person] = _signIns[person] with { Refresh = body["refresh_token"]?.GetValue<string>() ?? refresh };
        }
        else
        {
            Assert.Equal(HttpStatusCode.BadRequest, refreshed.StatusCode);
            Assert.Equal("invalid_grant", body["error"]!.GetValue<string>());
        }
    }

    private HttpClient Api(string token)
    {
        var http = scenario.CreateAnonymousClient(allowAutoRedirect: false);
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return http;
    }

    private async Task SnapshotAsync()
    {
        _codesBefore = await CodesAsync();
        _waysInBefore = await WaysInAsync();
    }

    private async Task<string> CodesAsync() => string.Join('\n', (await scenario.QueryAsync("""
        SELECT u."Login", c."Kind", c."Hash", coalesce(c."UsedAt"::text, '') FROM "RecoveryCodes" c JOIN "Users" u ON u."Id" = c."UserId" ORDER BY c."Hash"
        """)).Select(row => string.Join('|', row)));

    private async Task<string> WaysInAsync() => string.Join('\n', (await scenario.QueryAsync("""
        SELECT u."Login", coalesce(u."WaysInVersion"::text, ''), p."Id", coalesce(p."Name", '') FROM "Passkeys" p JOIN "Users" u ON u."Id" = p."UserId" ORDER BY p."Id"
        """)).Select(row => string.Join('|', row))) + "\n" + await CodesAsync();

    private async Task<string> ScalarAsync(string sql) => (await scenario.QueryAsync(sql))[0][0] ?? "";

    // Holds every row of the table until that many requests wait to write it, so that each has read it before any writes.
    private async Task<List<Answer>> HoldingAsync(string table, int waiting, Func<Task<Answer[]>> send)
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(scenario.Database));
        await connection.OpenAsync();
        await using var holding = await connection.BeginTransactionAsync();
        await new NpgsqlCommand($"""SELECT 1 FROM "{table}" FOR UPDATE""", connection, holding).ExecuteNonQueryAsync();
        var answers = send();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (int.Parse(await ScalarAsync("SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"), CultureInfo.InvariantCulture) < waiting)
        {
            Assert.True(DateTime.UtcNow < deadline, $"Not every request came to write {table}.");
            await Task.Delay(50);
        }

        await holding.CommitAsync();
        return [.. await answers];
    }

    [GeneratedRegex("action=\"(/account/passkeys/[0-9a-f-]{36}/remove)\"")]
    private static partial Regex RemoveAction();

    [GeneratedRegex("action=\"(/account/passkeys/[0-9a-f-]{36}/rename)\"")]
    private static partial Regex RenameAction();
}
