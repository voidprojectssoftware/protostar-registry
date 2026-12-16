using System.IO.Compression;
using System.Net.Http.Headers;
using Microsoft.EntityFrameworkCore;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;

namespace Protostar.Registry.Api.Telemetry;

/// <summary>Accepts OTLP from a signed-in caller, stamps who sent it, and queues it for the registry's own collector (registry#175).</summary>
/// <remarks>
/// <para>
/// The caller's identity is stamped as resource attributes on every resource of the request: <c>protostar.owner.id</c>, the user,
/// and <c>protostar.machine.id</c>, the machine the credential reports as (an access token's), or the one the
/// <c>Protostar-Machine</c> header names when it is one of the user's registered machines. Whatever the request carried under those
/// keys is removed first (<see cref="OtlpResourceStamp"/>), so the collector can believe them.
/// </para>
/// <para>
/// Checks run cheapest first: is the signal relayed, may this caller send, the caller's rate, the media type and encoding, the size
/// as sent and uncompressed, the machine, the shape. In queue mode the request is answered as soon as its export is queued; the
/// queue never waits, so a slow collector costs a <c>503</c>, never a held request. In inline mode (registry#252) the request
/// forwards the export itself, untraced and bounded by <c>ForwardTimeout</c>, and is answered after, with the same statuses: an
/// export the endpoint refused or did not answer is dropped and counted, as the background forwarder does, and still answered
/// <c>202</c>.
/// </para>
/// </remarks>
public sealed class TelemetryRelayService
{
    private const string Protobuf = "application/x-protobuf";
    private const string Json = "application/json";

    private readonly TelemetryRelay _relay;
    private readonly TelemetryRelayUpstream _upstream;
    private readonly RegistryDbContext _db;

    public TelemetryRelayService(TelemetryRelay relay, TelemetryRelayUpstream upstream, RegistryDbContext db)
    {
        _relay = relay;
        _upstream = upstream;
        _db = db;
    }

    /// <summary>Who may send telemetry through the relay: every signed-in user (owner question 6, ADR 0011 open question 5).</summary>
    /// <remarks>Restricting it, for example to the registry's owner, is a change to this one expression.</remarks>
    internal static bool MaySend(RegistryCaller caller) => caller.UserId != Guid.Empty;

    /// <summary>Accepts one OTLP/HTTP export request from <paramref name="caller"/>.</summary>
    public async Task<TelemetryRelayResult> AcceptAsync(RegistryCaller caller, TelemetryRelayRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TelemetryRelayService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Telemetry).Caller(caller).Signal(TelemetryRelay.SignalName(request.Signal));

        TelemetryRelayResult Refuse(TelemetryRelayFailure failure, string message, TimeSpan? retryAfter = null)
        {
            activity.Refused(failure);
            return new TelemetryRelayResult(failure, message, null, retryAfter);
        }

        if (!_relay.Offers(request.Signal))
            return Refuse(TelemetryRelayFailure.NotOffered,
                $"This registry does not relay {TelemetryRelay.SignalName(request.Signal)}: it has no OTLP/HTTP endpoint for them.");
        if (!MaySend(caller))
            return Refuse(TelemetryRelayFailure.NotAllowed, "This registry relays telemetry only from its owner.");
        if (!_relay.TryAcquire(caller, out var retryAfter))
            return Refuse(TelemetryRelayFailure.RateLimited, "Too many telemetry requests from this caller; send fewer, larger batches.", retryAfter ?? TimeSpan.FromMinutes(1));

        var contentType = MediaTypeHeaderValue.TryParse(request.ContentType, out var parsed) ? parsed.MediaType?.ToLowerInvariant() : null;
        if (contentType is not (Protobuf or Json))
            return Refuse(TelemetryRelayFailure.UnsupportedFormat, $"Send OTLP as {Protobuf} or {Json}.");
        var encoding = request.ContentEncoding?.Trim().ToLowerInvariant();
        if (encoding is not (null or "" or "identity" or "gzip"))
            return Refuse(TelemetryRelayFailure.UnsupportedFormat, "Send OTLP uncompressed or with Content-Encoding: gzip.");

        var max = _relay.MaxRequestBytes;
        var tooLarge = $"A telemetry request may hold at most {max} bytes, as sent and uncompressed.";
        if (request.ContentLength > max)
            return Refuse(TelemetryRelayFailure.TooLarge, tooLarge);
        var body = await ReadAsync(request.Body, max, cancellationToken);
        if (body is null)
            return Refuse(TelemetryRelayFailure.TooLarge, tooLarge);
        activity.Bytes(body.Length);
        if (encoding == "gzip")
        {
            try
            {
                await using var gzip = new GZipStream(new MemoryStream(body), CompressionMode.Decompress);
                body = await ReadAsync(gzip, max, cancellationToken);
            }
            catch (InvalidDataException)
            {
                return Refuse(TelemetryRelayFailure.Invalid, "The body is not valid gzip.");
            }

            if (body is null)
                return Refuse(TelemetryRelayFailure.TooLarge, tooLarge);
        }

        Guid? machineId = caller.MachineId;
        if (request.Machine is not null)
        {
            if (!Guid.TryParse(request.Machine, out var named) || named == Guid.Empty ||
                !await _db.Machines.AsNoTracking().AnyAsync(m => m.OwnerId == caller.UserId && m.Id == named, cancellationToken))
            {
                return Refuse(TelemetryRelayFailure.UnknownMachine,
                    "The Protostar-Machine header must name one of your registered machines: register it with PUT /v1/machines/{machineId} first.");
            }

            machineId = named;
        }

        List<KeyValuePair<string, string?>> stamps =
        [
            new(ProtostarAttributes.OwnerId, caller.UserId.ToString()),
            new(ProtostarAttributes.MachineId, machineId?.ToString()),
        ];
        byte[] stamped;
        int resources;
        var stampedOk = contentType == Protobuf
            ? OtlpResourceStamp.TryStampProtobuf(body, stamps, out stamped, out resources)
            : OtlpResourceStamp.TryStampJson(body, request.Signal == OtlpSignal.Traces ? "resourceSpans" : "resourceLogs", stamps, out stamped, out resources);
        if (!stampedOk)
            return Refuse(TelemetryRelayFailure.Invalid, $"The body is not an OTLP {TelemetryRelay.SignalName(request.Signal)} export request in {contentType}.");
        activity.Items(resources);

        if (resources > 0)
        {
            var export = new TelemetryExport(request.Signal, contentType, stamped);
            if (_relay.Mode == TelemetryRelayMode.Inline)
            {
                // The caller is answered 202 either way, so a dropped forward is an attribute here, not an Error; its log line has the exception.
                if (await _upstream.ForwardAsync(export, null, cancellationToken) is { } dropped)
                    activity?.SetTag(ProtostarAttributes.TelemetryDropReason, dropped);
            }
            else if (!_relay.TryEnqueue(export))
            {
                return Refuse(TelemetryRelayFailure.QueueFull, "The relay's queue is full and this export was dropped; try again shortly.", TimeSpan.FromSeconds(5));
            }
        }

        activity.Outcome(ProtostarOutcome.Ok);
        return new TelemetryRelayResult(TelemetryRelayFailure.None, null, contentType, null);
    }

    // The whole stream, or null as soon as it passes max bytes.
    private static async Task<byte[]?> ReadAsync(Stream stream, int max, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await stream.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > max)
                return null;
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }
}

/// <summary>One OTLP/HTTP export request as it arrived.</summary>
/// <param name="Signal">The signal its path names.</param>
/// <param name="ContentType">Its <c>Content-Type</c>.</param>
/// <param name="ContentEncoding">Its <c>Content-Encoding</c>, if any.</param>
/// <param name="ContentLength">Its <c>Content-Length</c>, when sent.</param>
/// <param name="Machine">Its <c>Protostar-Machine</c> header, when sent; an empty string when sent more than once.</param>
/// <param name="Body">The body, read by the service.</param>
public sealed record TelemetryRelayRequest(OtlpSignal Signal, string? ContentType, string? ContentEncoding, long? ContentLength, string? Machine, Stream Body);

/// <summary>Why the relay refused a request.</summary>
public enum TelemetryRelayFailure
{
    /// <summary>Accepted.</summary>
    None,

    /// <summary>The registry does not relay this signal (<c>404</c>).</summary>
    NotOffered,

    /// <summary>This caller may not send telemetry (<c>403</c>).</summary>
    NotAllowed,

    /// <summary>The caller sent too many requests this minute (<c>429</c>).</summary>
    RateLimited,

    /// <summary>Not <c>application/x-protobuf</c> or <c>application/json</c>, or an encoding other than gzip (<c>415</c>).</summary>
    UnsupportedFormat,

    /// <summary>Larger than the limit as sent or uncompressed (<c>413</c>).</summary>
    TooLarge,

    /// <summary>Not an OTLP export request, or not valid gzip (<c>400</c>).</summary>
    Invalid,

    /// <summary><c>Protostar-Machine</c> names none of the user's machines (<c>400</c>).</summary>
    UnknownMachine,

    /// <summary>The queue was full and the export was dropped (<c>503</c>).</summary>
    QueueFull,
}

/// <summary>What became of an export request.</summary>
/// <param name="Failure"><see cref="TelemetryRelayFailure.None"/> when accepted.</param>
/// <param name="Message">Why it was refused, for people.</param>
/// <param name="ContentType">When accepted, the media type to answer in.</param>
/// <param name="RetryAfter">When to try again, for <c>429</c> and <c>503</c>.</param>
public sealed record TelemetryRelayResult(TelemetryRelayFailure Failure, string? Message, string? ContentType, TimeSpan? RetryAfter);
