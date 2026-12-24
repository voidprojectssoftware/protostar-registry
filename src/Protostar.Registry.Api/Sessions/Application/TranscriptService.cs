using System.Diagnostics;
using System.Buffers;
using System.Security.Cryptography;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Npgsql;
using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Identity;
using Protostar.Registry.Api.Infrastructure;
using Protostar.Registry.Api.Projects;
using Protostar.Registry.Api.Search;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Sessions;

/// <summary>Application service for backing up and reading machines' transcripts.</summary>
/// <remarks>
/// Owns lookups, transactions and blob I/O; the append rules live on <see cref="Transcript"/>. Every
/// operation is scoped to <c>ownerId</c>, the authenticated caller, so one user can never reach another's
/// machines or transcripts.
/// </remarks>
public sealed class TranscriptService
{
    private readonly RegistryDbContext _db;
    private readonly IBlobStore _blobs;
    private readonly TranscriptProjects _projects;
    private readonly IDomainEventDispatcher _events;
    private readonly CompactionQueue _compaction;
    private readonly ILogger<TranscriptService> _logger;
    private readonly int _maxSentChunkBytes;

    public TranscriptService(
        RegistryDbContext db, IBlobStore blobs, TranscriptProjects projects, IDomainEventDispatcher events, CompactionQueue compaction,
        ILogger<TranscriptService> logger, IOptions<UploadLimitOptions> uploads)
    {
        _maxSentChunkBytes = uploads.Value.TranscriptChunkBytes;
        _db = db;
        _blobs = blobs;
        _projects = projects;
        _events = events;
        _compaction = compaction;
        _logger = logger;
    }

    /// <summary>Registers <paramref name="machineId"/>, or refreshes its details. Returns the machine and whether it was new.</summary>
    /// <remarks>
    /// Safe to call concurrently for the same new id: exactly one caller's insert lands, and every other caller
    /// refreshes the row that insert created, so all of them succeed with that one row. The all-zeros id is
    /// refused as invalid.
    /// </remarks>
    public async Task<TranscriptResult<(Machine Machine, bool Created)>> RegisterMachineAsync(
        RegistryCaller caller, Guid machineId, string name, string operatingSystem, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Machine).Caller(caller).Machine(machineId);
        try
        {
            var result = await RegisterMachineCoreAsync(caller, machineId, name, operatingSystem, cancellationToken);
            if (result.Failure == TranscriptFailure.None)
                activity.ResourceId(machineId).Outcome(result.Value.Created ? ProtostarOutcome.Created : ProtostarOutcome.Ok);
            else
                activity.Refused(result.Failure);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<(Machine Machine, bool Created)>> RegisterMachineCoreAsync(
        RegistryCaller caller, Guid machineId, string name, string operatingSystem, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        var now = DateTimeOffset.UtcNow;
        var machine = await FindMachineAsync(ownerId, machineId, cancellationToken);
        if (machine is null)
        {
            Machine registered;
            try
            {
                registered = Machine.Register(machineId, ownerId, name, operatingSystem, now);
            }
            catch (MachineIdMissingException ex)
            {
                return TranscriptResult<(Machine, bool)>.Invalid(ex.Message);
            }

            if (await InsertIfAbsentAsync(registered, cancellationToken))
                return TranscriptResult<(Machine, bool)>.Ok((registered, true));

            // Another request registered this id between our read and our insert: refresh its row instead.
            machine = (await FindMachineAsync(ownerId, machineId, cancellationToken))!;
        }

        machine.Update(name, operatingSystem);
        await _db.SaveChangesAsync(cancellationToken);
        return TranscriptResult<(Machine, bool)>.Ok((machine, false));
    }

    // Inserts the machine unless its (owner, id) row already exists; true when this call inserted it. ON CONFLICT
    // makes the lost race a no-op instead of a unique violation that EF would log as an error. The column list
    // repeats MachineConfiguration's mapping; a mismatch fails every first registration, not silently.
    private async Task<bool> InsertIfAbsentAsync(Machine machine, CancellationToken cancellationToken) =>
        await _db.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "Machines" ("OwnerId", "Id", "Name", "OperatingSystem", "RegisteredAt", "LastSeenAt")
            VALUES ({machine.OwnerId}, {machine.Id}, {machine.Name}, {machine.OperatingSystem}, {machine.RegisteredAt}, {machine.LastSeenAt})
            ON CONFLICT ("OwnerId", "Id") DO NOTHING
            """,
            cancellationToken) == 1;

    /// <summary>Registers a transcript, or refreshes where it lives, and files it under its project. Returns its current position.</summary>
    /// <remarks>
    /// With <see cref="RegisterTranscriptRequest.Project"/> facts the transcript is filed under the project they
    /// resolve to, replacing any earlier filing. Without them, a transcript whose working directory is already
    /// known from its lines but that was never filed gets a machine-and-folder project.
    /// </remarks>
    public async Task<TranscriptResult<Transcript>> RegisterTranscriptAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, RegisterTranscriptRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller).Machine(request.MachineId);
        try
        {
            return Record(activity, await RegisterTranscriptCoreAsync(caller, harnessRaw, keyRaw, request, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<Transcript>> RegisterTranscriptCoreAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, RegisterTranscriptRequest request, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (!TryIdentify(harnessRaw, keyRaw, out var harness, out var key, out var invalid))
            return invalid!;

        TranscriptKey? parentKey = null;
        if (request.Kind == TranscriptKind.Subagent && !TranscriptKey.TryCreate(request.ParentKey, out parentKey))
            return TranscriptResult<Transcript>.Invalid("A subagent transcript needs a valid parentKey.");

        if (request.Project?.Problem() is { } badFacts)
            return TranscriptResult<Transcript>.Invalid(badFacts);

        // A subagent is covered by its session's marker, which it names as its parent.
        var session = parentKey ?? key;
        if (await IsDeletedAsync(ownerId, harness, session, cancellationToken))
            return TranscriptResult<Transcript>.Deleted();

        if (!await _db.Machines.AnyAsync(m => m.OwnerId == ownerId && m.Id == request.MachineId, cancellationToken))
            return TranscriptResult<Transcript>.UnknownMachine($"Machine {request.MachineId} is not registered. Register it with PUT /v1/machines/{{machineId}} first.");

        // Resolve first: resolution saves any new project and may reset the change tracker on a race.
        var filing = request.Project is { } facts
            ? await _projects.ResolveAsync(ownerId, request.MachineId, facts, facts.WorkingDirectory, cancellationToken)
            : ((ProjectResolution Resolution, ProjectIdentity Identity)?)null;

        var provenance = await PushProvenance.CaptureAsync(_db, caller, request.MachineId, cancellationToken, harness.Value, keepSource: false);
        var now = DateTimeOffset.UtcNow;
        var transcript = await FindAsync(ownerId, harness, key, cancellationToken);
        var created = transcript is null;
        if (transcript is null)
        {
            transcript = Transcript.Register(ownerId, harness, key, request.Kind, parentKey, request.MachineId, request.SourcePath, request.Metadata?.GetRawText(), now, provenance);
            _db.Transcripts.Add(transcript);
        }
        else if (transcript.Kind != request.Kind)
        {
            return TranscriptResult<Transcript>.Conflict($"This transcript is already registered as a {transcript.Kind.ToString().ToLowerInvariant()}.");
        }
        else
        {
            transcript.Describe(request.MachineId, request.SourcePath, request.Metadata?.GetRawText(), now, provenance);
        }

        if (filing is { } filed)
            transcript.FileUnder(filed.Resolution.ProjectId, filed.Identity, request.Project!.ToJson(), now);

        await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);

        // A delete that committed between the check above and this insert did not see the new row: take it back out.
        if (created && await IsDeletedAsync(ownerId, harness, session, cancellationToken))
        {
            await _db.Transcripts.Where(t => t.Id == transcript.Id).ExecuteDeleteAsync(cancellationToken);
            return TranscriptResult<Transcript>.Deleted();
        }

        if (filing is null)
            await FileByWorkingDirectoryAsync(transcript, cancellationToken);
        return TranscriptResult<Transcript>.Ok(transcript);
    }

    /// <summary>Appends one chunk to a registered transcript.</summary>
    /// <remarks>
    /// <c>body</c> is the chunk, compressed as <c>contentEncoding</c> says: <c>gzip</c>, <c>zstd</c>, or none (or <c>identity</c>)
    /// for raw bytes; any other encoding is refused. Whatever it arrived as, the chunk is stored as zstd
    /// (<see cref="ChunkCodec"/>), keeping a zstd body's own bytes. <c>sessionEnded</c> is the <c>Protostar-Session-Ended</c>
    /// header: <c>true</c> says the session ended with this chunk, <c>false</c> or none that it may go on; anything else is
    /// refused. Once the chunk is saved, a session that ended, or one whose revision now has enough loose chunks
    /// (<see cref="ChunkCompactionPolicy.IsDue"/>), is queued for compaction, which runs off the request. When <c>expectedSha256</c> is given,
    /// the uncompressed chunk must hash to it. Only another append moving the position fails it as a mismatch; an
    /// update that leaves the position alone (a rebuilt summary from <see cref="TranscriptReprocessor"/>, a refiling)
    /// is retried against the updated row, so the chunk is never lost to it.
    /// </remarks>
    public async Task<TranscriptResult<Transcript>> AppendAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, int revision, long offset, Guid machineId,
        Stream body, string? contentEncoding, string? expectedSha256, string? sessionEnded, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller).Machine(machineId);
        try
        {
            return Record(activity, await AppendCoreAsync(caller, harnessRaw, keyRaw, revision, offset, machineId, body, contentEncoding, expectedSha256, sessionEnded, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<Transcript>> AppendCoreAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, int revision, long offset, Guid machineId,
        Stream body, string? contentEncoding, string? expectedSha256, string? sessionEnded, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (!TryIdentify(harnessRaw, keyRaw, out var harness, out var key, out var invalid))
            return invalid!;
        if (!TryReadBodyEncoding(contentEncoding, out var bodyEncoding))
            return TranscriptResult<Transcript>.Invalid("Content-Encoding must be gzip or zstd, or absent for raw bytes.");
        if (!bool.TryParse(sessionEnded ?? "false", out var ended))
            return TranscriptResult<Transcript>.Invalid("Protostar-Session-Ended must be true or false.");

        var transcript = await FindAsync(ownerId, harness, key, cancellationToken);
        if (transcript is null)
            return await MissingAsync<Transcript>(ownerId, harness, key, cancellationToken);

        var machine = await FindMachineAsync(ownerId, machineId, cancellationToken);
        if (machine is null)
            return TranscriptResult<Transcript>.UnknownMachine($"Machine {machineId} is not registered.");

        // Check the position before storing anything, so a stale client leaves no orphaned blob behind.
        if (!transcript.AcceptsChunkAt(revision, offset))
            return TranscriptResult<Transcript>.Mismatch(transcript);

        byte[] raw;
        byte[] stored;
        try
        {
            (raw, stored) = await ReadChunkAsync(body, bodyEncoding, _maxSentChunkBytes, cancellationToken);
        }
        catch (InvalidDataException ex)
        {
            return TranscriptResult<Transcript>.Invalid(ex.Message);
        }
        catch (ChunkTooLargeException)
        {
            return TranscriptResult<Transcript>.TooLarge(_maxSentChunkBytes < Transcript.MaxChunkBytes
                ? $"A chunk may be at most {_maxSentChunkBytes} bytes as sent and {Transcript.MaxChunkBytes} bytes uncompressed."
                : $"A chunk may hold at most {Transcript.MaxChunkBytes} bytes uncompressed.");
        }

        if (expectedSha256 is not null &&
            !string.Equals(Convert.ToHexStringLower(SHA256.HashData(raw)), expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return TranscriptResult<Transcript>.Invalid("The chunk does not match its X-Content-SHA256 header; it was corrupted in transit.");
        }

        // A chunk that ends a line an earlier chunk left unfinished is read with the stored start of that line (ADR 0024).
        ChunkLines? lines = null;
        if (transcript.CarriedLineFor(revision, raw) is { } carriedRange)
            lines = await ReadCarriedLinesAsync(transcript, carriedRange, raw, cancellationToken);

        var blobKey = TranscriptChunk.NewBlobKey(ownerId, transcript.Id, revision, offset, ChunkCodec.WriteEncoding);
        var now = DateTimeOffset.UtcNow;
        var parser = TranscriptParsers.For(harness);
        var outcome = transcript.Append(revision, offset, raw, blobKey, ChunkCodec.WriteEncoding, stored.Length, machineId, parser, now, lines);
        if (outcome.Expected is not null)
            return TranscriptResult<Transcript>.Mismatch(transcript);
        if (outcome.Error is { } error)
            return TranscriptResult<Transcript>.Invalid(error);

        await _blobs.PutAsync(blobKey, stored, cancellationToken);
        for (var attempt = 1; ; attempt++)
        {
            _db.TranscriptChunks.Add(outcome.Chunk!);
            machine.Seen(now);

            try
            {
                await _db.SaveChangesRacingAndDispatchAsync(_events, cancellationToken);
                break;
            }
            catch (Exception ex) when (ex is DbUpdateConcurrencyException || ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                _db.ChangeTracker.Clear();
                var current = await FindAsync(ownerId, harness, key, cancellationToken);
                if (current is null)
                    return await MissingAsync<Transcript>(ownerId, harness, key, cancellationToken);

                // The row changed but the chunk is still in position, so no append got in first: another writer (the
                // reprocessor saving a rebuilt summary, a refiling) updated it. Apply the chunk to the row as it is now.
                if (ex is DbUpdateConcurrencyException && attempt < MaxAppendAttempts && current.AcceptsChunkAt(revision, offset) &&
                    await FindMachineAsync(ownerId, machineId, cancellationToken) is { } reloaded)
                {
                    (transcript, machine) = (current, reloaded);
                    outcome = transcript.Append(revision, offset, raw, blobKey, ChunkCodec.WriteEncoding, stored.Length, machineId, parser, now, lines);
                    continue;
                }

                // Another append to the same transcript won the race; report where it left things.
                return TranscriptResult<Transcript>.Mismatch(current);
            }
        }

        await FileByWorkingDirectoryAsync(transcript, cancellationToken);
        await QueueCompactionAsync(transcript, ended, cancellationToken);
        return TranscriptResult<Transcript>.Ok(transcript);
    }

    // The whole lines of a chunk that ends a carried line: the line's stored bytes, read from the chunks that hold them, then
    // the chunk. Memory is one stored chunk and the line, slimmed past LineAssembler.MaxWholeLineBytes, however long it is.
    private async Task<ChunkLines> ReadCarriedLinesAsync(
        Transcript transcript, (long Start, long End) range, byte[] raw, CancellationToken cancellationToken)
    {
        var (start, end) = range;
        var revision = transcript.Revision;
        var holding = await _db.TranscriptChunks.AsNoTracking()
            .Where(c => c.TranscriptId == transcript.Id && c.Revision == revision && c.Offset < end && c.Offset + c.Length > start)
            .OrderBy(c => c.Offset)
            .ToListAsync(cancellationToken);
        var carried = new LineAssembler();
        await TranscriptLineReader.CarryAsync(new StoredChunkReader(_blobs, _db), holding, start, end, carried, cancellationToken);
        return TranscriptLines.Advance(carried, raw, new ArrayBufferWriter<byte>());
    }

    /// <summary>Records that a transcript's session ended, with no chunk to carry the news, and queues it for compaction.</summary>
    /// <remarks>
    /// The <c>Protostar-Session-Ended</c> header rides an append, but a session often ends with nothing new to append: the
    /// last turn's push already sent it (registry#221). This queues the transcript exactly as the header does, off the
    /// request. It changes no row, so it is idempotent: a repeat, or a transcript with nothing to compact, costs a dequeue.
    /// A transcript the caller does not own, or a harness or key that is not valid, is not found.
    /// </remarks>
    public async Task<TranscriptResult<Guid>> EndedAsync(RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var result = Record(activity, await EndedCoreAsync(caller, harnessRaw, keyRaw, cancellationToken));
            if (result.Failure == TranscriptFailure.None)
                activity.ResourceId(result.Value);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<Guid>> EndedCoreAsync(RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (!HarnessId.TryCreate(harnessRaw, out var harness) || !TranscriptKey.TryCreate(keyRaw, out var key))
            return TranscriptResult<Guid>.NotFound();

        var id = await _db.Transcripts.AsNoTracking()
            .Where(t => t.OwnerId == ownerId && t.Harness == harness && t.Key == key)
            .Select(t => (Guid?)t.Id)
            .FirstOrDefaultAsync(cancellationToken);
        if (id is not { } transcriptId)
            return TranscriptResult<Guid>.NotFound();

        // A full queue drops the id; startup recovery or the next due append finds the transcript (ADR 0014).
        _compaction.Enqueue(transcriptId);
        return TranscriptResult<Guid>.Ok(transcriptId);
    }

    // After an append commits: a session that ended is compacted now; one still going, once its revision has enough loose
    // chunks, those alone in their blobs. A duplicate signal, or a session with nothing to merge, costs a dequeue. The
    // append has committed, so a failure here is logged and never answered: recovery at start finds what it missed.
    private async Task QueueCompactionAsync(Transcript transcript, bool ended, CancellationToken cancellationToken)
    {
        try
        {
            if (ended || await IsDueAsync(transcript, cancellationToken))
                _compaction.Enqueue(transcript.Id);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.CompactionNotQueued(ex, transcript.Id);
        }
    }

    private async Task<bool> IsDueAsync(Transcript transcript, CancellationToken cancellationToken)
    {
        var loose = await _db.TranscriptChunks.AsNoTracking()
            .Where(c => c.TranscriptId == transcript.Id && c.Revision == transcript.Revision && c.Encoding == ChunkEncoding.Zstd
                && !_db.TranscriptChunks.Any(o => o.BlobKey == c.BlobKey && o.Id != c.Id))
            .GroupBy(c => 1)
            .Select(g => new { Chunks = g.Count(), Bytes = g.Sum(c => (long)c.Length) })
            // Single, not First (registry#335): grouping by a constant gives one row or none, and First over the grouped query is a First
            // with no filter or order, which EF warns about at every append.
            .SingleOrDefaultAsync(cancellationToken);
        return loose is not null && ChunkCompactionPolicy.IsDue(loose.Chunks, loose.Bytes);
    }

    // How many times an append is saved when only a non-append update gets in its way. One retry is what a
    // reprocessed summary needs; a few more cover refilings landing at the same moment, without looping forever.
    private const int MaxAppendAttempts = 4;

    // A transcript the client sent no facts for is filed by the working directory its lines recorded, once
    // they have recorded one, as a machine-and-folder project. Runs after the caller's save, because resolving
    // may save a new project of its own.
    private async Task FileByWorkingDirectoryAsync(Transcript transcript, CancellationToken cancellationToken)
    {
        if (transcript.ProjectId is not null || transcript.Summary.WorkingDirectory is not { } directory)
            return;

        var (resolution, identity) = await _projects.ResolveAsync(transcript.OwnerId, transcript.MachineId, null, directory, cancellationToken);
        var tracked = await FindAsync(transcript.OwnerId, transcript.Harness, transcript.Key, cancellationToken);
        tracked!.FileUnder(resolution.ProjectId, identity, null, DateTimeOffset.UtcNow);
        await _db.SaveChangesAndDispatchAsync(_events, cancellationToken);
    }

    /// <summary>The most transcripts one lookup may name.</summary>
    /// <remarks>
    /// 500 keeps the worst case small on every side: a request body of about 120 KB (keys are at most 200
    /// characters), one indexed query with a 500-element array parameter, and an answer of about 60 KB. A large
    /// history (1,666 transcripts on the owner's machine) still verifies in four requests.
    /// </remarks>
    public const int MaxLookup = 500;

    /// <summary>Where each of <paramref name="transcripts"/> ends in the registry, or that it does not hold it, in request order.</summary>
    /// <remarks>
    /// An invalid harness or key cannot name a stored transcript, so it is answered as not known rather than failing
    /// the whole batch. More than <see cref="MaxLookup"/> transcripts is refused.
    /// </remarks>
    public async Task<TranscriptResult<IReadOnlyList<TranscriptLookupResponse>>> LookupAsync(
        RegistryCaller caller, IReadOnlyList<TranscriptReference> transcripts, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller).Items(transcripts.Count);
        try
        {
            return Record(activity, await LookupCoreAsync(caller, transcripts, cancellationToken));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<IReadOnlyList<TranscriptLookupResponse>>> LookupCoreAsync(
        RegistryCaller caller, IReadOnlyList<TranscriptReference> transcripts, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (transcripts.Count > MaxLookup)
            return TranscriptResult<IReadOnlyList<TranscriptLookupResponse>>.Invalid($"Look up at most {MaxLookup} transcripts per request; this one names {transcripts.Count}.");

        var keys = new List<TranscriptKey>();
        var sessionKeys = new List<TranscriptKey>();
        foreach (var requested in transcripts)
        {
            if (!HarnessId.TryCreate(requested.Harness, out _) || !TranscriptKey.TryCreate(requested.Key, out var key))
                continue;
            keys.Add(key);
            sessionKeys.Add(TranscriptKey.TryCreate(requested.ParentKey, out var parent) ? parent : key);
        }

        var stored = keys.Count == 0
            ? []
            : await _db.Transcripts.AsNoTracking()
                .Where(t => t.OwnerId == ownerId && keys.Contains(t.Key))
                .Select(t => new { t.Id, t.Harness, t.Key, t.Revision, t.Length })
                .ToListAsync(cancellationToken);
        var positions = stored.ToDictionary(t => (t.Harness.Value, t.Key.Value), t => (t.Id, t.Revision, t.Length));
        var deleted = sessionKeys.Count == 0
            ? []
            : (await _db.DeletedTranscripts.AsNoTracking()
                .Where(d => d.OwnerId == ownerId && sessionKeys.Contains(d.Key))
                .Select(d => new { d.Harness, d.Key })
                .ToListAsync(cancellationToken))
                .Select(d => (d.Harness.Value, d.Key.Value)).ToHashSet();

        return TranscriptResult<IReadOnlyList<TranscriptLookupResponse>>.Ok(transcripts
            .Select(t => positions.TryGetValue((t.Harness, t.Key), out var at)
                ? new TranscriptLookupResponse(t.Harness, t.Key, true, at.Revision, at.Length, Id: at.Id)
                : new TranscriptLookupResponse(t.Harness, t.Key, false, null, null, deleted.Contains((t.Harness, t.ParentKey ?? t.Key))))
            .ToList());
    }

    /// <summary>The harness and key of the caller's transcript with id <paramref name="id"/> (ADR 0009); <c>null</c> when they have none.</summary>
    /// <remarks>
    /// The by-id routes locate the transcript here and then take the harness-and-key path, so every rule stays in one place. The id is the
    /// row's key: a registration from another machine, or a move of its folder to another project, keeps it.
    /// </remarks>
    public async Task<(string Harness, string Key)?> LocateAsync(RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        var found = await _db.Transcripts.AsNoTracking()
            .Where(t => t.OwnerId == ownerId && t.Id == id)
            .Select(t => new { t.Harness, t.Key })
            .FirstOrDefaultAsync(cancellationToken);
        return found is null ? null : (found.Harness.Value, found.Key.Value);
    }

    /// <summary>The caller's transcript with id <paramref name="id"/>, as <see cref="GetAsync"/> answers it.</summary>
    public async Task<TranscriptResult<(TranscriptView View, IReadOnlyList<TranscriptView> Subagents)>> GetByIdAsync(
        RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session, id).Caller(caller);
        try
        {
            return Record(activity, await LocateAsync(caller, id, cancellationToken) is { } at
                ? await GetAsync(caller, at.Harness, at.Key, cancellationToken)
                : TranscriptResult<(TranscriptView, IReadOnlyList<TranscriptView>)>.NotFound(id));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The skills the caller's transcript with id <paramref name="id"/> used, as <see cref="GetSkillsAsync"/> answers them.</summary>
    public async Task<TranscriptResult<(Transcript Transcript, IReadOnlyList<SessionSkill> Skills)>> GetSkillsByIdAsync(
        RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session, id).Caller(caller);
        try
        {
            return Record(activity, await LocateAsync(caller, id, cancellationToken) is { } at
                ? await GetSkillsAsync(caller, at.Harness, at.Key, cancellationToken)
                : TranscriptResult<(Transcript, IReadOnlyList<SessionSkill>)>.NotFound(id));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The custom agents the caller's transcript with id <paramref name="id"/> used, as <see cref="GetAgentsAsync"/> answers them.</summary>
    public async Task<TranscriptResult<(Transcript Transcript, IReadOnlyList<SessionAgent> Agents)>> GetAgentsByIdAsync(
        RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session, id).Caller(caller);
        try
        {
            return Record(activity, await LocateAsync(caller, id, cancellationToken) is { } at
                ? await GetAgentsAsync(caller, at.Harness, at.Key, cancellationToken)
                : TranscriptResult<(Transcript, IReadOnlyList<SessionAgent>)>.NotFound(id));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>Deletes the caller's session with id <paramref name="id"/>, as <see cref="DeleteAsync"/> does; a subagent's id is refused as its key is.</summary>
    public async Task<TranscriptResult<int>> DeleteByIdAsync(RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session, id).Caller(caller);
        try
        {
            return Record(activity, await LocateAsync(caller, id, cancellationToken) is { } at
                ? await DeleteAsync(caller, at.Harness, at.Key, cancellationToken)
                : TranscriptResult<int>.NotFound(id));
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The caller's transcript with id <paramref name="id"/> and its current revision's chunks, as <see cref="OpenAsync"/> finds them.</summary>
    public async Task<(Transcript Transcript, IReadOnlyList<TranscriptChunk> Chunks)?> OpenByIdAsync(
        RegistryCaller caller, Guid id, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session, id).Caller(caller);
        try
        {
            var opened = await LocateAsync(caller, id, cancellationToken) is { } at ? await OpenAsync(caller, at.Harness, at.Key, cancellationToken) : null;
            if (opened is { } found)
                Identify(activity, found.Transcript).Outcome(ProtostarOutcome.Ok);
            else
                activity.Refused(TranscriptFailure.NotFound);
            return opened;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    /// <summary>The caller's machines, most recently seen first.</summary>
    /// <remarks>
    /// Leaves out the machine the protostar CLI's own <c>/mcp</c> sign-in registers (<see cref="Machine.IdForClient"/> for
    /// <see cref="OpenIddictClientSeeder.CliClientId"/>) while nothing was written as it (registry#220). That sign-in comes from
    /// a computer already listed, and a CLI that names its machine in <c>Protostar-Machine</c> writes as that one, so the row
    /// is a stand-in only for an older CLI that names none. Once something was written as it, it is listed, so every version's
    /// machine can be found. The row is kept either way.
    /// </remarks>
    public async Task<IReadOnlyList<Machine>> ListMachinesAsync(RegistryCaller caller, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Machine).Caller(caller);
        try
        {
            var machines = await _db.Machines.AsNoTracking().Where(m => m.OwnerId == caller.UserId).OrderByDescending(m => m.LastSeenAt).ToListAsync(cancellationToken);
            var cliSignIn = Machine.IdForClient(caller.UserId, OpenIddictClientSeeder.CliClientId);
            if (machines.Any(m => m.Id == cliSignIn) && !await HoldsAnythingAsync(caller.UserId, cliSignIn, cancellationToken))
                machines.RemoveAll(m => m.Id == cliSignIn);
            activity.Items(machines.Count).Outcome(ProtostarOutcome.Ok);
            return machines;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    // Whether anything is recorded as written by the machine: a session, a settings snapshot, or a version of a memory file,
    // skill, agent or configuration. The machine id is the owner's alone (IdForClient hashes the owner in), so it needs no
    // owner filter.
    private async Task<bool> HoldsAnythingAsync(Guid ownerId, Guid machineId, CancellationToken cancellationToken) =>
        await _db.MemoryFileVersions.AnyAsync(v => v.MachineId == machineId, cancellationToken) ||
        await _db.Transcripts.AnyAsync(t => t.OwnerId == ownerId && t.MachineId == machineId, cancellationToken) ||
        await _db.MachineSnapshots.AnyAsync(s => s.OwnerId == ownerId && s.MachineId == machineId, cancellationToken) ||
        await _db.SkillVersions.AnyAsync(v => v.PushedFromMachineId == machineId, cancellationToken) ||
        await _db.AgentVersions.AnyAsync(v => v.PushedFromMachineId == machineId, cancellationToken) ||
        await _db.ConfigurationVersions.AnyAsync(v => v.SourceMachineId == machineId, cancellationToken);

    /// <summary>The refusal of a <c>keyPrefix</c> that is too short or holds a character no key can.</summary>
    public static readonly string InvalidKeyPrefix =
        $"keyPrefix must be at least {TranscriptKeyPrefix.MinLength} of the characters a transcript key may hold: letters, digits, '.', '_' or '-'.";

    /// <summary>Lists transcripts, most recently active first, or refuses a malformed key prefix or time.</summary>
    public async Task<TranscriptResult<IReadOnlyList<TranscriptView>>> ListAsync(
        RegistryCaller caller, TranscriptListRequest request, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller).Machine(request.Machine);
        try
        {
            var result = Record(activity, await ListCoreAsync(caller, request, cancellationToken));
            if (result.Value is { } views)
                activity.Items(views.Count);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<IReadOnlyList<TranscriptView>>> ListCoreAsync(RegistryCaller caller, TranscriptListRequest request, CancellationToken cancellationToken)
    {
        TranscriptKeyPrefix? prefix = null;
        if (request.KeyPrefix is not null && !TranscriptKeyPrefix.TryCreate(request.KeyPrefix, out prefix))
            return TranscriptResult<IReadOnlyList<TranscriptView>>.Invalid(InvalidKeyPrefix);
        if (!QueryTimestamp.TryParseUtc(request.Since, out var since))
            return TranscriptResult<IReadOnlyList<TranscriptView>>.Invalid(QueryTimestamp.InvalidTitle("since"));
        if (!QueryTimestamp.TryParseUtc(request.Before, out var before))
            return TranscriptResult<IReadOnlyList<TranscriptView>>.Invalid(QueryTimestamp.InvalidTitle("before"));

        var query = new TranscriptQuery(request.Kind, request.Harness, request.Machine, request.Project, since, before, request.Limit, prefix);
        return TranscriptResult<IReadOnlyList<TranscriptView>>.Ok(await ListAsync(caller.UserId, query, cancellationToken));
    }

    private async Task<IReadOnlyList<TranscriptView>> ListAsync(Guid ownerId, TranscriptQuery query, CancellationToken cancellationToken)
    {
        var transcripts = _db.Transcripts.AsNoTracking().Where(t => t.OwnerId == ownerId && t.Kind == query.Kind);

        if (query.Harness is not null && HarnessId.TryCreate(query.Harness, out var harness))
            transcripts = transcripts.Where(t => t.Harness == harness);
        if (query.MachineId is { } machineId)
            transcripts = transcripts.Where(t => t.MachineId == machineId);
        if (Guid.TryParse(query.Project, out var projectId))
        {
            transcripts = transcripts.Where(t => t.ProjectId == projectId);
        }
        else if (!string.IsNullOrWhiteSpace(query.Project))
        {
            var named = _db.Projects.Matching(ownerId, query.Project.Trim());
            transcripts = transcripts.Where(t => t.ProjectId != null && named.Contains(t.ProjectId.Value));
        }
        if (query.Since is { } since)
            transcripts = transcripts.Where(t => t.Summary.LastActivityAt >= since);
        if (query.Before is { } before)
            transcripts = transcripts.Where(t => t.Summary.LastActivityAt < before);
        if (query.KeyPrefix is { } prefix)
            transcripts = transcripts.Where(t => EF.Property<string>(t, TranscriptConfiguration.FoldedKey).StartsWith(prefix.Value));

        var page = await transcripts
            .OrderByDescending(t => t.Summary.LastActivityAt)
            .ThenByDescending(t => t.CreatedAt)
            .Take(Math.Clamp(query.Limit, 1, 200))
            .ToListAsync(cancellationToken);

        return await ToViewsAsync(ownerId, page, cancellationToken);
    }

    /// <summary>One transcript, with its subagents when it is a session.</summary>
    public async Task<TranscriptResult<(TranscriptView View, IReadOnlyList<TranscriptView> Subagents)>> GetAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var result = Record(activity, await GetCoreAsync(caller, harnessRaw, keyRaw, cancellationToken));
            if (result.Failure == TranscriptFailure.None)
                Identify(activity, result.Value.View.Transcript);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<(TranscriptView View, IReadOnlyList<TranscriptView> Subagents)>> GetCoreAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (!HarnessId.TryCreate(harnessRaw, out var harness) || !TranscriptKey.TryCreate(keyRaw, out var key))
            return TranscriptResult<(TranscriptView, IReadOnlyList<TranscriptView>)>.NotFound();

        var transcript = await _db.Transcripts.AsNoTracking()
            .FirstOrDefaultAsync(t => t.OwnerId == ownerId && t.Harness == harness && t.Key == key, cancellationToken);
        if (transcript is null)
            return TranscriptResult<(TranscriptView, IReadOnlyList<TranscriptView>)>.NotFound();

        var subagents = transcript.Kind == TranscriptKind.Session
            ? await _db.Transcripts.AsNoTracking()
                .Where(t => t.OwnerId == ownerId && t.Harness == harness && t.ParentKey == key)
                .OrderBy(t => t.Summary.StartedAt)
                .ToListAsync(cancellationToken)
            : [];

        var views = await ToViewsAsync(ownerId, [transcript, .. subagents], cancellationToken);
        return TranscriptResult<(TranscriptView, IReadOnlyList<TranscriptView>)>.Ok((views[0], views.Skip(1).ToList()));
    }

    /// <summary>The skills a transcript used, matched to the caller's registry skills; for a session, its subagents' too.</summary>
    /// <remarks>
    /// A session's list adds up its own invocations and every one of its subagents', matched in the session's project
    /// (<see cref="SessionSkills"/>). A subagent's list is its own, matched in its own project. Only the caller's own
    /// transcripts, skills and removed names are read.
    /// </remarks>
    public async Task<TranscriptResult<(Transcript Transcript, IReadOnlyList<SessionSkill> Skills)>> GetSkillsAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var result = Record(activity, await GetSkillsCoreAsync(caller, harnessRaw, keyRaw, cancellationToken));
            if (result.Failure == TranscriptFailure.None)
                Identify(activity, result.Value.Transcript).Items(result.Value.Skills.Count);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<(Transcript Transcript, IReadOnlyList<SessionSkill> Skills)>> GetSkillsCoreAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (!HarnessId.TryCreate(harnessRaw, out var harness) || !TranscriptKey.TryCreate(keyRaw, out var key))
            return TranscriptResult<(Transcript, IReadOnlyList<SessionSkill>)>.NotFound();

        var transcript = await _db.Transcripts.AsNoTracking()
            .FirstOrDefaultAsync(t => t.OwnerId == ownerId && t.Harness == harness && t.Key == key, cancellationToken);
        if (transcript is null)
            return TranscriptResult<(Transcript, IReadOnlyList<SessionSkill>)>.NotFound();

        var uses = transcript.Summary.Skills;
        if (transcript.Kind == TranscriptKind.Session)
        {
            var subagentUses = await _db.Transcripts.AsNoTracking()
                .Where(t => t.OwnerId == ownerId && t.Harness == harness && t.ParentKey == key)
                .Select(t => t.Summary.Skills)
                .ToListAsync(cancellationToken);
            uses = subagentUses.Aggregate(uses, NamedUse.Merge);
        }

        var names = uses.Select(u => u.Name).Where(n => !SessionSkills.IsPluginSkill(n)).ToList();
        var projectId = transcript.ProjectId;
        var tombstones = names.Count == 0 ? [] : await _db.SkillTombstones.AsNoTracking()
            .Where(t => t.CreatorId == ownerId && (t.ProjectId == null || t.ProjectId == projectId)
                && (names.Contains(t.Name) || (t.RenamedTo != null && names.Contains(t.RenamedTo))))
            .ToListAsync(cancellationToken);
        var candidates = names.Concat(tombstones.Where(t => t.RenamedTo != null && names.Contains(t.Name)).Select(t => t.RenamedTo!)).Distinct().ToList();
        var skills = candidates.Count == 0 ? [] : await _db.Skills.AsNoTracking()
            .Include(s => s.Versions)
            .Where(s => s.CreatorId == ownerId && (s.ProjectId == null || s.ProjectId == projectId) && candidates.Contains(s.Name))
            .AsSplitQuery()
            .ToListAsync(cancellationToken);

        return TranscriptResult<(Transcript, IReadOnlyList<SessionSkill>)>.Ok((transcript, SessionSkills.Match(uses, projectId, transcript.MachineId, skills, tombstones)));
    }

    /// <summary>The custom agents a transcript delegated to, matched to the caller's registry agents; for a session, its subagents' too.</summary>
    /// <remarks>
    /// As <see cref="GetSkillsAsync"/>: a session's list adds up its own delegations and every one of its subagents',
    /// matched in the session's project, and a subagent's list is its own. Only names that are the caller's agents (or
    /// removed agent names) are returned (<see cref="SessionAgents"/>). Versions are inferred from the end of the
    /// session: for a subagent, the end of the session it ran in, since that is when its agents were backed up.
    /// </remarks>
    public async Task<TranscriptResult<(Transcript Transcript, IReadOnlyList<SessionAgent> Agents)>> GetAgentsAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var result = Record(activity, await GetAgentsCoreAsync(caller, harnessRaw, keyRaw, cancellationToken));
            if (result.Failure == TranscriptFailure.None)
                Identify(activity, result.Value.Transcript).Items(result.Value.Agents.Count);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<(Transcript Transcript, IReadOnlyList<SessionAgent> Agents)>> GetAgentsCoreAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (!HarnessId.TryCreate(harnessRaw, out var harness) || !TranscriptKey.TryCreate(keyRaw, out var key))
            return TranscriptResult<(Transcript, IReadOnlyList<SessionAgent>)>.NotFound();

        var transcript = await _db.Transcripts.AsNoTracking()
            .FirstOrDefaultAsync(t => t.OwnerId == ownerId && t.Harness == harness && t.Key == key, cancellationToken);
        if (transcript is null)
            return TranscriptResult<(Transcript, IReadOnlyList<SessionAgent>)>.NotFound();

        var uses = transcript.Summary.Agents;
        var endedAt = transcript.Summary.LastActivityAt;
        if (transcript.Kind == TranscriptKind.Session)
        {
            var subagents = await _db.Transcripts.AsNoTracking()
                .Where(t => t.OwnerId == ownerId && t.Harness == harness && t.ParentKey == key)
                .Select(t => new { t.Summary.Agents, t.Summary.LastActivityAt })
                .ToListAsync(cancellationToken);
            uses = subagents.Select(s => s.Agents).Aggregate(uses, NamedUse.Merge);
            endedAt = subagents.Select(s => s.LastActivityAt).Append(endedAt).Max();
        }
        else if (transcript.ParentKey is { } parentKey)
        {
            var parentEnded = await _db.Transcripts.AsNoTracking()
                .Where(t => t.OwnerId == ownerId && t.Harness == harness && t.Key == parentKey)
                .Select(t => t.Summary.LastActivityAt)
                .FirstOrDefaultAsync(cancellationToken);
            endedAt = new[] { endedAt, parentEnded }.Max();
        }

        var names = uses.Select(u => u.Name).Where(n => !SessionAgents.IsPluginAgent(n)).ToList();
        var projectId = transcript.ProjectId;
        var tombstones = names.Count == 0 ? [] : await _db.AgentTombstones.AsNoTracking()
            .Where(t => t.CreatorId == ownerId && (t.ProjectId == null || t.ProjectId == projectId)
                && (names.Contains(t.Name) || (t.RenamedTo != null && names.Contains(t.RenamedTo))))
            .ToListAsync(cancellationToken);
        var candidates = names.Concat(tombstones.Where(t => t.RenamedTo != null && names.Contains(t.Name)).Select(t => t.RenamedTo!)).Distinct().ToList();
        var agents = candidates.Count == 0 ? [] : await _db.Agents.AsNoTracking()
            .Where(a => a.CreatorId == ownerId && (a.ProjectId == null || a.ProjectId == projectId) && candidates.Contains(a.Name))
            .ToListAsync(cancellationToken);
        // Only when each version was pushed: a version row also holds the agent's file, which inference does not need.
        var agentIds = agents.Select(a => a.Id).ToList();
        var versions = agentIds.Count == 0 ? [] : await _db.AgentVersions.AsNoTracking()
            .Where(v => agentIds.Contains(v.AgentId))
            .Select(v => new AgentVersionStamp(v.AgentId, v.VersionNumber, v.CreatedAt, v.PushedFromMachineId))
            .ToListAsync(cancellationToken);

        return TranscriptResult<(Transcript, IReadOnlyList<SessionAgent>)>.Ok(
            (transcript, SessionAgents.Match(uses, projectId, transcript.MachineId, endedAt, agents, versions, tombstones)));
    }

    /// <summary>Deletes the caller's session for good: its subagents, their search entries, their chunks and the chunks' stored content.</summary>
    /// <remarks>
    /// <para>
    /// The rows go first, with the marker that keeps the session from being backed up again
    /// (<see cref="DeletedTranscript"/>), in one transaction: the transcripts are deleted and the database cascades their
    /// chunks and search entries. A delete that fails part way therefore leaves the session whole or gone, never listed
    /// without its content.
    /// </para>
    /// <para>
    /// The stored content is deleted after the commit. A blob that cannot be deleted then, or one written by an append
    /// that was in flight during the delete, is left with no chunk row, and the orphan sweep
    /// (<see cref="OrphanChunkBlobSweep"/>) removes it once it is older than its grace period.
    /// </para>
    /// <para>A subagent cannot be deleted alone, and another user's session is not found.</para>
    /// </remarks>
    public async Task<TranscriptResult<int>> DeleteAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var result = Record(activity, await DeleteCoreAsync(caller, harnessRaw, keyRaw, cancellationToken));
            if (result.Failure == TranscriptFailure.None)
                activity.Items(result.Value);
            return result;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<TranscriptResult<int>> DeleteCoreAsync(RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (!HarnessId.TryCreate(harnessRaw, out var harness) || !TranscriptKey.TryCreate(keyRaw, out var key))
            return TranscriptResult<int>.NotFound();

        var session = await FindAsync(ownerId, harness, key, cancellationToken);
        if (session is null)
            return TranscriptResult<int>.NotFound();

        DeletedTranscript marker;
        try
        {
            marker = session.Delete(DateTimeOffset.UtcNow);
        }
        catch (SubagentDeleteException ex)
        {
            return TranscriptResult<int>.Invalid(ex.Message);
        }

        var itsTranscripts = _db.Transcripts.Where(t => t.OwnerId == ownerId && t.Harness == harness && (t.Key == key || t.ParentKey == key));
        // Null when another delete of the same session saved its marker first: the session is gone either way.
        var blobKeys = await _db.Database.CreateExecutionStrategy().ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
            _db.DeletedTranscripts.Add(marker);
            try
            {
                await _db.SaveChangesRacingAsync(cancellationToken);
            }
            catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
            {
                return null;
            }

            var keys = await _db.TranscriptChunks.AsNoTracking()
                .Where(c => itsTranscripts.Any(t => t.Id == c.TranscriptId))
                .Select(c => c.BlobKey)
                .ToListAsync(cancellationToken);
            await itsTranscripts.ExecuteDeleteAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            return keys;
        });
        if (blobKeys is null)
            return TranscriptResult<int>.NotFound();

        foreach (var blobKey in blobKeys)
        {
            try
            {
                await _blobs.DeleteAsync(blobKey, CancellationToken.None);
            }
            catch (Exception ex)
            {
                _logger.DeletedSessionBlobNotDeleted(ex, blobKey);
            }
        }

        return TranscriptResult<int>.Ok(blobKeys.Count);
    }

    /// <summary>Finds a transcript and the chunks of its current revision, in order, for download.</summary>
    public async Task<(Transcript Transcript, IReadOnlyList<TranscriptChunk> Chunks)?> OpenAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Caller(caller);
        try
        {
            var opened = await OpenCoreAsync(caller, harnessRaw, keyRaw, cancellationToken);
            if (opened is { } found)
                Identify(activity, found.Transcript).Items(found.Chunks.Count).Outcome(ProtostarOutcome.Ok);
            else
                activity.Refused("not-found");
            return opened;
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task<(Transcript Transcript, IReadOnlyList<TranscriptChunk> Chunks)?> OpenCoreAsync(
        RegistryCaller caller, string harnessRaw, string keyRaw, CancellationToken cancellationToken)
    {
        var ownerId = caller.UserId;
        if (!HarnessId.TryCreate(harnessRaw, out var harness) || !TranscriptKey.TryCreate(keyRaw, out var key))
            return null;

        var transcript = await _db.Transcripts.AsNoTracking()
            .FirstOrDefaultAsync(t => t.OwnerId == ownerId && t.Harness == harness && t.Key == key, cancellationToken);
        if (transcript is null)
            return null;

        var chunks = await _db.TranscriptChunks.AsNoTracking()
            .Where(c => c.TranscriptId == transcript.Id && c.Revision == transcript.Revision)
            .OrderBy(c => c.Offset)
            .ToListAsync(cancellationToken);
        return (transcript, chunks);
    }

    /// <summary>Writes the uncompressed bytes of <paramref name="chunks"/>, in order, to <paramref name="destination"/>.</summary>
    /// <remarks>
    /// With <paramref name="redacted"/> each chunk's whole lines pass through <see cref="JsonLineRedactor"/> before they are
    /// written, one chunk at a time: a line cut across chunks is joined first (<see cref="TranscriptLineReader"/>), a line
    /// longer than <see cref="LineAssembler.MaxWholeLineBytes"/> is redacted slimmed (<see cref="LineSlimmer"/>), and an
    /// unfinished last line is redacted and written without a newline. Memory stays bounded by the chunk size however long the
    /// transcript or its longest line is. Without it the stored bytes are written unchanged, chunk after chunk, as backups,
    /// restores and verification need them: a chunk that ends mid-line is followed by the rest of the line.
    /// </remarks>
    /// <remarks>The span covers the whole copy, written to <paramref name="destination"/> before this method returns.</remarks>
    public async Task CopyContentAsync(IReadOnlyList<TranscriptChunk> chunks, bool redacted, Stream destination, CancellationToken cancellationToken)
    {
        using var activity = ProtostarTelemetry.StartService<TranscriptService>();
        activity.Resource(ProtostarAttributes.ResourceKinds.Session).Items(chunks.Count).Bytes(chunks.Sum(c => (long)c.StoredBytes));
        if (chunks.Count > 0)
            activity.ResourceId(chunks[0].TranscriptId);
        try
        {
            await CopyChunksAsync(chunks, redacted, destination, cancellationToken);
            activity.Outcome(ProtostarOutcome.Ok);
        }
        catch (Exception exception)
        {
            ProtostarTelemetry.RecordFailure(activity, exception);
            throw;
        }
    }

    private async Task CopyChunksAsync(IReadOnlyList<TranscriptChunk> chunks, bool redacted, Stream destination, CancellationToken cancellationToken)
    {
        var reader = new StoredChunkReader(_blobs, _db);
        if (!redacted)
        {
            foreach (var chunk in chunks)
                await destination.WriteAsync(await reader.ReadAsync(chunk, cancellationToken), cancellationToken);
            return;
        }

        var lines = new TranscriptLineReader(reader);
        foreach (var chunk in chunks)
            await destination.WriteAsync(Redact((await lines.ReadAsync(chunk, chunks, cancellationToken)).Whole), cancellationToken);

        if (lines.UnfinishedBytes > 0)
        {
            var unfinished = new ArrayBufferWriter<byte>();
            lines.WriteUnfinished(unfinished);
            await destination.WriteAsync(Redact(unfinished.WrittenMemory), cancellationToken);
        }
    }

    private static ReadOnlyMemory<byte> Redact(ReadOnlyMemory<byte> lines)
    {
        if (lines.IsEmpty)
            return lines;
        var output = new ArrayBufferWriter<byte>(lines.Length);
        JsonLineRedactor.Redact(lines.Span, output);
        return output.WrittenMemory;
    }

    /// <summary>The whole lines of <paramref name="chunks"/>, in order, with known secrets redacted.</summary>
    /// <remarks>
    /// One chunk's whole lines are read and redacted at a time, as <see cref="CopyContentAsync"/> does, a line cut across chunks
    /// joined and one longer than <see cref="LineAssembler.MaxWholeLineBytes"/> slimmed, so memory stays bounded by the chunk
    /// size, and a reader that stops early reads no further chunk from the store. A last line no chunk has ended yet is not a
    /// line yet, and is left out.
    /// </remarks>
    public async IAsyncEnumerable<string> ReadRedactedLinesAsync(
        IReadOnlyList<TranscriptChunk> chunks, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken)
    {
        var lines = new TranscriptLineReader(new StoredChunkReader(_blobs, _db));
        foreach (var chunk in chunks)
        {
            var whole = (await lines.ReadAsync(chunk, chunks, cancellationToken)).Whole;
            if (whole.IsEmpty)
                continue;
            using var content = new MemoryStream();
            content.Write(Redact(whole).Span);
            content.Position = 0;
            using var reader = new StreamReader(content);
            while (await reader.ReadLineAsync(cancellationToken) is { } line)
                yield return line;
        }
    }

    // Tags the span with how a transcript operation ended, and the transcript when the result carries one.
    private static TranscriptResult<T> Record<T>(Activity? activity, TranscriptResult<T> result)
    {
        if (result.Failure == TranscriptFailure.None)
        {
            if (result.Value is Transcript transcript)
                Identify(activity, transcript);
            activity.Outcome(ProtostarOutcome.Ok);
        }
        else
        {
            if (result.Current is { } current)
                Identify(activity, current);
            activity.Refused(result.Failure);
        }

        return result;
    }

    // Tags the span with a transcript's id, project and machine: never its key's folder or source path.
    private static Activity? Identify(Activity? activity, Transcript transcript) =>
        activity.ResourceId(transcript.Id).Project(transcript.ProjectId).Machine(transcript.MachineId);

    private Task<bool> IsDeletedAsync(Guid ownerId, HarnessId harness, TranscriptKey sessionKey, CancellationToken cancellationToken) =>
        _db.DeletedTranscripts.AnyAsync(d => d.OwnerId == ownerId && d.Harness == harness && d.Key == sessionKey, cancellationToken);

    // Why a session is not there when a chunk arrives for it: deleted by its owner, or never known. A subagent of a deleted
    // session answers not found here, and is refused as deleted when the client registers it again with its parent.
    private async Task<TranscriptResult<T>> MissingAsync<T>(Guid ownerId, HarnessId harness, TranscriptKey key, CancellationToken cancellationToken) =>
        await IsDeletedAsync(ownerId, harness, key, cancellationToken) ? TranscriptResult<T>.Deleted() : TranscriptResult<T>.NotFound();

    private Task<Machine?> FindMachineAsync(Guid ownerId, Guid machineId, CancellationToken cancellationToken) =>
        _db.Machines.FirstOrDefaultAsync(m => m.OwnerId == ownerId && m.Id == machineId, cancellationToken);

    private Task<Transcript?> FindAsync(Guid ownerId, HarnessId harness, TranscriptKey key, CancellationToken cancellationToken) =>
        _db.Transcripts.FirstOrDefaultAsync(t => t.OwnerId == ownerId && t.Harness == harness && t.Key == key, cancellationToken);

    private async Task<IReadOnlyList<TranscriptView>> ToViewsAsync(Guid ownerId, IReadOnlyList<Transcript> transcripts, CancellationToken cancellationToken)
    {
        var machineIds = transcripts.Select(t => t.MachineId).Distinct().ToList();
        var machines = await _db.Machines.AsNoTracking()
            .Where(m => m.OwnerId == ownerId && machineIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, cancellationToken);

        var sessionKeys = transcripts.Where(t => t.Kind == TranscriptKind.Session).Select(t => t.Key).ToList();
        var subagentCounts = await _db.Transcripts.AsNoTracking()
            .Where(t => t.OwnerId == ownerId && t.ParentKey != null && sessionKeys.Contains(t.ParentKey))
            .GroupBy(t => new { t.Harness, t.ParentKey })
            .Select(g => new { g.Key.Harness, g.Key.ParentKey, Count = g.Count() })
            .ToListAsync(cancellationToken);

        var projectIds = transcripts.Where(t => t.ProjectId != null).Select(t => t.ProjectId!.Value).Distinct().ToList();
        var projectNames = await _db.Projects.AsNoTracking()
            .Where(p => p.OwnerId == ownerId && projectIds.Contains(p.Id))
            .ToDictionaryAsync(p => p.Id, p => p.Name, cancellationToken);

        // What the current revision takes in the object store, beside its raw Length.
        var transcriptIds = transcripts.Select(t => t.Id).ToList();
        var storedBytes = await _db.TranscriptChunks.AsNoTracking()
            .Where(c => transcriptIds.Contains(c.TranscriptId) && _db.Transcripts.Any(t => t.Id == c.TranscriptId && t.Revision == c.Revision))
            .GroupBy(c => c.TranscriptId)
            .Select(g => new { TranscriptId = g.Key, Bytes = g.Sum(c => (long)c.StoredBytes) })
            .ToDictionaryAsync(g => g.TranscriptId, g => g.Bytes, cancellationToken);

        return transcripts.Select(t => new TranscriptView(
            t,
            machines.GetValueOrDefault(t.MachineId),
            t.ProjectId is { } project ? projectNames.GetValueOrDefault(project) : null,
            subagentCounts.FirstOrDefault(c => c.Harness == t.Harness && c.ParentKey == t.Key)?.Count ?? 0,
            storedBytes.GetValueOrDefault(t.Id))).ToList();
    }

    // A body's Content-Encoding: null for raw bytes (no header, or identity), else the codec it was compressed with.
    private static bool TryReadBodyEncoding(string? contentEncoding, out ChunkEncoding? encoding)
    {
        encoding = null;
        switch (contentEncoding?.Trim().ToLowerInvariant())
        {
            case null or "" or "identity":
                return true;
            case "gzip":
                encoding = ChunkEncoding.Gzip;
                return true;
            case "zstd":
                encoding = ChunkEncoding.Zstd;
                return true;
            default:
                return false;
        }
    }

    // Reads the body into memory, enforcing maxSentBytes on the body as sent and the chunk cap on the uncompressed size (so a
    // small compressed body cannot expand without limit), and returns the raw bytes plus the zstd bytes to store: a zstd body as it came, anything
    // else compressed here.
    private static async Task<(byte[] Raw, byte[] Stored)> ReadChunkAsync(
        Stream body, ChunkEncoding? encoding, int maxSentBytes, CancellationToken cancellationToken)
    {
        using var received = new MemoryStream();
        await ChunkCodec.CopyLimitedAsync(body, received, maxSentBytes, cancellationToken);
        if (encoding is null)
        {
            var raw = received.ToArray();
            return (raw, ChunkCodec.Compress(raw));
        }

        received.Position = 0;
        using var decompressed = new MemoryStream();
        await ChunkCodec.DecompressAsync(received, encoding.Value, decompressed, Transcript.MaxChunkBytes, cancellationToken);
        var content = decompressed.ToArray();
        return (content, encoding == ChunkCodec.WriteEncoding ? received.ToArray() : ChunkCodec.Compress(content));
    }

    private static bool TryIdentify(string harnessRaw, string keyRaw, out HarnessId harness, out TranscriptKey key, out TranscriptResult<Transcript>? invalid)
    {
        invalid = null;
        key = null!;
        if (!HarnessId.TryCreate(harnessRaw, out harness))
            invalid = TranscriptResult<Transcript>.Invalid("The harness id must be lowercase letters, digits and dashes.");
        else if (!TranscriptKey.TryCreate(keyRaw, out key))
            invalid = TranscriptResult<Transcript>.Invalid("The transcript key must be 1 to 200 letters, digits, '.', '_' or '-'.");
        return invalid is null;
    }
}

/// <summary>What to register a transcript as.</summary>
/// <param name="Kind">Session or subagent.</param>
/// <param name="ParentKey">For a subagent, the key of the session it ran in.</param>
/// <param name="MachineId">The registered machine the file lives on.</param>
/// <param name="SourcePath">The file's path on that machine.</param>
/// <param name="Metadata">Harness-specific metadata kept beside the transcript, such as a Claude Code subagent's <c>.meta.json</c>.</param>
/// <param name="Project">What the client found out about the session's working directory, to file it under its project; optional.</param>
public sealed record RegisterTranscriptRequest(
    TranscriptKind Kind, string? ParentKey, Guid MachineId, string SourcePath, System.Text.Json.JsonElement? Metadata, ProjectFacts? Project = null);

/// <summary>A transcript listing as a client asks for it, before its key prefix and times are read.</summary>
/// <param name="Kind">Sessions or subagents.</param>
/// <param name="Harness">Only this harness.</param>
/// <param name="Machine">Only transcripts from this machine.</param>
/// <param name="Project">Only this project: its name or id, or text its name or origin contains.</param>
/// <param name="Since">Only transcripts active at or after this ISO 8601 time.</param>
/// <param name="Before">Only transcripts last active before this ISO 8601 time.</param>
/// <param name="Limit">Page size; clamped to 1 to 200.</param>
/// <param name="KeyPrefix">Only transcripts whose key starts with this.</param>
public sealed record TranscriptListRequest(
    TranscriptKind Kind, string? Harness, Guid? Machine, string? Project, string? Since, string? Before, int Limit, string? KeyPrefix);

/// <summary>Filters for listing transcripts.</summary>
/// <param name="Kind">Sessions or subagents.</param>
/// <param name="Harness">Only this harness; <c>null</c> (or an invalid id) for any.</param>
/// <param name="MachineId">Only transcripts from this machine; <c>null</c> for any.</param>
/// <param name="Project">A project id or name, or text its name or origin contains (<see cref="ProjectFilters.Matching"/>); <c>null</c> for any.</param>
/// <param name="Since">Only transcripts last active at or after this time.</param>
/// <param name="Before">Only transcripts last active before this time, for paging.</param>
/// <param name="Limit">The most transcripts to return, clamped to 1 to 200.</param>
/// <param name="KeyPrefix">Only transcripts whose key starts with this, ignoring case; <c>null</c> for any key.</param>
public sealed record TranscriptQuery(
    TranscriptKind Kind, string? Harness, Guid? MachineId, string? Project, DateTimeOffset? Since, DateTimeOffset? Before, int Limit,
    TranscriptKeyPrefix? KeyPrefix);

/// <summary>A transcript joined with what listings show beside it.</summary>
/// <param name="Transcript">The transcript.</param>
/// <param name="Machine">The machine it came from, if still registered.</param>
/// <param name="ProjectName">Its project's short name, or <c>null</c> while it is not filed under one.</param>
/// <param name="SubagentCount">Subagent transcripts of a session.</param>
/// <param name="StoredBytes">What the current revision's chunks take in the object store, compressed.</param>
/// <remarks>
/// <see cref="Title"/> and <see cref="FirstPrompt"/> are what every face shows: the summary's text with known secrets redacted.
/// </remarks>
public sealed record TranscriptView(Transcript Transcript, Machine? Machine, string? ProjectName, int SubagentCount, long StoredBytes)
{
    /// <summary>The session's title, or its first prompt when it has none, redacted.</summary>
    public string? Title => SecretRedactor.RedactOrNull(Transcript.Summary.Title ?? Transcript.Summary.FirstPrompt);

    /// <summary>The first prompt, redacted.</summary>
    public string? FirstPrompt => SecretRedactor.RedactOrNull(Transcript.Summary.FirstPrompt);
}

/// <summary>Why a transcript operation did not succeed.</summary>
public enum TranscriptFailure
{
    None,
    Invalid,

    /// <summary>The request named a machine the caller has not registered.</summary>
    UnknownMachine,

    /// <summary>No transcript with that harness and key.</summary>
    NotFound,

    /// <summary>The transcript's session was deleted by its owner, so it is not taken again.</summary>
    Deleted,
    Conflict,
    Mismatch,
    TooLarge,
}

/// <summary>A transcript operation's result: a value, or a typed failure the endpoint maps to a status code.</summary>
public sealed record TranscriptResult<T>(TranscriptFailure Failure, T? Value, string? Message, Transcript? Current)
{
    /// <summary>For an agent's project argument that named no project, or several: the projects to choose from.</summary>
    public Projects.ProjectFind? ProjectRefused { get; init; }

    public static TranscriptResult<T> Ok(T value) => new(TranscriptFailure.None, value, null, null);
    public static TranscriptResult<T> Invalid(string message) => new(TranscriptFailure.Invalid, default, message, null);
    public static TranscriptResult<T> UnknownMachine(string message) => new(TranscriptFailure.UnknownMachine, default, message, null);
    public static TranscriptResult<T> NotFound() => new(TranscriptFailure.NotFound, default, "No transcript with that harness and key.", null);
    public static TranscriptResult<T> NotFound(Guid id) => new(TranscriptFailure.NotFound, default, $"You have no transcript {id}.", null);
    public static TranscriptResult<T> Deleted() =>
        new(TranscriptFailure.Deleted, default, "This session was deleted from the registry, so it is not backed up again.", null);
    public static TranscriptResult<T> Conflict(string message) => new(TranscriptFailure.Conflict, default, message, null);
    public static TranscriptResult<T> TooLarge(string message) => new(TranscriptFailure.TooLarge, default, message, null);

    /// <summary>The chunk did not start at the transcript's current position, carried in <see cref="Current"/>.</summary>
    public static TranscriptResult<T> Mismatch(Transcript current) =>
        new(TranscriptFailure.Mismatch, default, "The chunk does not start at the transcript's current position.", current);
}
