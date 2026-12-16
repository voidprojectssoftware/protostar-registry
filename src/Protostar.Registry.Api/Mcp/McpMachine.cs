using System.Security.Claims;
using Microsoft.EntityFrameworkCore;
using OpenIddict.Abstractions;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Sessions;

namespace Protostar.Registry.Api.Mcp;

/// <summary>Lets a request to <c>/mcp</c> name the machine it comes from, with the <see cref="Header"/> header (registry#206).</summary>
/// <remarks>
/// <para>
/// A browser sign-in for <c>/mcp</c> that may write acts as a machine named after its OAuth client
/// (<see cref="Machine.IdForClient"/>, ADR 0007), because a client such as claude.ai has no machine. The protostar CLI does: its
/// <c>protostar mcp</c> proxy signs in through the browser too, and without this every write it made would be attributed to the
/// machine <c>protostar-cli</c> instead of the one that made it, while the same machine's HTTP API calls name it in their body.
/// So a request may name one of its user's registered machines here, and the caller is that machine for this request: its writes,
/// their provenance and its spans carry it. A request without the header keeps the credential's machine, so a connector that
/// sends none (claude.ai) is attributed as before.
/// </para>
/// <para>
/// As on the HTTP API, a credential acts as its user and the user may name any of their machines (ADR 0006), so any credential
/// may send it. A value that is not one of the user's registered machines is answered <c>400</c> with problem
/// <see cref="SessionProblemTypes.UnknownMachine"/>, before any tool runs: a write never falls back silently to another machine.
/// </para>
/// </remarks>
public sealed class McpMachine
{
    /// <summary>The request header that names the caller's machine: a machine id registered with <c>PUT /v1/machines/{machineId}</c>.</summary>
    public const string Header = "Protostar-Machine";

    private readonly RequestDelegate _next;

    public McpMachine(RequestDelegate next) => _next = next;

    public async Task InvokeAsync(HttpContext context, RegistryDbContext db)
    {
        if (!context.Request.Headers.TryGetValue(Header, out var values) || RegistryCaller.From(context.User) is not { } caller)
        {
            await _next(context);
            return;
        }

        if (values.Count != 1 || !Guid.TryParse(values[0], out var machineId) || machineId == Guid.Empty ||
            !await db.Machines.AsNoTracking().AnyAsync(m => m.OwnerId == caller.UserId && m.Id == machineId, context.RequestAborted))
        {
            await Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                type: SessionProblemTypes.UnknownMachine,
                title: $"The {Header} header must name one of your registered machines: register it with PUT /v1/machines/{{machineId}} first.")
                .ExecuteAsync(context);
            return;
        }

        if (machineId != caller.MachineId)
        {
            // Copies of the identities, so the principal the authentication handler returned is left as it was.
            var principal = new ClaimsPrincipal(context.User.Identities.Select(identity => identity.Clone()));
            principal.SetClaim(RegistryCaller.MachineIdClaim, machineId.ToString());
            context.User = principal;
        }

        await _next(context);
    }
}
