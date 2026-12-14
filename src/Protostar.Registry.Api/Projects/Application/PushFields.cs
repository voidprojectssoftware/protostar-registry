using System.Globalization;
using System.Text.Json;

namespace Protostar.Registry.Api.Projects;

/// <summary>The optional fields a skill or agent push carries beside its files, as the client sent them.</summary>
/// <remarks>
/// Read here, in one place for both pushes, rather than bound as typed values by each face: a malformed number bound as
/// <c>int?</c> fails inside ASP.NET Core as an unhandled exception instead of a refusal the client can read. Each field is
/// absent when blank, which is what a client from before the field sends.
/// </remarks>
/// <param name="Project">JSON <see cref="ProjectFolderRequest"/>: the project folder a project skill or agent lives in.</param>
/// <param name="BaseVersion">The version the pushed copy was last synced from, 0 when it never synced one.</param>
/// <param name="MachineId">The pushing machine's id.</param>
public sealed record PushFields(string? Project, string? BaseVersion, string? MachineId)
{
    private static readonly JsonSerializerOptions ProjectJson = new(JsonSerializerDefaults.Web);

    /// <summary>The fields read, or the refusal of the first that is malformed (checked in the order base version, machine, project).</summary>
    /// <remarks>
    /// <see cref="ReadPushFields.PushedFrom"/> falls back to the project folder's machine, so an older client's project pushes are
    /// attributed too.
    /// </remarks>
    public (ReadPushFields? Fields, string? Problem) Read()
    {
        int? baseVersion = null;
        if (Blank(BaseVersion) is { } text)
        {
            if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
                return (null, "baseVersion must be 0 or a version number.");
            baseVersion = number;
        }

        Guid? machineId = null;
        if (Blank(MachineId) is { } machine)
        {
            if (!Guid.TryParse(machine, out var id) || id == Guid.Empty)
                return (null, "machineId must be the pushing machine's id, a GUID.");
            machineId = id;
        }

        ProjectFolderRequest? folder = null;
        if (Blank(Project) is { } json && !TryReadProject(json, out folder))
            return (null, "The project field must be JSON: {\"machineId\": \"<guid>\", \"facts\": {...}}.");

        return (new ReadPushFields(folder, baseVersion, machineId ?? folder?.MachineId), null);
    }

    private static bool TryReadProject(string json, out ProjectFolderRequest? project)
    {
        try
        {
            project = JsonSerializer.Deserialize<ProjectFolderRequest>(json, ProjectJson);
            return project is { Facts: not null } && project.MachineId != Guid.Empty;
        }
        catch (JsonException)
        {
            project = null;
            return false;
        }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;
}

/// <summary>A push's <see cref="PushFields"/>, read.</summary>
/// <param name="Project">The project folder; <c>null</c> for a global skill or personal agent.</param>
/// <param name="BaseVersion">The base version; <c>null</c> when the client does not say.</param>
/// <param name="PushedFrom">The machine the push came from; <c>null</c> when neither field names one.</param>
public sealed record ReadPushFields(ProjectFolderRequest? Project, int? BaseVersion, Guid? PushedFrom);
