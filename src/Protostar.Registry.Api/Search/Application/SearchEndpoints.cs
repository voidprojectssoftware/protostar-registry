using System.ComponentModel;
using System.Security.Claims;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Search;

/// <summary>The search API: find my sessions, memory and custom agents by what they say.</summary>
/// <remarks>Acts on the caller's own data only. The handler stays thin; <see cref="SearchService"/> does the work.</remarks>
public static class SearchEndpoints
{
    private static readonly string SearchDescription =
        $"""
        Searches the text of every session (and subagent) transcript and every memory file backed up from any of your
        machines. One hit per session or memory file, best match first, then most recent.

        `q` uses web search syntax: words are all required, `"quoted words"` must appear as a phrase, `or` gives an
        alternative and `-word` excludes. Matching is by English word stems and ignores case.

        Sessions are searched by what the user typed, the assistant's text replies and the names of the tools it called
        (not tool inputs or results); memory by each file's current version. Known secret patterns (keys, tokens,
        passwords, private keys) are redacted before anything is indexed, so searching for a secret's value finds
        nothing, and a snippet shows a marker such as `[redacted:github-token]` instead. Memory deleted on every machine
        that had it is not searched. A memory hit's `date` is when the version matched was written, not when a machine
        last pulled it: on the machine that sent it, when that machine said so (`memory-written-at`), else when the registry
        stored it.

        Each snippet marks matches between `{SearchService.MatchStart}` and `{SearchService.MatchEnd}`, and keeps the text
        around them verbatim, angle brackets included, except that a `{SearchService.MatchStart}` or `{SearchService.MatchEnd}`
        in the text itself shows as `‹` or `›`, so every marker is a match. No match is an
        empty array, not an error. Content backed up before search existed is indexed in the background after an
        upgrade, so it may take a moment to appear.

        `kind=agent` searches your custom agents instead: each agent's current version, its whole file (front matter
        included), redacted like everything else. An agent hit has `name`, `version` and `description` in place of a
        session's key or a memory file's path, no machine, and `date` is when that version was pushed. Agents are only
        searched with `kind=agent`; without `kind`, a search covers sessions and memory.
        """;

    public static void MapSearchEndpoints(this WebApplication app)
    {
        app.MapGet("/v1/search", SearchAsync)
            .RequireAuthorization(SkillEndpoints.Policy)
            .WithTags(ApiTags.Search)
            .AllowReadOnlyTokens()
            .WithName("Search")
            .WithSummary("Search my sessions, memory and agents")
            .WithDescription(SearchDescription)
            .Produces<SearchHit[]>()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .WithResponseDescription(StatusCodes.Status400BadRequest, $"`q` is missing, empty or over {SearchService.MaxQueryLength} characters, or `kind` is not `session`, `memory` or `agent`.");

        app.MapGet("/v1/secret-patterns", SecretPatterns)
            .RequireAuthorization(SkillEndpoints.Policy)
            .WithTags(ApiTags.Search)
            .AllowReadOnlyTokens()
            .WithName("GetSecretPatterns")
            .WithSummary("The patterns a client holds secret values back with")
            .WithDescription(
                "The secret patterns the registry redacts reads with and checks every incoming configuration with, as data, so a " +
                "client holds values back before upload with the registry's own rules (ADR 0007, protostar-cli#224). `patterns` run " +
                "in order; each is a .NET regular expression (`regex`) with its `RegexOptions` by name (`options`), and replaces what " +
                "it matches, or only its `secretGroup` when that is not null, with `[redacted:<type>]` before the next runs. " +
                "`matchTimeoutMilliseconds` bounds one pattern on one text; text that runs out of time counts as a secret of type " +
                "`unscannable`. `version` changes whenever any pattern does, and only then. Capability `secret-patterns`.")
            .Produces<SecretPatternsResponse>()
            .ProducesProblem(StatusCodes.Status401Unauthorized);
    }

    private static IResult SecretPatterns(ClaimsPrincipal user, SecretPatternService service)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var set = service.List(caller);
        return Results.Ok(new SecretPatternsResponse(
            set.Version, set.MatchTimeoutMilliseconds,
            [.. set.Patterns.Select(p => new SecretPatternResponse(p.Type, p.Regex, p.Options, p.SecretGroup))]));
    }

    private static async Task<IResult> SearchAsync(
        ClaimsPrincipal user, SearchService service, CancellationToken cancellationToken,
        [Description("The words or phrase to search for, in web search syntax.")] string? q = null,
        [Description("`session`, `memory` or `agent`; sessions and memory when absent.")] string? kind = null,
        [Description("Only this project: its name or id, or text its name or origin contains, for example `protostar`.")] string? project = null,
        [Description("The most hits to return, 1 to 100.")] int limit = 20)
    {
        if (RegistryCaller.From(user) is not { } caller)
            return Results.Unauthorized();

        var result = await service.SearchAsync(caller, new SearchQuery(q, kind, project, limit), cancellationToken);
        return result.Hits is { } hits
            ? Results.Ok(hits)
            : Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: result.Problem);
    }
}

/// <summary>The answer of <c>GET /v1/secret-patterns</c>.</summary>
/// <param name="Version">Names this set of patterns; it changes whenever any pattern does.</param>
/// <param name="MatchTimeoutMilliseconds">The longest one pattern may spend on one text before the text counts as unscannable.</param>
/// <param name="Patterns">The patterns, in the order they run.</param>
public sealed record SecretPatternsResponse(string Version, int MatchTimeoutMilliseconds, IReadOnlyList<SecretPatternResponse> Patterns);

/// <summary>One secret pattern.</summary>
/// <param name="Type">The type its marker names, as in <c>[redacted:github-token]</c>.</param>
/// <param name="Regex">The .NET regular expression.</param>
/// <param name="Options">Its <c>RegexOptions</c>, by their .NET names.</param>
/// <param name="SecretGroup">The named group that is the secret; null when the whole match is.</param>
public sealed record SecretPatternResponse(string Type, string Regex, IReadOnlyList<string> Options, string? SecretGroup);
