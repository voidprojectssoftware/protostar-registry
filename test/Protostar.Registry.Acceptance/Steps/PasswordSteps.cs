using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for Passwords.feature, beside the invites', passkeys' and recovery's own: the same browsers, invites and registry.</summary>
/// <remarks>
/// A password is read off the page that shows it, as a person reads it or a password manager saves it, and typed into the sign-in page's
/// form. Nothing here reaches the registry another way.
/// </remarks>
[Scope(Feature = "Where passkeys cannot work, someone with an invite joins with a password the registry makes, and only that password signs in")]
public sealed partial class InviteSteps
{
    private const string PasswordHeading = "<h1>Save your password</h1>";

    private readonly Dictionary<string, List<string>> _passwords = [];

    // ── the registry ──────────────────────────────────────────────────────────────

    [Given("a registry that offers a password")]
    public Task GivenAPasswordRegistry()
    {
        OfferPassword();
        return StartAsync(second: false);
    }

    [Given("a registry that offers a password and GitHub, and needs an invite")]
    public Task GivenPasswordAndGitHub()
    {
        _settings["SignIn:Providers"] = "password,github";
        _settings["GitHub:Registration"] = "invite";
        return StartAsync(second: false);
    }

    [Given("a registry with a sign-in key that offers a password, logs everything and exports its telemetry")]
    public Task GivenAPasswordRegistryThatTells()
    {
        OfferPassword();
        return GivenARegistryThatTells("with");
    }

    // Neither SignIn__Providers nor a GitHub app, and no fixed address: the registry chooses the password itself.
    private void OfferPassword()
    {
        _settings["GitHub:ClientId"] = "";
        _settings["GitHub:ClientSecret"] = "";
    }

    // ── joining ───────────────────────────────────────────────────────────────────

    [Given("{string} has joined with a password")]
    public async Task GivenJoinedWithPassword(string person)
    {
        _code = await MakeAsync(false);
        _last = await JoinWithPasswordAsync(person, person, _code);
        Assert.Equal(Done, _last.Location);
        _before = await scenario.TableRowCountsAsync();
    }

    [When("{string} starts the CLI's sign-in, joins with the invite and a password, and signs in with the form that shows it")]
    public async Task WhenJoinsWithPasswordFromTheCli(string person)
    {
        _last = await GetAsync(person, CliRequest());
        Assert.StartsWith("/login?returnUrl=", _last.Location);
        _last = await GetAsync(person, _last.Location!);
        Assert.Contains($"action=\"{PasswordEndpoints.SignInPath}\"", _last.Page);
        _last = await GetAsync(person, LinkTo("/join?returnUrl="));
        var returnUrl = Form()[JoinPages.ReturnUrlField];
        Assert.StartsWith("/connect/authorize?", returnUrl);
        _last = await FollowAsync(person, await JoinWithPasswordAsync(person, person, _code, returnUrl));
    }

    [Then("the invite was used by {string}, who has a password, 8 recovery codes, no passkey and no GitHub account")]
    public async Task ThenUsedByPasswordAccount(string person) => Assert.Equal([person, "False", "", person.ToLowerInvariant(), "1", "8", "0"], Assert.Single(await scenario.QueryAsync($"""
        SELECT u."Login", u."IsAdministrator", coalesce(u."GitHubId", ''), u."ChosenName",
               (SELECT count(*) FROM "Passwords" p WHERE p."UserId" = u."Id"),
               (SELECT count(*) FROM "RecoveryCodes" c WHERE c."UserId" = u."Id"),
               (SELECT count(*) FROM "Passkeys" k WHERE k."UserId" = u."Id")
        FROM "Invites" i JOIN "Users" u ON u."Id" = i."UsedById" WHERE i."UsedAt" IS NOT NULL AND i."Hash" = '{HashOf(_code)}'
        """)));

    [Then("her password is on no page she can open again")]
    public async Task ThenThePasswordIsShownOnce()
    {
        var password = _passwords["carol"][^1];
        foreach (var page in new[] { (await GetAsync("carol", AccountPageEndpoints.Path)).Page, (await GetAsync("carol", Done)).Page, (await GetAsync("carol", "/login")).Page })
            Assert.DoesNotContain(password.Replace("-", ""), page.Replace("-", ""));
        // What is kept is its hash, and nothing else of it.
        var kept = Assert.Single(await scenario.QueryAsync("""SELECT p."Hash" FROM "Passwords" p JOIN "Users" u ON u."Id" = p."UserId" WHERE u."Login" = 'carol'"""))[0];
        Assert.Equal(HashOf(password.Replace("-", "")), kept, ignoreCase: true);
    }

    [When("{string} signs in in a new browser with her password, typed in small letters without its dashes")]
    public async Task WhenSignsInTyped(string person)
    {
        _person = person + " 2";
        _last = await SignInWithPasswordAsync(_person, _passwords[person][^1].Replace("-", "").ToLowerInvariant());
    }

    [Then("that browser is signed in as {string}")]
    public async Task ThenThatBrowserIsSignedIn(string login)
    {
        Assert.True(_last.Location == Done || _last.Location?.StartsWith(AccountPageEndpoints.Path, StringComparison.Ordinal) == true, $"{_last.Status} {_last.Location} {_last.Page}");
        Assert.True(IsSignedIn(_person));
        Assert.Contains($"as <strong>{login}</strong>", (await GetAsync(_person, Done)).Page);
    }

    [When("{string} joins with it with a password, calling himself {string}")]
    public async Task WhenJoinsCalling(string person, string name)
    {
        _person = person;
        _login = name;
        _last = await JoinWithPasswordAsync(person, name, _code);
    }

    [When("{string} tries to join with it and a password")]
    public async Task WhenTriesToJoinWithPassword(string person)
    {
        _person = person;
        _before = await scenario.TableRowCountsAsync();
        _last = await JoinWithPasswordAsync(person, person, _code);
    }

    // ── what is not her password ──────────────────────────────────────────────────

    [When("^someone types (a password nobody made|a password of the right length without a tag|carol's password with one character changed|one of carol's recovery codes|carol's password, in a form from another browser's page|carol's password, posted without the page's form|nothing) as a password$")]
    public async Task WhenSomeoneSignsInWith(string what)
    {
        _person = "someone";
        var password = _passwords["carol"][^1];
        switch (what)
        {
            case "carol's password, in a form from another browser's page":
                _last = await GetAsync("another", "/login");
                var form = Form();
                form[PasswordPages.PasswordField] = password;
                _last = await PostAsync(_person, PasswordEndpoints.SignInPath, form);
                return;
            case "carol's password, posted without the page's form":
                _last = await PostAsync(_person, PasswordEndpoints.SignInPath, new() { [PasswordPages.PasswordField] = password, [FormCheck.Field] = new string('a', 32) });
                return;
        }

        var typed = what switch
        {
            "a password nobody made" => RandomNumberGenerator.GetString("0123456789ABCDEFGHJKMNPQRSTVWXYZ", 34),
            "a password of the right length without a tag" => RandomNumberGenerator.GetString("0123456789ABCDEFGHJKMNPQRSTVWXYZ", 26),
            "carol's password with one character changed" => password[..10] + (password[10] == 'A' ? 'B' : 'A') + password[11..],
            "one of carol's recovery codes" => _recoveryCodes["carol"][0],
            _ => "",
        };
        _last = await SignInWithPasswordAsync(_person, typed);
    }

    [Then("the sign-in page says {string}, and nobody is signed in")]
    public void ThenTheSignInPageSays(string says)
    {
        Assert.Equal(HttpStatusCode.BadRequest, _last.Status);
        Assert.Contains("<h1>protostar</h1>", _last.Page);
        Assert.Contains(says, WebUtility.HtmlDecode(_last.Page));
        Assert.Contains($"action=\"{PasswordEndpoints.SignInPath}\"", _last.Page);
        // Nothing typed is written back into the page.
        Assert.DoesNotContain(_passwords["carol"][^1].Replace("-", ""), _last.Page.Replace("-", ""));
        Assert.False(IsSignedIn(_person));
    }

    [Then("the registry holds what it held before")]
    public async Task ThenItHoldsWhatItHeld() => Assert.Equal(_before, await scenario.TableRowCountsAsync());

    // ── a new password ────────────────────────────────────────────────────────────

    [Then("that browser is at carol's account page, which says she used a recovery code and asks for a new password")]
    public async Task ThenAtTheAccountPageForAPassword()
    {
        Assert.Equal(AccountPages.Self(null, "recovered"), _last.Location);
        _last = await GetAsync(_person, _last.Location!);
        Assert.Equal(HttpStatusCode.OK, _last.Status);
        Assert.Contains("You are signed in as <strong>carol</strong>.", _last.Page);
        Assert.Contains(BrowserPage.H(AccountPages.RecoveredWithPassword), _last.Page);
        Assert.Contains($"action=\"{AccountPageEndpoints.Path}/password\"", _last.Page);
        Assert.DoesNotContain("passkey", _last.Page, StringComparison.OrdinalIgnoreCase);
    }

    [When("she makes a new password there, and signs in with the form that shows it")]
    public async Task WhenMakesANewPassword()
    {
        var form = Form();
        _last = await PostAsync(_person, AccountPageEndpoints.Path + "/password", form);
        _last = await SignInFromShownAsync(_person, "carol");
    }

    [Then("her old password signs nobody in, and her new one signs in")]
    public async Task ThenOnlyTheNewPasswordSignsIn()
    {
        var passwords = _passwords["carol"];
        Assert.True(passwords.Count >= 2);
        Assert.NotEqual(passwords[^2], passwords[^1]);
        var old = await SignInWithPasswordAsync("with the old password", passwords[^2]);
        Assert.Equal(HttpStatusCode.BadRequest, old.Status);
        Assert.Contains("is not a password of this registry's", WebUtility.HtmlDecode(old.Page));
        Assert.False(IsSignedIn("with the old password"));
        Assert.Equal(Done, (await SignInWithPasswordAsync("with the new password", passwords[^1])).Location);
        Assert.True(IsSignedIn("with the new password"));
    }

    [Then("the command prints the link's code alone, as the registry has no fixed address")]
    public void ThenPrintsTheCodeAlone()
    {
        Assert.True(_command.ExitCode == 0, _command.Error);
        Assert.Matches("^([0-9A-Z]{4}-)+[0-9A-Z]{1,4}\n$", _command.Output.ReplaceLineEndings("\n"));
        _link = _command.Output.Trim();
        Assert.Contains("this is only the code: open /recover on the registry and paste it", _command.Error);
    }

    [Then("making a new password is refused, and her password still signs in")]
    public async Task ThenANewPasswordIsRefused()
    {
        _last = await GetAsync("carol", AccountPageEndpoints.Path);
        Assert.Contains("sign in again", _last.Page);
        var answer = await PostAsync("carol", AccountPageEndpoints.Path + "/password", Form());
        Assert.Equal(HttpStatusCode.BadRequest, answer.Status);
        Assert.DoesNotContain(PasswordHeading, answer.Page);
        Assert.Equal(_before, await scenario.TableRowCountsAsync());
        Assert.Equal(Done, (await SignInWithPasswordAsync("carol 2", _passwords["carol"][^1])).Location);
    }

    // ── a registry without a password ─────────────────────────────────────────────

    [Then("every password address answers 404")]
    public async Task ThenEveryPasswordAddressIs404()
    {
        foreach (var path in new[] { PasswordEndpoints.SignInPath, PasswordEndpoints.JoinPath, AccountPageEndpoints.Path + "/password" })
            Assert.Equal(HttpStatusCode.NotFound, (await PostAsync("someone", path, new() { ["password"] = new string('A', 26), ["code"] = new string('A', 26), ["name"] = "someone" })).Status);
    }

    [Then("neither the sign-in page nor the join page asks for a password")]
    public async Task ThenNoPageAsksForAPassword()
    {
        foreach (var page in new[] { (await GetAsync("someone", "/login")).Page, (await GetAsync("someone", JoinPageEndpoints.Path)).Page })
        {
            Assert.DoesNotContain("type=\"password\"", page);
            Assert.DoesNotContain("value=\"password\"", page);
            Assert.DoesNotContain(PasswordEndpoints.SignInPath, page);
        }
    }

    // ── what is never written down ────────────────────────────────────────────────

    [When("{string} joins with it with a password, signs in with it in a new browser, someone forges one, and she makes a new one")]
    public async Task WhenEveryKindOfPasswordIsUsed(string person)
    {
        _login = person;
        Assert.Equal(Done, (await JoinWithPasswordAsync(person, person, _code)).Location);
        _person = person + " 2";
        Assert.Equal(Done, (await SignInWithPasswordAsync(_person, _passwords[person][^1])).Location);
        var forged = RandomNumberGenerator.GetString("0123456789ABCDEFGHJKMNPQRSTVWXYZ", 34);
        Assert.Equal(HttpStatusCode.BadRequest, (await SignInWithPasswordAsync("someone", forged)).Status);
        _passwords[person].Insert(0, forged);
        _last = await GetAsync(_person, AccountPageEndpoints.Path);
        _last = await PostAsync(_person, AccountPageEndpoints.Path + "/password", Form());
        _last = await SignInFromShownAsync(_person, person);
        Assert.Equal(AccountPageEndpoints.Path, _last.Location);
        Assert.Equal(HttpStatusCode.BadRequest, (await SignInWithPasswordAsync("someone", _passwords[person][1])).Status);
    }

    [Then("no address, log line, console line or exported telemetry has either password")]
    public async Task ThenNoPasswordIsWrittenDown()
    {
        var marker = "marker" + Guid.NewGuid().ToString("N");
        await GetAsync("someone", "/" + marker);
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (_telemetry!.CountHolding(Encoding.UTF8.GetBytes(marker)) == 0 && DateTime.UtcNow < deadline)
        {
            CollectedTelemetry.Flush(scenario.Factory.Services);
            await Task.Delay(50);
        }

        Assert.True(_telemetry.CountHolding("PasswordService.SignIn"u8) > 0, "The sign-in's span was not exported.");
        Assert.True(_telemetry.CountHolding("AccountWaysInService.ReplacePassword"u8) > 0, "The new password's span was not exported.");
        Assert.Contains(scenario.Factory.Logs.Entries, entry => entry.EventId.Name == "SignedInWithPassword");
        Assert.Contains(scenario.Factory.Logs.Entries, entry => entry.EventId.Name == "PasswordSignInRefused");
        Assert.Contains(scenario.Factory.Logs.Entries, entry => entry.EventId.Name == "PasswordReplaced");

        // The forged one, the first and the new one, as shown, as typed without dashes, and as the hash the registry keeps.
        var passwords = _passwords[_login];
        Assert.Equal(3, passwords.Count);
        var secrets = passwords.SelectMany(password => new[] { password, password.Replace("-", ""), HashOf(password.Replace("-", "")) }).ToList();

        Assert.NotEmpty(CapturedConsole.Lines);
        Assert.NotEmpty(_addresses);
        foreach (var secret in secrets)
        {
            Assert.Equal(0, _telemetry.CountHolding(Encoding.UTF8.GetBytes(secret)));
            Assert.Equal(0, _telemetry.CountHolding(Encoding.UTF8.GetBytes(secret.ToLowerInvariant())));
            Assert.DoesNotContain(scenario.Factory.Logs.Entries, entry => entry.Message.Contains(secret, StringComparison.OrdinalIgnoreCase)
                || entry.Exception?.ToString().Contains(secret, StringComparison.OrdinalIgnoreCase) == true);
            Assert.DoesNotContain(CapturedConsole.Lines, line => line.Contains(secret, StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(_addresses, address => address.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }

    // ── helpers ───────────────────────────────────────────────────────────────────

    // From the join page's button to the end: the invite, the name, then the page that shows the password, whose form signs in with it.
    // Stops at the first page that is not the next step.
    private async Task<Answer> JoinWithPasswordAsync(string browser, string name, string code, string returnUrl = "")
    {
        _last = await PostAsync(browser, JoinPageEndpoints.Path, new() { ["code"] = code, ["provider"] = "password", ["returnUrl"] = returnUrl });
        if (_last.Status != HttpStatusCode.OK)
            return _last;
        Assert.Contains($"action=\"{PasswordEndpoints.JoinPath}\"", _last.Page);
        var form = Form();
        form[PasskeyPages.NameField] = name;
        _last = await PostAsync(browser, PasswordEndpoints.JoinPath, form);
        if (_last.Status != HttpStatusCode.OK || !_last.Page.Contains(PasswordHeading, StringComparison.Ordinal))
            return _last;
        _recoveryCodes[name] = CodesOn(_last.Page);
        Assert.Equal(8, _recoveryCodes[name].Count);
        Assert.False(IsSignedIn(browser));
        return await SignInFromShownAsync(browser, name);
    }

    // The page that shows a new password, as a person who saves it sees it: the password is kept, and its form, filled in as the page fills it,
    // is posted, which signs in with it.
    private async Task<Answer> SignInFromShownAsync(string browser, string login)
    {
        Assert.Equal(HttpStatusCode.OK, _last.Status);
        Assert.Contains(PasswordHeading, _last.Page);
        var shown = WebUtility.HtmlDecode(ShownPassword().Match(_last.Page).Groups[1].Value);
        Assert.Matches("^([0-9A-Z]{4}-){8}[0-9A-Z]{2}$|^([0-9A-Z]{4}-){6}[0-9A-Z]{2}$", shown);
        Assert.Equal(shown, WebUtility.HtmlDecode(FilledPassword().Match(_last.Page).Groups[1].Value));
        // For the password manager: the account's name in a hidden field it reads, beside the new password.
        Assert.Contains($"name=\"{PasswordPages.UsernameField}\" value=\"{BrowserPage.H(login)}\" autocomplete=\"username\" hidden", _last.Page);
        (_passwords.TryGetValue(login, out var known) ? known : _passwords[login] = []).Add(shown);

        var form = Form();
        form[PasswordPages.PasswordField] = shown;
        form[PasswordPages.UsernameField] = login;
        return await PostAsync(browser, PasswordEndpoints.SignInPath, form);
    }

    // The sign-in page's password form, opened in this browser and filled in.
    private async Task<Answer> SignInWithPasswordAsync(string browser, string typed)
    {
        _last = await GetAsync(browser, "/login");
        Assert.Contains("autocomplete=\"current-password\"", _last.Page);
        var form = Form();
        form[PasswordPages.PasswordField] = typed;
        return await PostAsync(browser, PasswordEndpoints.SignInPath, form);
    }

    [GeneratedRegex("""id="password-shown" class="secret" value="([^"]*)" readonly""")]
    private static partial Regex ShownPassword();

    [GeneratedRegex("name=\"password\" value=\"([^\"]*)\" required autocomplete=\"new-password\"")]
    private static partial Regex FilledPassword();
}
