namespace Protostar.Registry.Api.Common;

/// <summary>The rule a delete through MCP is held to (ADR 0007): it names the item in full, never by a prefix or a near miss.</summary>
/// <remarks>
/// An agent cannot answer a question on a terminal, so the confirmation is an argument it fills in: <c>confirm</c>, equal to
/// the item's full name (with its project for a project's item), the memory file's path, or the session's whole id. That is
/// the same bar <c>protostar sessions delete --yes</c> sets with a short id. The preview of a delete names the value.
/// </remarks>
public static class DeleteConfirmation
{
    /// <summary>The full name of a skill or agent as <c>confirm</c> must give it: its name, after its project's name for a project's item.</summary>
    /// <param name="name">The item's name.</param>
    /// <param name="projectName">Its project's name; <c>null</c> for a global skill or personal agent.</param>
    public static string FullName(string name, string? projectName) => projectName is null ? name : $"{projectName}/{name}";

    /// <summary>Why <paramref name="confirm"/> does not confirm deleting the item named <paramref name="fullName"/>, or <c>null</c> when it does.</summary>
    /// <param name="fullName">The item's full name, as the preview's <c>confirm</c> gives it.</param>
    /// <param name="confirm">What the caller gave.</param>
    /// <param name="ignoreCase">Compare ignoring case, as a session id is (the CLI's <c>--yes</c> does).</param>
    /// <remarks>Nothing is trimmed: the item is named exactly or not at all. A prefix gets its own message, since it is the near miss the rule is for.</remarks>
    public static string? Problem(string fullName, string? confirm, bool ignoreCase = false)
    {
        var comparison = ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.IsNullOrEmpty(confirm))
            return $"Not deleted: confirm is required, and must be '{fullName}' in full. Nothing changed.";
        if (string.Equals(confirm, fullName, comparison))
            return null;
        return fullName.StartsWith(confirm, comparison)
            ? $"Not deleted: confirm '{confirm}' is only the start of '{fullName}'. A delete names the item in full. Nothing changed."
            : $"Not deleted: confirm '{confirm}' is not '{fullName}', the item this call names. Nothing changed.";
    }
}

/// <summary>Why a delete preview or a confirmed delete stopped, beyond the item's own lookup refusing it.</summary>
public enum DeleteRefusal
{
    None,

    /// <summary>The item is not there (any more): found by its lookup but gone, or a file the project does not have.</summary>
    NotFound,

    /// <summary><c>confirm</c> did not name the item in full; <see cref="DeleteConfirmation.Problem"/> says why.</summary>
    NotConfirmed,

    /// <summary>The item cannot be deleted on its own, such as a subagent, which goes with its session.</summary>
    NotAllowed,

    /// <summary>An argument is malformed.</summary>
    Invalid,
}

/// <summary>A delete preview, or a confirmed delete, of one item: how it was looked up, what goes, or why it stopped.</summary>
/// <typeparam name="TFind">The resource's lookup, whose refusal stands when <see cref="Preview"/> is <c>null</c> and <see cref="Refusal"/> is <see cref="DeleteRefusal.None"/>.</typeparam>
/// <typeparam name="TPreview">What the delete removes and what stays.</typeparam>
/// <param name="Find">How the item was looked up.</param>
/// <param name="Preview">What goes (for a preview) or went (for a delete that happened).</param>
/// <param name="Refusal">Why it stopped after the lookup found the item.</param>
/// <param name="Message">Says why, for a refusal.</param>
public sealed record DeleteStep<TFind, TPreview>(TFind Find, TPreview? Preview, DeleteRefusal Refusal = DeleteRefusal.None, string? Message = null)
    where TPreview : class
{
    /// <summary>The lookup refused: its own outcome and message say why.</summary>
    public static DeleteStep<TFind, TPreview> NotFound(TFind find) => new(find, null);

    /// <summary>Stopped after the lookup, for <paramref name="refusal"/>.</summary>
    public static DeleteStep<TFind, TPreview> Refused(TFind find, DeleteRefusal refusal, string message) => new(find, null, refusal, message);
}

/// <summary>Problem <c>type</c> URIs of a delete through MCP.</summary>
public static class DeleteProblemTypes
{
    /// <summary><c>confirm</c> was missing, a prefix, or another name (status <c>400</c>); nothing changed.</summary>
    public const string NotConfirmed = "https://protostar.dev/problems/delete-not-confirmed";
}

/// <summary>Shapes a delete preview as the HTTP API answers it: <c>200</c> with the preview, or the refusal as problem details.</summary>
public static class DeletePreviewResults
{
    /// <summary>The HTTP answer for <paramref name="step"/>.</summary>
    /// <param name="step">What the delete service answered.</param>
    /// <param name="findRefusal">The resource's answer to a lookup that found nothing.</param>
    /// <param name="notFound">The resource's problem type for an item that is not there.</param>
    public static IResult From<TFind, TPreview>(DeleteStep<TFind, TPreview> step, Func<TFind, IResult> findRefusal, string notFound)
        where TPreview : class => step switch
    {
        { Preview: { } preview, Refusal: DeleteRefusal.None } => Results.Ok(preview),
        { Refusal: DeleteRefusal.NotFound } => Results.Problem(statusCode: StatusCodes.Status404NotFound, title: step.Message, type: notFound),
        { Refusal: DeleteRefusal.None } => findRefusal(step.Find),
        _ => Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: step.Message),
    };
}
