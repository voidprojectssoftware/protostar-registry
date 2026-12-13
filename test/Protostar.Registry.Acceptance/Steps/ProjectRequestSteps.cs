using System.Net.Http.Json;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for ProjectRequestRefusals.feature: project requests with a part left out.</summary>
[Binding]
public sealed class ProjectRequestSteps
{
    private readonly RegistryScenario _scenario;
    private HttpResponseMessage? _response;

    public ProjectRequestSteps(RegistryScenario scenario) => _scenario = scenario;

    [When(@"^(\w+) posts (.+) to ""([^""]+)""$")]
    public async Task WhenPostsTo(string login, string body, string path)
    {
        var user = _scenario.User(login);
        var machineId = await user.EnsureMachineAsync();
        var facts = RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit());
        JsonObject request = body switch
        {
            "an empty object" => [],
            "facts without a machine id" => new() { ["facts"] = facts, ["project"] = "demo" },
            "facts with null roots and remotes" => new() { ["machineId"] = machineId, ["facts"] = With(facts, ("roots", null), ("remotes", null)) },
            "facts with a null remote" => new() { ["machineId"] = machineId, ["facts"] = With(facts, ("remotes", new JsonArray((JsonNode?)null))), ["project"] = "demo" },
            "facts without a working directory" => new() { ["machineId"] = machineId, ["facts"] = With(facts, ("workingDirectory", null)) },
            "facts without a project to link" => new() { ["machineId"] = machineId, ["facts"] = facts },
            _ => throw new ArgumentException($"No body called '{body}'."),
        };
        _response = await user.Http.PostAsJsonAsync(path, request);
    }

    [Then("the request is refused with {int} and a title that starts {string}")]
    public async Task ThenTheRequestIsRefused(int status, string title)
    {
        var problem = await _response!.Content.ReadFromJsonAsync<JsonObject>();
        Assert.Equal(status, (int)_response.StatusCode);
        Assert.StartsWith(title, problem!["title"]!.GetValue<string>());
    }

    private static JsonObject With(JsonObject facts, params (string Name, JsonNode? Value)[] changes)
    {
        foreach (var (name, value) in changes)
            facts[name] = value;
        return facts;
    }
}
