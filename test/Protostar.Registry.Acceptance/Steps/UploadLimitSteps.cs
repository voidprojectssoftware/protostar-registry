using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using Protostar.Registry.Acceptance.Support;
using Reqnroll;
using Xunit;

namespace Protostar.Registry.Acceptance.Steps;

/// <summary>Steps for <c>UploadLimits.feature</c>: a registry with lowered upload limits (registry#254), and uploads sized against them.</summary>
[Binding]
public sealed class UploadLimitSteps
{
    private readonly RegistryScenario _scenario;
    private HttpResponseMessage? _response;
    private string _body = "";

    public UploadLimitSteps(RegistryScenario scenario) => _scenario = scenario;

    private RegistryUser Alice => _scenario.User("alice");

    private static Dictionary<string, string> AllLimits(long bytes) => new()
    {
        ["UploadLimits:MemoryRequestBytes"] = bytes.ToString(),
        ["UploadLimits:TranscriptChunkBytes"] = bytes.ToString(),
        ["UploadLimits:SkillRequestBytes"] = bytes.ToString(),
        ["UploadLimits:SkillBulkRequestBytes"] = bytes.ToString(),
        ["UploadLimits:ConfigurationRequestBytes"] = bytes.ToString(),
    };

    [Given("a running registry whose upload limits are all {int} bytes")]
    public Task GivenLowered(int bytes) => _scenario.StartAsync(settings: AllLimits(bytes));

    [Given("a running registry on Kestrel whose upload limits are all {int} bytes")]
    public Task GivenLoweredOnKestrel(int bytes) => _scenario.StartAsync(settings: AllLimits(bytes), kestrel: true);

    [When(@"^alice sends (a [a-z ]+?) of (\d+) KiB$")]
    public Task WhenSends(string upload, int kib) => SendAsync(upload, kib * 1024, withLength: true);

    [When(@"^alice sends (a [a-z ]+?) of (\d+) KiB without a length$")]
    public Task WhenSendsWithoutLength(string upload, int kib) => SendAsync(upload, kib * 1024, withLength: false);

    [Then("it is refused with {int} and a problem of type {string}")]
    public void ThenRefusedWithProblem(int status, string type)
    {
        ThenRefused(status);
        Assert.Equal("application/problem+json", _response!.Content.Headers.ContentType?.MediaType);
        var problem = JsonNode.Parse(_body)!;
        Assert.Equal((status, type), (problem["status"]!.GetValue<int>(), problem["type"]!.GetValue<string>()));
        Assert.Contains("65536", problem["title"]!.GetValue<string>());
    }

    [Then("it is refused with {int}")]
    public void ThenRefused(int status) =>
        Assert.True((int)_response!.StatusCode == status, $"Expected {status}, got {(int)_response.StatusCode}: {_body}");

    [Then("it is taken")]
    public void ThenTaken() =>
        Assert.True(_response!.IsSuccessStatusCode, $"Expected success, got {(int)_response.StatusCode}: {_body}");

    [Then(@"^alice has stored no (a [a-z ]+)$")]
    public async Task ThenStoredNone(string upload)
    {
        var table = upload switch
        {
            "a memory push" => "MemoryFileVersions",
            "a transcript chunk" => "TranscriptChunks",
            "a skill push" or "a bulk skill push" => "SkillVersions",
            "a configuration push" => "ConfigurationVersions",
            "a snapshot push" => "MachineSnapshotVersions",
            _ => throw new ArgumentException($"Unknown upload {upload}."),
        };
        Assert.Equal("0", (await _scenario.QueryAsync($"""SELECT count(*) FROM "{table}" """))[0][0]);
    }

    private async Task SendAsync(string upload, int bytes, bool withLength)
    {
        using var request = upload switch
        {
            "a memory push" => Json("/v1/memory", new JsonObject
            {
                ["machineId"] = await Alice.EnsureMachineAsync(),
                ["project"] = RegistryUser.GitFolder("/home/alice/src/demo", RegistryUser.NewCommit()),
                ["files"] = new JsonArray(new JsonObject { ["path"] = "MEMORY.md", ["content"] = Convert.ToBase64String(Filler(bytes)) }),
            }),
            "a transcript chunk" => await ChunkAsync(bytes),
            "a skill push" => Multipart("/v1/skills", "", bytes),
            "a bulk skill push" => Multipart("/v1/skills/bulk", "probe/", bytes),
            "a configuration push" => Json("/v1/configurations", new JsonObject
            {
                ["name"] = "probe", ["baseVersion"] = 0, ["document"] = Document(bytes),
            }),
            "a snapshot push" => Json("/v1/snapshots", new JsonObject
            {
                ["machineId"] = await Alice.EnsureMachineAsync(), ["harness"] = RegistryUser.Harness, ["document"] = Document(bytes),
            }),
            _ => throw new ArgumentException($"Unknown upload {upload}."),
        };

        // A body that says its length is refused before it is read; one sent chunked has no length to check.
        if (withLength)
            request.Content!.Headers.ContentLength = (await request.Content.ReadAsByteArrayAsync()).Length;
        else
            request.Headers.TransferEncodingChunked = true;
        _response = await Alice.Http.SendAsync(request);
        _body = await _response.Content.ReadAsStringAsync();
    }

    // Letters, so a file reads as text; their count is the size.
    private static byte[] Filler(int bytes) => Encoding.ASCII.GetBytes(new string('x', bytes));

    private static HttpRequestMessage Json(string path, JsonObject body) =>
        new(HttpMethod.Post, path) { Content = new ByteArrayContent(Encoding.UTF8.GetBytes(body.ToJsonString())) { Headers = { ContentType = new MediaTypeHeaderValue("application/json") } } };

    private static HttpRequestMessage Multipart(string path, string prefix, int bytes)
    {
        var form = new MultipartFormDataContent();
        form.Add(new ByteArrayContent(Encoding.UTF8.GetBytes("---\nname: probe\ndescription: An upload limit probe.\n---\nProbe.\n")), "files", prefix + "SKILL.md");
        form.Add(new ByteArrayContent(Filler(bytes)), "files", prefix + "notes.txt");
        return new HttpRequestMessage(HttpMethod.Post, path) { Content = form };
    }

    private static JsonObject Document(int bytes) => new()
    {
        ["format"] = 1,
        ["harness"] = RegistryUser.Harness,
        ["entries"] = new JsonArray(new JsonObject
        {
            ["key"] = "file/notes.txt", ["kind"] = "file", ["content"] = Convert.ToBase64String(Filler(bytes)),
        }),
    };

    private async Task<HttpRequestMessage> ChunkAsync(int bytes)
    {
        var key = Guid.NewGuid().ToString();
        var machineId = await Alice.EnsureMachineAsync();
        var registered = await Alice.Http.PutAsJsonAsync($"/v1/transcripts/{RegistryUser.Harness}/{key}", new
        {
            kind = "session",
            machineId,
            sourcePath = $"/home/alice/.claude/projects/demo/{key}.jsonl",
        });
        Assert.Equal(HttpStatusCode.OK, registered.StatusCode);
        var position = (await registered.Content.ReadFromJsonAsync<JsonObject>())!;

        // One prompt line padded to the size, newline included.
        var shell = Encoding.UTF8.GetByteCount(Alice.PromptLine(key, "").ToJsonString()) + 1;
        var line = Encoding.UTF8.GetBytes(Alice.PromptLine(key, new string('x', bytes - shell)).ToJsonString() + "\n");
        var content = new ByteArrayContent(line) { Headers = { ContentType = new MediaTypeHeaderValue("application/octet-stream") } };
        return new HttpRequestMessage(
            HttpMethod.Post,
            $"/v1/transcripts/{RegistryUser.Harness}/{key}/content?revision={position["revision"]}&offset={position["length"]}&machineId={machineId}")
        {
            Content = content,
        };
    }
}
