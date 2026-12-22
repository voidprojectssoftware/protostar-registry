using System.Globalization;
using System.Net;
using Microsoft.AspNetCore.WebUtilities;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Protostar.Registry.Api.Identity;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for FirstAccount.feature, beside the invites', passkeys' and passwords' own: the same browsers, GitHub and registry.</summary>
/// <remarks>
/// The races hold the <c>Users</c> table against inserts while everyone comes to save, and let go once all of them wait: each has then asked
/// whatever it asks before it saves. Without the registry's own lock, every one of them would find no account.
/// </remarks>
[Scope(Feature = "The first account on a registry is its administrator, and needs no invite")]
public sealed partial class InviteSteps
{
    // ── the registry ──────────────────────────────────────────────────────────────

    [Given("^a new registry (that needs an invite|that anyone can join|that offers passkeys|that offers a password)$")]
    public Task GivenANewRegistry(string that) => NewRegistryAsync(that, second: false);

    [Given("^a new registry (that needs an invite|that anyone can join|that offers a password), on two instances$")]
    public Task GivenANewRegistryOnTwoInstances(string that) => NewRegistryAsync(that, second: true);

    private Task NewRegistryAsync(string that, bool second)
    {
        // Left out, as an operator leaves it: the default is what is under test.
        _settings[SignInSettings.FirstAccountSetting] = RegistryFactory.Unset;
        switch (that)
        {
            case "that needs an invite":
                _settings["GitHub:Registration"] = "invite";
                break;
            case "that offers passkeys":
                OfferPasskeys("passkey");
                break;
            case "that offers a password":
                OfferPassword();
                break;
        }

        return StartAsync(second);
    }

    [Given("a new registry that needs an invite, where the first account is an ordinary one")]
    public Task GivenAnOrdinaryFirstAccount()
    {
        _settings[SignInSettings.FirstAccountSetting] = "false";
        _settings["GitHub:Registration"] = "invite";
        return StartAsync(second: false);
    }

    [Given("a new registry with a sign-in key that offers passkeys and GitHub")]
    public Task GivenANewRegistryWithAKey()
    {
        _settings[SignInSettings.FirstAccountSetting] = RegistryFactory.Unset;
        AddKey();
        OfferPasskeys("passkey,github");
        return StartAsync(second: false);
    }

    [Then("its log says that the first to join becomes its administrator")]
    public void ThenTheLogSaysTheFirstIsTheAdministrator() => Assert.Contains("the first to join needs no invite and becomes its administrator",
        Assert.Single(scenario.Factory.Logs.Entries, entry => entry.EventId.Name == "FirstAccountIsAdministrator").Message);

    [Then("its log says nothing about the first account")]
    public void ThenTheLogSaysNothingAboutTheFirst() =>
        Assert.DoesNotContain(scenario.Factory.Logs.Entries, entry => entry.EventId.Name?.StartsWith("FirstAccount", StringComparison.Ordinal) == true);

    // ── the first account ─────────────────────────────────────────────────────────

    [When("{string} signs in to the CLI on it")]
    public async Task WhenSignsInToTheCli(string person)
    {
        KnowOnGitHub(person);
        _person = person;
        _last = await SignInFromAsync(person, CliRequest());
    }

    [When("{string} signs in with GitHub from the sign-in page")]
    public async Task WhenSignsInWithGitHub(string person)
    {
        KnowOnGitHub(person);
        _last = await SignInFromAsync(person, "/login/challenge?provider=github&returnUrl=%2F");
        Assert.True(IsSignedIn(person));
    }

    [When("{string} starts the CLI's sign-in, makes the first account with a passkey, and calls herself {string}")]
    public async Task WhenMakesTheFirstWithAPasskey(string person, string name)
    {
        var returnUrl = await ToTheFirstAccountPageAsync(person);
        _last = await FollowAsync(person, await JoinWithPasskeyAsync(person, person, name, "", returnUrl));
    }

    [When("{string} starts the CLI's sign-in and makes the first account with a password")]
    public async Task WhenMakesTheFirstWithAPassword(string person)
    {
        var returnUrl = await ToTheFirstAccountPageAsync(person);
        _last = await FollowAsync(person, await JoinWithPasswordAsync(person, person, "", returnUrl));
    }

    // The CLI's request, the sign-in page it lands on, and that page's link to the first account; the join page then makes it, without a code.
    private async Task<string> ToTheFirstAccountPageAsync(string person)
    {
        _last = await GetAsync(person, CliRequest());
        Assert.StartsWith("/login?returnUrl=", _last.Location);
        _last = await GetAsync(person, _last.Location!);
        Assert.Contains("This registry has no accounts yet.", _last.Page);
        _last = await GetAsync(person, LinkTo("/join?returnUrl="));
        Assert.Contains("<h1>Make the first account</h1>", _last.Page);
        Assert.DoesNotContain("Invite code", _last.Page);
        var form = Form();
        Assert.Equal("", form[JoinPages.CodeField]);
        Assert.StartsWith("/connect/authorize?", form[JoinPages.ReturnUrlField]);
        return form[JoinPages.ReturnUrlField];
    }

    [When("{string} joins with an invite of her own")]
    public Task WhenJoinsWithAnInviteOfHerOwn(string person) => JoinWithNewInviteAsync(person, administrator: false);

    [Then("the join page asks {string} for an invite")]
    public async Task ThenTheJoinPageAsksForAnInvite(string person)
    {
        var page = await GetAsync(person + " on the join page", JoinPageEndpoints.Path);
        Assert.Equal(HttpStatusCode.OK, page.Status);
        Assert.Contains("<label for=\"code\">Invite code</label>", page.Page);
        Assert.DoesNotContain("Make the first account", page.Page);
        // Nor does a form without a code get past it.
        var posted = await PostAsync(person + " on the join page", JoinPageEndpoints.Path, new() { ["code"] = "", ["provider"] = "github" });
        Assert.Equal(HttpStatusCode.BadRequest, posted.Status);
        Assert.Contains("Paste the code of your invite first.", posted.Page);
    }

    [When("{string} signs in through the CLI's OAuth flow, and then {string}")]
    public async Task WhenBothSignInThroughOAuth(string first, string second)
    {
        await scenario.SignInAsync(first);
        await scenario.SignInAsync(second);
    }

    [Then("userinfo says that {string} is an administrator and {string} is not")]
    public async Task ThenUserInfoSays(string administrator, string other)
    {
        Assert.True((await scenario.User(administrator).GetJsonAsync("/connect/userinfo"))["is_administrator"]!.GetValue<bool>());
        Assert.False((await scenario.User(other).GetJsonAsync("/connect/userinfo"))["is_administrator"]!.GetValue<bool>());
    }

    // ── at the same moment ────────────────────────────────────────────────────────

    [When("{int} people sign in to the CLI on it at once, and all reach the save before any of them saves")]
    public async Task WhenPeopleSignInAtOnce(int count)
    {
        var people = Enumerable.Range(0, count).Select(i => $"person-{i}").ToList();
        people.ForEach(KnowOnGitHub);
        var atGitHub = new List<(string Person, string State)>();
        foreach (var person in people)
            atGitHub.Add((person, StateOf(await GetAsync(person, CliRequest(), InstanceOf(person)))));

        _answers = await AllAtTheSaveAsync(count, () => atGitHub.Select(one => GetAsync(one.Person,
            QueryHelpers.AddQueryString("/signin-github", new Dictionary<string, string?> { ["code"] = one.Person, ["state"] = one.State }), InstanceOf(one.Person))));
    }

    [When("{int} people make the first account with a password at once, and all reach the save before any of them saves")]
    public async Task WhenPeopleMakeTheFirstWithAPassword(int count)
    {
        var named = new List<(string Person, Dictionary<string, string> Form)>();
        for (var i = 0; i < count; i++)
        {
            var person = $"person-{i}";
            _last = await PostAsync(person, JoinPageEndpoints.Path, new() { ["code"] = "", ["provider"] = "password" }, InstanceOf(person));
            Assert.Contains($"action=\"{PasswordEndpoints.JoinPath}\"", _last.Page);
            Assert.Contains("Yours is this registry's first account", _last.Page);
            var form = Form();
            form[PasskeyPages.NameField] = person;
            named.Add((person, form));
        }

        _answers = await AllAtTheSaveAsync(count, () => named.Select(one => PostAsync(one.Person, PasswordEndpoints.JoinPath, one.Form, InstanceOf(one.Person))));
    }

    [Then("exactly one of them has an administrator's account")]
    public async Task ThenExactlyOneAdministrator() =>
        Assert.Equal("1", (await scenario.QueryAsync("""SELECT count(*) FROM "Users" WHERE "IsAdministrator" """))[0][0]);

    [Then("the other {int} are told that they need an invite, and have no account")]
    public async Task ThenTheOthersNeedAnInvite(int others)
    {
        Assert.Single(_answers, answer => answer is { Status: HttpStatusCode.Redirect } && answer.Location!.StartsWith("/connect/authorize?", StringComparison.Ordinal));
        Assert.Equal(others, _answers.Count(answer => answer.Status == HttpStatusCode.Forbidden && answer.Page.Contains("<h1>You need an invite</h1>", StringComparison.Ordinal)));
        await ThenAccounts(1);
    }

    [Then("the other {int} have ordinary accounts")]
    public async Task ThenTheOthersAreOrdinary(int others)
    {
        Assert.All(_answers, answer => Assert.StartsWith("/connect/authorize?", answer.Location));
        Assert.Equal(others.ToString(CultureInfo.InvariantCulture), (await scenario.QueryAsync("""SELECT count(*) FROM "Users" WHERE NOT "IsAdministrator" """))[0][0]);
    }

    [Then("the other {int} are told that another account was made first, and have no account")]
    public async Task ThenTheOthersWereLate(int others)
    {
        Assert.Single(_answers, answer => answer.Status == HttpStatusCode.OK && answer.Page.Contains("<h1>Save your password</h1>", StringComparison.Ordinal));
        Assert.Equal(others, _answers.Count(answer => answer.Status == HttpStatusCode.BadRequest && answer.Page.Contains("Another account was made first", StringComparison.Ordinal)));
        await ThenAccounts(1);
    }

    // Holds the Users table against inserts, sends every request, and lets go once that many connections wait on a lock: then each request has
    // asked whatever it asks before it saves, and the registry's own lock is all that can keep two of them from finding no account.
    private async Task<List<Answer>> AllAtTheSaveAsync(int count, Func<IEnumerable<Task<Answer>>> send)
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(scenario.Database));
        await connection.OpenAsync();
        await using var holding = await connection.BeginTransactionAsync();
        await new NpgsqlCommand("""LOCK TABLE "Users" IN SHARE ROW EXCLUSIVE MODE""", connection, holding).ExecuteNonQueryAsync();

        var answers = Task.Run(() => Task.WhenAll(send()));
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (await WaitingAsync() < count)
        {
            Assert.True(DateTime.UtcNow < deadline, "Not everyone came to save.");
            await Task.Delay(50);
        }

        await holding.CommitAsync();
        return [.. await answers];

        async Task<int> WaitingAsync() => int.Parse((await scenario.QueryAsync(
            "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'"))[0][0]!, CultureInfo.InvariantCulture);
    }
}
