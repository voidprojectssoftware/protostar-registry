using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Common;

/// <summary>Captures a push's <see cref="Provenance"/>: the machine's row as it is at push time, and what the client reported.</summary>
/// <remarks>
/// Every module that stores a version calls this once per request, before it stores anything, so a push of many items
/// records the same provenance on each (ADR 0012).
/// </remarks>
public static class PushProvenance
{
    /// <summary>The provenance of a push by <paramref name="caller"/> from <paramref name="machineId"/>.</summary>
    /// <param name="db">The registry database, to read the machine's name and operating system now.</param>
    /// <param name="caller">Who pushes, with the header the push came with.</param>
    /// <param name="machineId">The machine the push names; <c>null</c> when it names none.</param>
    /// <param name="harness">The harness the pushed item belongs to, when the registry knows it better than the client says; <c>null</c> to keep the client's.</param>
    /// <param name="keepSource">False for an item that keeps its source elsewhere (a transcript's own path).</param>
    /// <param name="cancellationToken">Cancels the machine lookup.</param>
    /// <returns>The record, or <c>null</c> when nothing is known.</returns>
    public static async Task<Provenance?> CaptureAsync(
        RegistryDbContext db, RegistryCaller caller, Guid? machineId, CancellationToken cancellationToken, string? harness = null, bool keepSource = true)
    {
        var reported = ReportedProvenance.Parse(caller.ProvenanceHeader);
        if (reported is not null)
        {
            reported = reported.WithHarness(harness);
            if (!keepSource)
                reported = reported.WithoutSource();
        }
        else if (harness is not null)
        {
            reported = new ReportedProvenance(null, null, null, null, null, null, null).WithHarness(harness);
        }

        (string Name, string OperatingSystem)? machine = null;
        if (machineId is { } id && id != Guid.Empty)
        {
            var row = await db.Machines.AsNoTracking()
                .Where(m => m.OwnerId == caller.UserId && m.Id == id)
                .Select(m => new { m.Name, m.OperatingSystem })
                .FirstOrDefaultAsync(cancellationToken);
            if (row is not null)
                machine = (row.Name, row.OperatingSystem);
        }

        return Provenance.Capture(machineId, machine, reported);
    }
}
