using System.Text.Json.Nodes;
using ModelContextProtocol.Protocol;
using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Api.Mcp;

/// <summary>Shapes a <see cref="DeleteStep{TFind, TPreview}"/> as a tool result: the preview, what went, or the refusal with the registry's problem type.</summary>
public static class DeleteResult
{
    /// <summary>The tool result of a preview: what the delete would remove and what stays, with the <c>confirm</c> it takes.</summary>
    /// <param name="step">What the delete service answered.</param>
    /// <param name="findRefusal">The resource's refusal of a lookup that found nothing, or several.</param>
    /// <param name="notFound">The resource's problem type for an item that is not there.</param>
    public static CallToolResult Preview<TFind, TPreview>(DeleteStep<TFind, TPreview> step, Func<TFind, CallToolResult> findRefusal, string notFound)
        where TPreview : class =>
        step is { Preview: { } preview, Refusal: DeleteRefusal.None } ? ToolResult.Ok(ToolResult.Node(preview).AsObject()) : Refusal(step, findRefusal, notFound);

    /// <summary>The tool result of a delete: <c>deleted: true</c> and what went, or why nothing changed.</summary>
    public static CallToolResult Deleted<TFind, TPreview>(DeleteStep<TFind, TPreview> step, Func<TFind, CallToolResult> findRefusal, string notFound)
        where TPreview : class
    {
        if (step is not { Preview: { } preview, Refusal: DeleteRefusal.None })
            return Refusal(step, findRefusal, notFound);

        var answer = new JsonObject { ["deleted"] = true };
        foreach (var (name, value) in ToolResult.Node(preview).AsObject())
            answer[name] = value?.DeepClone();
        return ToolResult.Ok(answer);
    }

    private static CallToolResult Refusal<TFind, TPreview>(DeleteStep<TFind, TPreview> step, Func<TFind, CallToolResult> findRefusal, string notFound)
        where TPreview : class => step.Refusal switch
    {
        DeleteRefusal.NotConfirmed => ToolResult.Problem(DeleteProblemTypes.NotConfirmed, step.Message!, StatusCodes.Status400BadRequest),
        DeleteRefusal.NotFound => ToolResult.Problem(notFound, step.Message!, StatusCodes.Status404NotFound),
        DeleteRefusal.NotAllowed or DeleteRefusal.Invalid => ToolResult.Invalid(step.Message!),
        _ => findRefusal(step.Find),
    };
}
