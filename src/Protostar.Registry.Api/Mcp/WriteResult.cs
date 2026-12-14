using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Api.Mcp;

/// <summary>The problem types one resource's writes refuse with, where they differ between skills, agents and memory.</summary>
/// <param name="Stale">The resource's stale problem, as its push answers (<c>stale-skill-version</c>, ...).</param>
/// <param name="NotFound">No such item.</param>
/// <param name="Ambiguous">A name in several scopes; <c>null</c> for memory, whose files are named by project and path.</param>
/// <param name="Exists">A create or rename of a name in use.</param>
/// <param name="Deleted">A create of a deleted name; <c>null</c> for memory, which may create a deleted file again.</param>
/// <param name="Renamed">A create of a renamed-away name; <c>null</c> for memory.</param>
public sealed record WriteProblems(string Stale, string NotFound, string? Ambiguous, string Exists, string? Deleted, string? Renamed);

/// <summary>Shapes a <see cref="ResourceWrite"/> as a tool result: what was stored, or the refusal with the registry's problem type.</summary>
public static class WriteResult
{
    /// <summary>The tool result for <paramref name="write"/>.</summary>
    /// <param name="write">What the write service answered.</param>
    /// <param name="problems">The resource's problem types.</param>
    /// <param name="nameField">The answer's field for <see cref="Written.Name"/>: <c>name</c>, or <c>path</c> for memory.</param>
    public static CallToolResult From(ResourceWrite write, WriteProblems problems, string nameField = "name")
    {
        if (write.Value is { } written)
        {
            var answer = new JsonObject
            {
                [nameField] = written.Name, ["projectId"] = written.ProjectId, ["project"] = written.ProjectName, ["version"] = written.Version,
                ["change"] = written.Change,
            };
            if (written.Id is { } id)
                answer["id"] = id;
            if (write.Message is { } note)
                answer["note"] = note;
            return ToolResult.Ok(answer);
        }

        var message = write.Message!;
        return write.Failure switch
        {
            WriteFailure.Stale => ToolResult.Problem(problems.Stale, message, StatusCodes.Status409Conflict, new JsonObject { ["currentVersion"] = write.CurrentVersion }),
            WriteFailure.Exists => ToolResult.Problem(problems.Exists, message, StatusCodes.Status409Conflict, new JsonObject { ["currentVersion"] = write.CurrentVersion }),
            WriteFailure.NotFound => ToolResult.Problem(problems.NotFound, message, StatusCodes.Status404NotFound,
                write.Candidates.Count == 0 ? null : new JsonObject { ["candidates"] = NameCandidate.Json(write.Candidates) }),
            WriteFailure.Ambiguous when problems.Ambiguous is { } ambiguous => ToolResult.Problem(
                ambiguous, message, StatusCodes.Status409Conflict, new JsonObject { ["candidates"] = NameCandidate.Json(write.Candidates) }),
            WriteFailure.Deleted or WriteFailure.Renamed when (write.Failure == WriteFailure.Deleted ? problems.Deleted : problems.Renamed) is { } removed =>
                ToolResult.Problem(removed, message, StatusCodes.Status409Conflict, new JsonObject { ["lastVersion"] = write.LastVersion, ["renamedTo"] = write.RenamedTo }),
            WriteFailure.UnknownProject => ToolResult.Problem(MemoryProblemTypes.UnknownProject, message, StatusCodes.Status404NotFound, Projects(write.Projects)),
            WriteFailure.AmbiguousProject => ToolResult.Problem(MemoryProblemTypes.AmbiguousProject, message, StatusCodes.Status409Conflict, Projects(write.Projects)),
            WriteFailure.NameChanged => ToolResult.Problem(RedactedEditProblemTypes.NameChanged, message, StatusCodes.Status400BadRequest),
            WriteFailure.Edit => Edit(write.Edit, message),
            WriteFailure.NotCreator => ToolResult.Problem(McpProblemTypes.InvalidArgument, message, StatusCodes.Status403Forbidden),
            WriteFailure.TooLarge => ToolResult.Problem(McpProblemTypes.InvalidArgument, message, StatusCodes.Status413PayloadTooLarge),
            _ => ToolResult.Invalid(message),
        };
    }

    private static CallToolResult Edit(RedactedEditRefusal refusal, string message) => refusal switch
    {
        RedactedEditRefusal.NotFound => ToolResult.Problem(RedactedEditProblemTypes.TextNotFound, message, StatusCodes.Status409Conflict),
        RedactedEditRefusal.Ambiguous => ToolResult.Problem(RedactedEditProblemTypes.TextAmbiguous, message, StatusCodes.Status409Conflict),
        RedactedEditRefusal.TouchesSecret => ToolResult.Problem(RedactedEditProblemTypes.TouchesSecret, message, StatusCodes.Status409Conflict),
        RedactedEditRefusal.Placeholder => ToolResult.Problem(RedactedEditProblemTypes.Placeholder, message, StatusCodes.Status400BadRequest),
        RedactedEditRefusal.WholeContentOverSecret => ToolResult.Problem(RedactedEditProblemTypes.WholeContentOverSecret, message, StatusCodes.Status409Conflict),
        RedactedEditRefusal.NotText => ToolResult.Problem(RedactedEditProblemTypes.NotText, message, StatusCodes.Status400BadRequest),
        _ => ToolResult.Invalid(message),
    };

    /// <summary>The projects a refused project argument could mean: <c>projects</c> as the tools always gave them, and <c>candidates</c> as <c>POST /v1/projects/lookup</c> does.</summary>
    public static JsonObject Projects(IReadOnlyList<ProjectChoice> projects) => new()
    {
        ["projects"] = new JsonArray([.. projects.Select(p => (JsonNode)new JsonObject { ["projectId"] = p.ProjectId, ["project"] = p.Name })]),
        ["candidates"] = Candidates(projects),
    };

    /// <summary>Projects as <c>POST /v1/projects/lookup</c> lists its <c>candidates</c>: <c>{id, name, origin}</c>.</summary>
    public static JsonArray Candidates(IEnumerable<ProjectChoice> projects) =>
        new([.. projects.Select(p => (JsonNode)new JsonObject { ["id"] = p.ProjectId, ["name"] = p.Name, ["origin"] = p.Origin })]);

    /// <summary>The refusal of a project argument that named none of the caller's projects, or several, with the projects to choose from.</summary>
    public static CallToolResult ProjectRefusal(ProjectFind find) => find.Outcome switch
    {
        ProjectFindOutcome.Ambiguous => ToolResult.Problem(MemoryProblemTypes.AmbiguousProject, find.Message!, StatusCodes.Status409Conflict, Projects(find.Choices)),
        ProjectFindOutcome.Unknown => ToolResult.Problem(MemoryProblemTypes.UnknownProject, find.Message!, StatusCodes.Status404NotFound, Projects(find.Choices)),
        _ => ToolResult.Invalid(find.Message!),
    };

    /// <summary>The replacements a tool's <c>edits</c> argument holds, as the write services take them.</summary>
    public static IReadOnlyList<TextReplacement>? Replacements(IReadOnlyList<EditArgument>? edits) =>
        edits?.Select(e => new TextReplacement(e.OldText, e.NewText)).ToList();
}

/// <summary>One replacement as a tool's <c>edits</c> argument carries it.</summary>
/// <param name="OldText">Text from the redacted read, found once in it; it must not cover a <c>[redacted:...]</c> marker.</param>
/// <param name="NewText">What replaces it; empty to delete it.</param>
public sealed record EditArgument(
    [property: System.Text.Json.Serialization.JsonPropertyName("old_text"), System.ComponentModel.Description("Text from what you read, found exactly once in it. It must not cover any part of a [redacted:...] marker.")] string? OldText,
    [property: System.Text.Json.Serialization.JsonPropertyName("new_text"), System.ComponentModel.Description("What replaces it; empty to delete it. It must not contain [redacted:.")] string? NewText);
