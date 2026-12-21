using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json.Nodes;
using AspNet.Security.OAuth.GitHub;
using Microsoft.Extensions.DependencyInjection;
using Protostar.Registry.Api.Identity;

namespace Protostar.Registry.Acceptance.Support;

/// <summary>GitHub's side of a sign-in, in place of the internet: it takes a person's code and gives their profile.</summary>
/// <remarks>
/// Replaces only the network under the GitHub handler. The handler's challenge, state, correlation cookie, callback and claim
/// mapping are the real ones. A person's code and token are their key here, so the profile asked for is always theirs.
/// </remarks>
public sealed class ServedGitHub : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, (long Id, string Login, string Name)> _people = new();

    /// <summary>Makes <paramref name="key"/> a person on GitHub, or changes what GitHub says about them.</summary>
    public void Set(string key, long id, string login, string name) => _people[key] = (id, login, name);

    /// <summary>What GitHub answers a request with instead, or <c>null</c> for its usual answer; it may throw, as an unreachable GitHub does.</summary>
    public Func<HttpRequestMessage, HttpResponseMessage?>? Answer { get; set; }

    /// <summary>Puts this under the registry's GitHub handler.</summary>
    public void AddTo(IServiceCollection services) =>
        services.Configure<GitHubAuthenticationOptions>(AuthEndpoints.GitHubScheme, options => options.BackchannelHttpHandler = this);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        if (Answer?.Invoke(request) is { } instead)
            return instead;

        switch (request.RequestUri!.GetLeftPart(UriPartial.Path))
        {
            case "https://github.com/login/oauth/access_token":
                var form = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                return Json(new JsonObject { ["access_token"] = form["code"].ToString(), ["token_type"] = "bearer", ["scope"] = "read:user,user:email" });

            case "https://api.github.com/user":
                var (id, login, name) = _people[request.Headers.Authorization!.Parameter!];
                return Json(new JsonObject
                {
                    ["id"] = id,
                    ["login"] = login,
                    ["name"] = name,
                    ["avatar_url"] = $"https://avatars.example/{id}",
                    ["html_url"] = $"https://github.com/{login}",
                });

            case "https://api.github.com/user/emails":
                return Json(new JsonArray());

            default:
                return new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private static HttpResponseMessage Json(JsonNode body) => new(HttpStatusCode.OK) { Content = JsonContent.Create(body) };
}
