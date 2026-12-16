using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.WebUtilities;
using ModelContextProtocol.Client;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for signing in to <c>/mcp</c> with the browser: the challenge, the metadata, audience-bound tokens and scope step-up.</summary>
[Binding]
public sealed class McpSignInSteps
{
    private const string Resource = "https://localhost/mcp";
    private const string Issuer = "https://localhost/";

    private readonly RegistryScenario _scenario;
    private readonly McpSteps _mcp;
    private readonly AccessTokenSteps _tokens;
    private string? _signIn;
    private HttpResponseMessage? _last;

    public McpSignInSteps(RegistryScenario scenario, McpSteps mcp, AccessTokenSteps tokens)
    {
        _scenario = scenario;
        _mcp = mcp;
        _tokens = tokens;
    }

    // ── discovery ─────────────────────────────────────────────────────────────────

    [When("a client calls the MCP endpoint without a token")]
    public async Task WhenNoToken() => _last = await PostAsync(null, "tools/list", null);

    [Then("it is answered 401 with a challenge naming the protected resource metadata and the scope {string}")]
    public void ThenChallenged(string scope)
    {
        Assert.Equal(HttpStatusCode.Unauthorized, _last!.StatusCode);
        var challenge = Assert.Single(_last.Headers.WwwAuthenticate);
        Assert.Equal("Bearer", challenge.Scheme);
        Assert.Contains("resource_metadata=\"https://localhost/.well-known/oauth-protected-resource/mcp\"", challenge.Parameter);
        Assert.Contains($"scope=\"{scope}\"", challenge.Parameter);
    }

    [Then("the protected resource metadata names the MCP endpoint as the resource and the registry as its authorization server")]
    public async Task ThenResourceMetadata()
    {
        var metadata = await GetJsonAsync("/.well-known/oauth-protected-resource/mcp");
        Assert.Equal(Resource, metadata["resource"]!.GetValue<string>());
        Assert.Equal([Issuer], metadata["authorization_servers"]!.AsArray().Select(s => s!.GetValue<string>()));
        Assert.Equal(["registry:read"], metadata["scopes_supported"]!.AsArray().Select(s => s!.GetValue<string>()));
    }

    [Then("the authorization server metadata, at both well-known paths, offers PKCE with S256 and the scopes {string}")]
    public async Task ThenServerMetadata(string scopes)
    {
        foreach (var path in new[] { "/.well-known/oauth-authorization-server", "/.well-known/openid-configuration" })
        {
            var metadata = await GetJsonAsync(path);
            Assert.Equal(Issuer, metadata["issuer"]!.GetValue<string>());
            Assert.Contains("S256", metadata["code_challenge_methods_supported"]!.AsArray().Select(m => m!.GetValue<string>()));
            Assert.True(metadata["authorization_response_iss_parameter_supported"]!.GetValue<bool>());
            var supported = metadata["scopes_supported"]!.AsArray().Select(s => s!.GetValue<string>()).ToList();
            foreach (var scope in scopes.Split(", "))
                Assert.Contains(scope, supported);
        }
    }

    // ── audiences ─────────────────────────────────────────────────────────────────

    [Then("the client's token was issued for the MCP endpoint with the scope {string}")]
    public void ThenTokenFor(string scope)
    {
        var claims = Claims(Assert.Single(_mcp.IssuedTokens));
        Assert.Equal(Resource, claims["aud"]!.GetValue<string>());
        Assert.Equal("protostar-mcp", claims["client_id"]!.GetValue<string>());
        // The client also asks for offline_access, which the registry lists; of the registry's own scopes it has only this one.
        var granted = claims["scope"]!.GetValue<string>().Split(' ');
        Assert.Equal([scope], granted.Where(s => s.StartsWith("registry", StringComparison.Ordinal)));
    }

    [Then("a request to the MCP endpoint with {word}'s signed-in client token is answered 401 with error {string}")]
    public async Task ThenCliTokenRefused(string login, string error)
    {
        var response = await PostAsync(_scenario.User(login).Http.DefaultRequestHeaders.Authorization!.Parameter, "tools/list", null);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains($"error=\"{error}\"", Assert.Single(response.Headers.WwwAuthenticate).Parameter);
    }

    [Then("{word}'s signed-in client token still lists her clusters on the HTTP API")]
    public async Task ThenCliTokenWorks(string login) =>
        Assert.Equal(HttpStatusCode.OK, (await _scenario.User(login).Http.GetAsync("/v1/clusters")).StatusCode);

    [Then("the client's token is answered 401 by the HTTP API")]
    public async Task ThenMcpTokenRefusedByApi()
    {
        using var http = _scenario.CreateAnonymousClient();
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Assert.Single(_mcp.IssuedTokens));
        var response = await http.GetAsync("/v1/clusters");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("error=\"invalid_token\"", Assert.Single(response.Headers.WwwAuthenticate).Parameter);
    }

    [Then("a browser sign-in for protostar-mcp with resource {string} is refused with {string}")]
    public async Task ThenOtherResourceRefused(string resource, string error)
    {
        using var browser = await _scenario.CreateBrowserAsync("alice");
        var challenge = Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes("verifier-verifier-verifier-verifier-verifier")));
        var response = await browser.GetAsync(QueryHelpers.AddQueryString("/connect/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code",
            ["client_id"] = "protostar-mcp",
            ["redirect_uri"] = "http://127.0.0.1/callback",
            ["scope"] = "registry:read",
            ["code_challenge"] = challenge,
            ["code_challenge_method"] = "S256",
            ["resource"] = resource,
        }));
        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        var query = QueryHelpers.ParseQuery(response.Headers.Location!.Query);
        Assert.Equal(error, query["error"].ToString());
        Assert.False(query.ContainsKey("code"));
    }

    // ── scopes ────────────────────────────────────────────────────────────────────

    [Given("{string} has signed in to the MCP endpoint for {word} with the scope {string}")]
    public async Task GivenSignedIn(string login, string clientId, string scope) =>
        _signIn = await _scenario.IssueTokenAsync(login, clientId, scope, Resource);

    [When("the sign-in calls the write tool")]
    public async Task WhenSignInCallsWrite() => _last = await PostAsync(_signIn, "tools/call", ProbeWriteTool.Name);

    [When("the sign-in calls the read tool {string}")]
    public async Task WhenSignInCallsRead(string tool) => _last = await PostAsync(_signIn, "tools/call", tool);

    [When("the access token {string} calls the write tool over HTTP")]
    public async Task WhenAccessTokenCallsWrite(string name) => _last = await PostAsync(_tokens.Value(name), "tools/call", ProbeWriteTool.Name);

    [When("the sign-in creates the memory file {string} in {string} saying {string}")]
    public Task WhenSignInCreatesMemory(string path, string project, string content) =>
        CreateMemoryAsync(_signIn, null, path, project, content);

    [When("the sign-in, naming {word}'s machine {string}, creates the memory file {string} in {string} saying {string}")]
    public async Task WhenSignInNamingMachineCreatesMemory(string login, string machine, string path, string project, string content)
    {
        var machineId = Assert.Single(await MachinesNamedAsync(login, machine))["id"]!.GetValue<Guid>();
        await CreateMemoryAsync(_signIn, machineId, path, project, content);
    }

    [When("the access token {string} creates the memory file {string} in {string} saying {string}")]
    public Task WhenAccessTokenCreatesMemory(string name, string path, string project, string content) =>
        CreateMemoryAsync(_tokens.Value(name), null, path, project, content);

    // A refused request runs no tool, so only a 200 is checked for a tool error.
    private async Task CreateMemoryAsync(string? token, Guid? machineId, string path, string project, string content)
    {
        _last = await PostAsync(token, "tools/call", "create_memory",
            new JsonObject { ["project"] = project, ["path"] = path, ["content"] = content }, machineId);
        if (_last.StatusCode == HttpStatusCode.OK)
            Assert.DoesNotContain("\"isError\":true", await _last.Content.ReadAsStringAsync());
    }

    [Then("it is answered 400 with problem {string}")]
    public async Task ThenBadRequestWithProblem(string problem)
    {
        Assert.Equal(HttpStatusCode.BadRequest, _last!.StatusCode);
        var body = (await _last.Content.ReadFromJsonAsync<JsonObject>())!;
        Assert.Equal($"https://protostar.dev/problems/{problem}", body["type"]!.GetValue<string>());
    }

    [Then("{word}'s memory in {string} has no file {string}")]
    public async Task ThenNoMemoryFile(string login, string project, string path)
    {
        var listing = await _scenario.User(login).GetJsonAsync($"/v1/memory/{_mcp.ProjectId}");
        Assert.DoesNotContain(listing["files"]!.AsArray(), f => f!["path"]!.GetValue<string>() == path);
    }

    [Then("version {int} of {string} in {string} records the machine {string} in its provenance")]
    public async Task ThenProvenanceNames(int version, string path, string project, string name)
    {
        var provenance = (await VersionAsync(version, path))["provenance"]!;
        Assert.Equal(name, provenance["machineName"]!.GetValue<string>());
        Assert.Equal(Assert.Single(await MachinesNamedAsync("alice", name))["id"]!.GetValue<Guid>(), provenance["machineId"]!.GetValue<Guid>());
    }

    [Then("version {int} of {string} in {string} was written by the machine of the access token {string}")]
    public async Task ThenWrittenByToken(int version, string path, string project, string name) =>
        Assert.Equal(_tokens.MachineIdOf(name), (await VersionAsync(version, path))["machineId"]!.GetValue<Guid>());

    private async Task<JsonNode> VersionAsync(int version, string path)
    {
        var listing = await _scenario.User("alice").GetJsonAsync($"/v1/memory/{_mcp.ProjectId}");
        var file = listing["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == path)!;
        return file["versions"]!.AsArray().Single(v => v!["version"]!.GetValue<int>() == version)!;
    }

    [Then("{word}'s machines include one named {string}")]
    [Then("{word} still has one machine named {string}")]
    public async Task ThenOneMachineNamed(string login, string name) =>
        Assert.Single(await MachinesNamedAsync(login, name));

    [Then("{word} has no machine named {string}")]
    public async Task ThenNoMachineNamed(string login, string name) =>
        Assert.Empty(await MachinesNamedAsync(login, name));

    [Then("version {int} of {string} in {string} was written by the machine {string}")]
    public async Task ThenWrittenBy(int version, string path, string project, string name)
    {
        var user = _scenario.User("alice");
        var machine = Assert.Single(await MachinesNamedAsync("alice", name))["id"]!.GetValue<Guid>();
        var listing = await user.GetJsonAsync($"/v1/memory/{_mcp.ProjectId}");
        var file = listing["files"]!.AsArray().Single(f => f!["path"]!.GetValue<string>() == path)!;
        var written = file["versions"]!.AsArray().Single(v => v!["version"]!.GetValue<int>() == version)!;
        Assert.Equal(machine, written["machineId"]!.GetValue<Guid>());
    }

    [Then("{word} has {int} machine(s)")]
    public async Task ThenMachineCount(string login, int count) =>
        Assert.Equal(count, (await _scenario.User(login).GetJsonAsync("/v1/machines")).AsArray().Count);

    [Then("{word} has {int} machine, named {string}")]
    public async Task ThenOnlyMachine(string login, int count, string name)
    {
        var machines = (await _scenario.User(login).GetJsonAsync("/v1/machines")).AsArray();
        Assert.Equal(count, machines.Count);
        Assert.Equal(name, machines[0]!["name"]!.GetValue<string>());
    }

    [Then("list_machines for the sign-in lists {int} machine, named {string}")]
    public async Task ThenSignInListsMachines(int count, string name)
    {
        await using var client = await RegistryMcp.ConnectAsync(_scenario, _signIn!);
        var result = await client.CallToolAsync("list_machines", new Dictionary<string, object?>());
        Assert.True(result.IsError is not true, "list_machines failed.");
        var machines = RegistryMcp.Json(result)["machines"]!.AsArray();
        Assert.Equal(count, machines.Count);
        Assert.Equal(name, machines[0]!["name"]!.GetValue<string>());
    }

    private async Task<List<JsonNode>> MachinesNamedAsync(string login, string name) =>
        (await _scenario.User(login).GetJsonAsync("/v1/machines")).AsArray()
            .Where(m => m!["name"]!.GetValue<string>() == name).Select(m => m!).ToList();

    [Then("it is answered 403 with error {string} and scope {string}")]
    public void ThenInsufficientScope(string error, string scope)
    {
        Assert.Equal(HttpStatusCode.Forbidden, _last!.StatusCode);
        var challenge = Assert.Single(_last.Headers.WwwAuthenticate).Parameter!;
        Assert.Contains($"error=\"{error}\"", challenge);
        Assert.Contains($"scope=\"{scope}\"", challenge);
        Assert.Contains("resource_metadata=\"https://localhost/.well-known/oauth-protected-resource/mcp\"", challenge);
    }

    [Then("the call is answered {int}")]
    public async Task ThenAnswered(int status) =>
        Assert.True((int)_last!.StatusCode == status, $"{(int)_last.StatusCode}: {await _last.Content.ReadAsStringAsync()}");

    // ── helpers ───────────────────────────────────────────────────────────────────

    private async Task<JsonObject> GetJsonAsync(string path)
    {
        using var http = _scenario.CreateAnonymousClient();
        var response = await http.GetAsync(path);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode}");
        return (await response.Content.ReadFromJsonAsync<JsonObject>())!;
    }

    // A request as a 2026-07-28 client sends it: no session, the method (and for a call, the tool) in headers as well as the body.
    private async Task<HttpResponseMessage> PostAsync(string? token, string method, string? tool, JsonObject? arguments = null, Guid? machineId = null)
    {
        using var http = _scenario.CreateAnonymousClient();
        var parameters = new JsonObject
        {
            ["_meta"] = new JsonObject
            {
                ["io.modelcontextprotocol/protocolVersion"] = "2026-07-28",
                ["io.modelcontextprotocol/clientCapabilities"] = new JsonObject(),
                ["io.modelcontextprotocol/clientInfo"] = new JsonObject { ["name"] = "acceptance", ["version"] = "1" },
            },
        };
        if (tool is not null)
        {
            parameters["name"] = tool;
            parameters["arguments"] = arguments ?? new JsonObject();
        }
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = JsonContent.Create(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = 1, ["method"] = method, ["params"] = parameters }),
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2026-07-28");
        request.Headers.Add("Mcp-Method", method);
        if (tool is not null)
            request.Headers.Add("Mcp-Name", tool);
        if (token is not null)
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (machineId is { } machine)
            request.Headers.Add("Protostar-Machine", machine.ToString());
        var response = await http.SendAsync(request);
        await response.Content.LoadIntoBufferAsync();
        return response;
    }

    private static JsonObject Claims(string jwt)
    {
        var payload = jwt.Split('.')[1];
        return JsonNode.Parse(Base64Url.DecodeFromChars(payload))!.AsObject();
    }
}
