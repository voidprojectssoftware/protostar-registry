using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http.Metadata;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for AccessTokens.feature: creating tokens, and what each kind may reach.</summary>
[Binding]
public sealed partial class AccessTokenSteps
{
    private const string ReadOnlyProblem = "https://protostar.dev/problems/read-only-access-token";
    private const string SignInProblem = "https://protostar.dev/problems/sign-in-required";
    private const string RefusedProblem = "https://protostar.dev/problems/access-token-refused";

    private readonly RegistryScenario _scenario;
    private readonly Dictionary<string, Token> _tokens = new(StringComparer.Ordinal);
    private readonly JsonObject _repository = RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit());
    private List<MappedEndpoint> _endpoints = [];
    private Token? _replaced;
    private Guid _project;
    private string? _rowsBefore;
    private (JsonNode Known, JsonNode Unknown)? _resolved;

    public AccessTokenSteps(RegistryScenario scenario) => _scenario = scenario;

    /// <summary>The value of the token <paramref name="name"/> created in this scenario, for steps that send it another way (McpSteps).</summary>
    public string Value(string name) => _tokens[name].Value;

    /// <summary>The machine the access token <paramref name="name"/> reports as.</summary>
    public Guid MachineIdOf(string name) => _tokens[name].MachineId;

    private sealed record Token(Guid Id, string Value, Guid MachineId, DateTimeOffset ExpiresAt, RegistryUser Client);

    private sealed record MappedEndpoint(string Method, string Route, string Class, RouteEndpoint Endpoint);

    // ── creating and revoking ─────────────────────────────────────────────────────

    [Given("{word} has created the access token {string}")]
    [When("{word} creates the access token {string} again")]
    public Task CreateAsync(string login, string name) => CreateAsync(login, name, readOnly: false);

    [Given("{word} has created the read-only access token {string}")]
    public Task CreateReadOnlyAsync(string login, string name) => CreateAsync(login, name, readOnly: true);

    private async Task CreateAsync(string login, string name, bool readOnly)
    {
        var response = await _scenario.User(login).Http.PostAsJsonAsync("/v1/access-tokens", new { name, readOnly });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var created = (await response.Content.ReadFromJsonAsync<JsonObject>())!;
        var token = created["accessToken"]!;
        var value = created["value"]!.GetValue<string>();
        // With a sign-in key (RegistryFactory.WithSignInKey) it ends in a tag: 89 characters in all.
        Assert.Matches(RegistryFactory.WithSignInKey ? "^protostar_pat_[A-Za-z0-9]{75}$" : "^protostar_pat_[A-Za-z0-9]{43}$", value);
        _tokens.TryGetValue(name, out _replaced);
        _tokens[name] = new Token(
            token["id"]!.GetValue<Guid>(), value, token["machineId"]!.GetValue<Guid>(), token["expiresAt"]!.GetValue<DateTimeOffset>(),
            new RegistryUser(login, Client(value)));
    }

    [Given("{word} revokes the token {string}")]
    [When("{word} revokes the token {string}")]
    public async Task RevokeAsync(string login, string name) =>
        Assert.Equal(HttpStatusCode.NoContent, (await _scenario.User(login).Http.DeleteAsync($"/v1/access-tokens/{_tokens[name].Id}")).StatusCode);

    [Given("{word}'s token {string} reaches its expiry")]
    [When("{word}'s token {string} reaches its expiry")]
    public Task ReachExpiryAsync(string login, string name) =>
        ScalarAsync($"""UPDATE "AccessTokens" SET "ExpiresAt" = now() WHERE "Id" = '{_tokens[name].Id}'""");

    [Then("{word}'s token {string} expires in {int} days")]
    public void ThenExpiresIn(string login, string name, int days) =>
        Assert.InRange(_tokens[name].ExpiresAt - DateTimeOffset.UtcNow, TimeSpan.FromDays(days) - TimeSpan.FromMinutes(5), TimeSpan.FromDays(days));

    [Then("{word} creating a token named {string} for {int} days is refused with {int}")]
    public async Task ThenCreatingIsRefused(string login, string name, int days, int status) =>
        Assert.Equal(status, (int)(await _scenario.User(login).Http.PostAsJsonAsync("/v1/access-tokens", new { name, expiresInSeconds = days * 86_400L })).StatusCode);

    [Then("{word} creating another token named {string} is refused with {int}")]
    public Task ThenCreatingAnotherIsRefused(string login, string name, int status) => ThenCreatingIsRefused(login, name, 1, status);

    [Then("the new token {string} has the old one's machine")]
    public void ThenTheNewTokenHasTheOldMachine(string name)
    {
        Assert.NotEqual(_replaced!.Value, _tokens[name].Value);
        Assert.Equal(_replaced.MachineId, _tokens[name].MachineId);
    }

    // ── acting as the user ────────────────────────────────────────────────────────

    [Given("{word} has pushed the skill {string}")]
    public async Task GivenHasPushed(string login, string skill) =>
        Assert.Equal(HttpStatusCode.Created, (await _scenario.User(login).PushSkillAsync(skill)).StatusCode);

    [Given("{word}'s token {string} pushes the skill {string}")]
    [When("{word}'s token {string} pushes the skill {string}")]
    public async Task WhenTheTokenPushes(string login, string name, string skill) =>
        Assert.Equal(HttpStatusCode.Created, (await _tokens[name].Client.PushSkillAsync(skill)).StatusCode);

    [Then("{word}'s skills are {string}")]
    public async Task ThenSkillsAre(string login, string skill) => Assert.Equal([skill], await SkillsAsync(_scenario.User(login)));

    [Then("{word}'s token {string} sees the skills {string}")]
    public async Task ThenTheTokenSees(string login, string name, string skill) => Assert.Equal([skill], await SkillsAsync(_tokens[name].Client));

    [Then("{word}'s token {string} still works")]
    public async Task ThenTheTokenStillWorks(string login, string name)
    {
        var current = await _tokens[name].Client.GetJsonAsync("/v1/access-tokens/current");
        Assert.Equal(login, current["login"]!.GetValue<string>());
        Assert.Equal(name, current["accessToken"]!["name"]!.GetValue<string>());
    }

    private static async Task<IEnumerable<string>> SkillsAsync(RegistryUser user) =>
        (await user.GetJsonAsync("/v1/skills"))["skills"]!.AsArray().Select(s => s!["name"]!.GetValue<string>());

    // ── every endpoint ────────────────────────────────────────────────────────────

    [Then("the registry maps exactly these endpoints")]
    public void ThenTheRegistryMapsExactly(DataTable table)
    {
        var mapped = _scenario.Factory.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => (e.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["ANY"])
                .Select(m => (Method: m, Route: "/" + e.RoutePattern.RawText!.Trim('/'), Endpoint: e)))
            .ToDictionary(e => $"{e.Method} {e.Route}");
        var expected = table.Rows.Select(r => (Method: r["method"], Route: r["route"], Class: r["class"])).ToList();

        Assert.Equal(expected.Select(e => $"{e.Method} {e.Route}").Order(StringComparer.Ordinal), mapped.Keys.Order(StringComparer.Ordinal));
        _endpoints = expected.Select(e => new MappedEndpoint(e.Method, e.Route, e.Class, mapped[$"{e.Method} {e.Route}"].Endpoint)).ToList();

        // Only an endpoint classified public may go without a policy: one that forgot it would be open to everyone.
        Assert.Equal(
            _endpoints.Where(e => e.Class == "public").Select(e => e.Route),
            _endpoints.Where(e => e.Endpoint.Metadata.GetMetadata<IAuthorizeData>() is null).Select(e => e.Route));
    }

    [Then("{word}'s token {string} is refused as read-only by every {string} endpoint")]
    public Task ThenRefusedAsReadOnly(string login, string name, string @class) =>
        ForEveryAsync(name, @class, async (what, response) => Assert.Equal((what, 403, ReadOnlyProblem), (what, (int)response.StatusCode, await ProblemAsync(response))));

    [Then("{word}'s token {string} is refused as a token by every {string} endpoint")]
    public Task ThenRefusedAsAToken(string login, string name, string @class) =>
        ForEveryAsync(name, @class, async (what, response) => Assert.Equal((what, 403, SignInProblem), (what, (int)response.StatusCode, await ProblemAsync(response))));

    [Then("{word}'s token {string} is refused by every {string} endpoint")]
    public Task ThenRefused(string login, string name, string @class) =>
        ForEveryAsync(name, @class, (what, response) => Task.Run(() => Assert.Equal((what, 403), (what, (int)response.StatusCode))));

    // The made-up route values and bodies get a 400 or 404 from most handlers, which shows authorization let them through.
    [Then("{word}'s token {string} is let in by every {string} endpoint")]
    public Task ThenLetIn(string login, string name, string @class) =>
        ForEveryAsync(name, @class, (what, response) => Task.Run(() =>
            Assert.False(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden, $"{what} answered {(int)response.StatusCode}.")));

    private async Task ForEveryAsync(string name, string @class, Func<string, HttpResponseMessage, Task> check)
    {
        var chosen = _endpoints.Where(e => e.Class == @class).ToList();
        Assert.NotEmpty(chosen);
        // The handlers that take a folder's facts assume they are there; everything else ignores them.
        var folder = new JsonObject { ["facts"] = _repository.DeepClone(), ["project"] = _repository.DeepClone() };
        foreach (var endpoint in chosen)
        {
            var path = RouteParameter().Replace(endpoint.Route, m => m.Value.Contains(":guid", StringComparison.Ordinal) ? Guid.NewGuid().ToString() : "unknown");
            using var request = new HttpRequestMessage(new HttpMethod(endpoint.Method), path);
            if (endpoint.Method is "POST" or "PUT")
            {
                // Routing answers 415 to a type the endpoint does not take, before authorization is asked.
                var accepted = endpoint.Endpoint.Metadata.GetMetadata<IAcceptsMetadata>()?.ContentTypes[0] ?? "application/json";
                if (accepted.StartsWith("multipart", StringComparison.Ordinal))
                    request.Content = new MultipartFormDataContent { { new StringContent("x"), "unknown" } };
                else
                    request.Content = new StringContent(folder.ToJsonString(), MediaTypeHeaderValue.Parse(accepted));
            }

            await check($"{endpoint.Method} {endpoint.Route}", await _tokens[name].Client.Http.SendAsync(request));
        }
    }

    [GeneratedRegex(@"\{[^}]+\}")]
    private static partial Regex RouteParameter();

    private static async Task<string?> ProblemAsync(HttpResponseMessage response) =>
        await response.Content.ReadAsStringAsync() is { Length: > 0 } body ? JsonNode.Parse(body)!["type"]?.GetValue<string>() : null;

    [Then("asking who is signed in with {word}'s token {string} is refused")]
    public async Task ThenUserInfoIsRefused(string login, string name) =>
        Assert.Equal(HttpStatusCode.Unauthorized, (await _tokens[name].Client.Http.GetAsync("/connect/userinfo")).StatusCode);

    [Then("starting a sign-in with {word}'s token {string} sends the browser to sign in")]
    public async Task ThenAuthorizeStillAsksToSignIn(string login, string name)
    {
        using var http = _scenario.Factory.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _tokens[name].Value);
        var response = await http.GetAsync("/connect/authorize?response_type=code&client_id=protostar-cli&redirect_uri=http%3A%2F%2F127.0.0.1%2Fcallback" +
            "&scope=openid%20registry&code_challenge=E9Melhoa2OwvFrEMTJguCHaoeK1t8URWbuGJSstw-cM&code_challenge_method=S256");
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("github.com", response.Headers.Location!.Host);
    }

    // ── read-only resolve ─────────────────────────────────────────────────────────

    [Given("{word} has backed up memory of a repository")]
    public async Task GivenMemoryOfARepository(string login) =>
        _project = await _scenario.User(login).PushMemoryAsync(_repository, "note.md", "remember");

    [When("{word}'s token {string} resolves that repository and one the registry has never seen")]
    public async Task WhenTheTokenResolves(string login, string name)
    {
        _rowsBefore = await RowsAsync();
        _resolved = (await ResolveAsync(_repository), await ResolveAsync(RegistryUser.GitFolder("/work/other", RegistryUser.NewCommit())));

        async Task<JsonNode> ResolveAsync(JsonObject facts)
        {
            // Another remote, so nothing but the root commit can match.
            facts["remotes"] = new JsonArray();
            var response = await _tokens[name].Client.Http.PostAsJsonAsync(
                "/v1/projects/resolve", new JsonObject { ["machineId"] = _tokens[name].MachineId, ["facts"] = facts.DeepClone() });
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            return (await response.Content.ReadFromJsonAsync<JsonNode>())!;
        }
    }

    [Then("the first is {word}'s project and the second has none")]
    public void ThenTheFirstIsTheProject(string login)
    {
        Assert.Equal(_project, _resolved!.Value.Known["projectId"]!.GetValue<Guid>());
        Assert.Null(_resolved.Value.Unknown["projectId"]);
    }

    [Then("the registry holds as many projects, project keys and machines as before")]
    public async Task ThenNothingWasCreated() => Assert.Equal(_rowsBefore, await RowsAsync());

    private async Task<string> RowsAsync() => (string)(await ScalarAsync(
        """SELECT concat_ws(' ', (SELECT count(*) FROM "Projects"), (SELECT count(*) FROM "ProjectKeys"), (SELECT count(*) FROM "Machines"))"""))!;

    // ── refusals and isolation ────────────────────────────────────────────────────

    [Then("{word}'s tokens {string} and {string} and an unknown one are refused with the same 401")]
    public async Task ThenRefusedAlike(string login, string first, string second)
    {
        var answers = new HashSet<string>();
        foreach (var value in new[] { _tokens[first].Value, _tokens[second].Value, "protostar_pat_" + new string('x', 43) })
        {
            var response = await Client(value).GetAsync("/v1/skills");
            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var body = JsonNode.Parse(await response.Content.ReadAsStringAsync())!.AsObject();
            Assert.Equal(RefusedProblem, body["type"]!.GetValue<string>());
            body.Remove("traceId");
            answers.Add(response.Headers.WwwAuthenticate + body.ToJsonString());
        }

        Assert.Single(answers);
    }

    [Then("{word}'s token list is empty")]
    public async Task ThenTheListIsEmpty(string login) => Assert.Empty((await _scenario.User(login).GetJsonAsync("/v1/access-tokens")).AsArray());

    [Then("{word} revoking {word}'s token {string} is refused with {int}")]
    public async Task ThenRevokingIsRefused(string login, string owner, string name, int status) =>
        Assert.Equal(status, (int)(await _scenario.User(login).Http.DeleteAsync($"/v1/access-tokens/{_tokens[name].Id}")).StatusCode);

    // ── the value ─────────────────────────────────────────────────────────────────

    [Then("{word}'s token list has {string} without its value")]
    public async Task ThenTheListHasNoValue(string login, string name)
    {
        var listed = await _scenario.User(login).GetJsonAsync("/v1/access-tokens");
        Assert.Equal(name, Assert.Single(listed.AsArray())!["name"]!.GetValue<string>());
        Assert.DoesNotContain("protostar_pat_", listed.ToJsonString());
    }

    [Then("no row of the access token table holds the value of {string}")]
    public async Task ThenNoRowHoldsTheValue(string name)
    {
        var rows = (string)(await ScalarAsync("""SELECT string_agg(t::text, ' ') FROM "AccessTokens" t"""))!;
        Assert.Contains(_tokens[name].Id.ToString(), rows);
        Assert.DoesNotContain(_tokens[name].Value["protostar_pat_".Length..], rows);
    }

    [Then("the registry has not logged the value of {string}")]
    public void ThenTheValueIsNotLogged(string name) =>
        Assert.DoesNotContain(_scenario.Factory.Logs.Entries, e => e.ToString().Contains(_tokens[name].Value, StringComparison.Ordinal));

    private HttpClient Client(string value)
    {
        var http = _scenario.CreateAnonymousClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", value);
        return http;
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(RegistryInfrastructure.ConnectionString(_scenario.Database));
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return await command.ExecuteScalarAsync();
    }
}
