using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Api.Memory;

/// <summary>One memory file of a project, keyed by its path in the memory folder, with every distinct content it has had.</summary>
/// <remarks>
/// <para>
/// The aggregate root for agent memory backups (protostar-cli#45). A harness keeps memory per project, as a folder
/// of small markdown notes; the registry keeps each note by (owner, project, path) so the same note from every
/// machine and checkout lands in one place.
/// </para>
/// <para>
/// Versions are content-addressed: content already stored as any version of this file is never stored again, and
/// only new content takes the next number. Each machine's checkout that backs the file up has a
/// <see cref="MemoryFileCopy"/> saying which version it last sent and whether it has since been deleted there. A
/// deletion is only a marker on that copy: the file and all its versions stay, which is what makes this a backup.
/// </para>
/// </remarks>
public sealed class MemoryFile : AggregateRoot
{
    private readonly List<MemoryFileVersion> _versions = [];
    private readonly List<MemoryFileCopy> _copies = [];

    private MemoryFile()
    {
    }

    public Guid Id { get; private set; }

    public Guid OwnerId { get; private set; }

    /// <summary>The project the memory belongs to (ADR 0002).</summary>
    public Guid ProjectId { get; private set; }

    /// <summary>The file's path within the memory folder, for example <c>MEMORY.md</c>.</summary>
    public RelativePath Path { get; private set; } = default!;

    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When a version was added or a copy changed.</summary>
    public DateTimeOffset UpdatedAt { get; private set; }

    /// <summary>Every distinct content the file has had, oldest first by <see cref="MemoryFileVersion.Number"/>.</summary>
    public IReadOnlyCollection<MemoryFileVersion> Versions => _versions;

    /// <summary>The checkouts that back the file up, one per machine and folder.</summary>
    public IReadOnlyCollection<MemoryFileCopy> Copies => _copies;

    /// <summary>The version last written directly (<see cref="Write"/>); <c>null</c> when the file never was.</summary>
    public int? WrittenVersion { get; private set; }

    /// <summary>When <see cref="WrittenVersion"/> was written; <c>null</c> when the file never was.</summary>
    public DateTimeOffset? WrittenAt { get; private set; }

    /// <summary>When the file was deleted from the registry (<see cref="Delete"/> or <see cref="Erase"/>); <c>null</c> while it is not.</summary>
    /// <remarks>
    /// Unlike a copy's deletion, which says only that one checkout no longer has the file, this says the file is gone
    /// for every machine (protostar-cli#164). Content the file already had never clears it, so a machine that sends the
    /// old file again, ledger or not, does not bring it back. New content does, from a push or a write.
    /// </remarks>
    public DateTimeOffset? DeletedAt { get; private set; }

    /// <summary>When every version was erased (<see cref="Erase"/>); <c>null</c> while the versions are kept.</summary>
    public DateTimeOffset? ErasedAt { get; private set; }

    /// <summary>The highest version number ever erased, so a file created again continues after it; <c>null</c> when none was.</summary>
    public int? ErasedThrough { get; private set; }

    /// <summary>The SHA-256 of every content ever erased from this file: hashes only, never the content.</summary>
    /// <remarks>A push of any of them is refused for good, so a machine still holding an erased note cannot upload it again.</remarks>
    public List<string> ErasedHashes { get; private set; } = [];

    /// <summary>The ids of the files this one took in (<see cref="Absorb"/>), and of the files those had taken in, so each still names this file (ADR 0009).</summary>
    /// <remarks>An absorbed file's row is deleted; its id is never given to another file, and a lookup by it finds this one.</remarks>
    public List<Guid> AbsorbedIds { get; private set; } = [];

    /// <summary>Whether every version was erased and the file has not been created again.</summary>
    public bool IsErased => ErasedAt is not null;

    /// <summary>Starts a file with no versions yet; <see cref="Record"/> adds the first.</summary>
    public static MemoryFile Create(Guid ownerId, Guid projectId, RelativePath path, DateTimeOffset now) => new()
    {
        Id = Guid.NewGuid(),
        OwnerId = ownerId,
        ProjectId = projectId,
        Path = path,
        CreatedAt = now,
        UpdatedAt = now,
    };

    /// <summary>Records <paramref name="content"/> as what the copy in <paramref name="folder"/> on <paramref name="machineId"/> holds now.</summary>
    /// <param name="baseVersion">
    /// The version the sending machine last synced for this file, which its content was edited from; <c>null</c> when
    /// it had none (a file new there). Kept on a new version as <see cref="MemoryFileVersion.BaseNumber"/>; ignored
    /// when it names no version of this file.
    /// </param>
    /// <param name="writtenAt">
    /// When the sending machine says the content was last written there; kept on a new version as
    /// <see cref="MemoryFileVersion.WrittenAt"/> by <see cref="MemoryWrittenAtPolicy"/>, and ignored for content the file already has.
    /// </param>
    /// <returns>What changed, and the version the copy now points at.</returns>
    /// <exception cref="MemoryFileTooLargeException">The content is over <see cref="MemoryFileSizePolicy.MaxBytes"/>.</exception>
    /// <remarks>
    /// Content equal to any earlier version, from any machine, points the copy at that version instead of adding one.
    /// A copy that was marked deleted and is sent again is present again. Raises <see cref="MemoryFileChanged"/> when
    /// anything changed.
    /// <para>
    /// A file deleted from the registry (<see cref="DeletedAt"/>) stays deleted when the content is one of its versions:
    /// the answer names that version and nothing is recorded, so the version it was deleted at stays the one an edit
    /// starts from. Only new content brings the file back. An erased file, and any content ever erased
    /// from it, is refused (<see cref="MemoryFileChange.Erased"/>) and nothing is recorded.
    /// </para>
    /// </remarks>
    public MemoryFileRecorded Record(
        Guid machineId, string folder, byte[] content, DateTimeOffset now, int? baseVersion = null, Provenance? provenance = null, DateTimeOffset? writtenAt = null)
    {
        MemoryFileSizePolicy.Check(Path, content.LongLength);

        var hash = Sha256Hash.Of(content);
        if (IsErased || ErasedHashes.Contains(hash.Value))
            return new MemoryFileRecorded(MemoryFileChange.Erased, null);

        var version = _versions.FirstOrDefault(v => v.Sha256 == hash);
        var change = MemoryFileChange.Unchanged;
        if (version is null)
        {
            change = _versions.Count == 0 ? MemoryFileChange.Created : MemoryFileChange.Versioned;
            var knownBase = _versions.Any(v => v.Number == baseVersion) ? baseVersion : null;
            version = MemoryFileVersion.Create(
                Id, NextNumber(), content, hash, machineId, knownBase, now, provenance, MemoryWrittenAtPolicy.Accept(writtenAt, now));
            _versions.Add(version);

            // New content is an edit made after the delete: the file is back.
            DeletedAt = null;
        }
        else if (DeletedAt is not null)
        {
            // Old content says nothing new. Recording the copy would move the deleted file's current version to whatever
            // that machine holds, and an edit would then start from it.
            return new MemoryFileRecorded(MemoryFileChange.Unchanged, version.Number);
        }

        var copy = CopyOn(machineId, folder);
        var copyChanged = copy is null || copy.Holds(version.Number, now);
        if (copy is null)
            _copies.Add(MemoryFileCopy.Create(Id, machineId, folder, version.Number, now));

        if (change != MemoryFileChange.Unchanged || copyChanged)
        {
            UpdatedAt = now;
            RaiseDomainEvent(new MemoryFileChanged(OwnerId, Id));
        }

        return new MemoryFileRecorded(change, version.Number);
    }

    /// <summary>Marks the file deleted in <paramref name="folder"/> on <paramref name="machineId"/>, keeping it and its versions.</summary>
    /// <returns><see cref="MemoryFileChange.MarkedDeleted"/> (raising <see cref="MemoryFileChanged"/>), or <see cref="MemoryFileChange.Unchanged"/> when it already was.</returns>
    /// <remarks>
    /// A checkout that never sent the file got it from another machine (a pull) and deleted it. It gets a copy, at
    /// the current version and marked deleted, so the other machines are told where it was deleted and a file
    /// deleted on every machine that had it is <see cref="MemoryFileCurrent.DeletedEverywhere"/> (protostar-cli#47).
    /// </remarks>
    public MemoryFileRecorded MarkDeleted(Guid machineId, string folder, DateTimeOffset now)
    {
        if (IsErased)
            return new MemoryFileRecorded(MemoryFileChange.Erased, null);

        var copy = CopyOn(machineId, folder);
        if (copy is null)
        {
            copy = MemoryFileCopy.Create(Id, machineId, folder, Current().Version, now);
            _copies.Add(copy);
        }

        if (!copy.MarkDeleted(now))
            return new MemoryFileRecorded(MemoryFileChange.Unchanged, copy.VersionNumber);

        UpdatedAt = now;
        RaiseDomainEvent(new MemoryFileChanged(OwnerId, Id));
        return new MemoryFileRecorded(MemoryFileChange.MarkedDeleted, copy.VersionNumber);
    }

    /// <summary>Records that the copy in <paramref name="folder"/> on <paramref name="machineId"/> took <paramref name="version"/> in a pull (registry#101).</summary>
    /// <returns>
    /// <see cref="MemoryPulledChange.Recorded"/> (raising <see cref="MemoryFileChanged"/>) when the copy now holds it,
    /// <see cref="MemoryPulledChange.Unchanged"/> when it already did, or <see cref="MemoryPulledChange.NotCurrent"/>
    /// when the version is no longer the file's current one, which records nothing.
    /// </returns>
    /// <remarks>
    /// <para>
    /// A pull writes the current version into a checkout; without this the registry knew only the machines that sent a
    /// file, so a machine that only pulled it was missing from the listing. The copy is the same one a push from that
    /// checkout keeps, so its next push of the file is <see cref="MemoryFileChange.Unchanged"/>.
    /// </para>
    /// <para>
    /// Only the current version is recorded. A pull reports after it downloaded, and another machine may have sent a
    /// newer version in between: a copy pointed at the older one now would be the most recently changed present copy,
    /// and <see cref="Current"/> would go back to it, reverting everyone's next pull. A file deleted everywhere is never
    /// written by a pull, so it is never current either.
    /// </para>
    /// </remarks>
    public MemoryPulledChange RecordPulled(Guid machineId, string folder, int version, DateTimeOffset now)
    {
        if (_versions.Count == 0 || Current() is not { DeletedEverywhere: false } current || current.Version != version)
            return MemoryPulledChange.NotCurrent;

        var copy = CopyOn(machineId, folder);
        if (copy is null)
            _copies.Add(MemoryFileCopy.Create(Id, machineId, folder, version, now));
        else if (!copy.Holds(version, now))
            return MemoryPulledChange.Unchanged;

        UpdatedAt = now;
        RaiseDomainEvent(new MemoryFileChanged(OwnerId, Id));
        return MemoryPulledChange.Recorded;
    }

    /// <summary>Writes <paramref name="content"/> as the file's current version, from no machine's folder (protostar-cli#164).</summary>
    /// <param name="machineId">The machine the write was made on, kept as the version's sender when the content is new.</param>
    /// <param name="baseVersion">
    /// The version the writer edited; <c>null</c> to create the file. A create is refused while the file is present
    /// anywhere; one deleted everywhere is created again and continues its version numbers.
    /// </param>
    /// <returns>What changed, and the version that is now current.</returns>
    /// <exception cref="MemoryWriteRefusedException">The base is not the current version, or a create names a file in use.</exception>
    /// <exception cref="MemoryFileTooLargeException">The content is over <see cref="MemoryFileSizePolicy.MaxBytes"/>.</exception>
    /// <remarks>
    /// <para>
    /// Unlike <see cref="Record"/>, which says what one checkout holds, a write says what the file should be: the CLI's
    /// <c>memory create</c> and <c>memory edit</c>, which work on the registry's version and need no checkout. The written
    /// version is current until a copy changes after it (<see cref="Current"/>), and the machines that pull it next
    /// fast-forward to it, since its base is the version they hold.
    /// </para>
    /// <para>
    /// An edit whose content is already the current version's changes nothing, even from an older base: nothing would
    /// be lost by taking it. Content equal to an older version points the file back at that version, as a revert does
    /// in <see cref="Record"/>.
    /// </para>
    /// <para>
    /// A write is deliberate, so it brings back a file deleted from the registry: an edit from the version it was
    /// deleted at, or a create. An erased file can only be created again; its numbers continue after the erased ones,
    /// so no machine that still remembers an erased version number takes the new file for it.
    /// </para>
    /// </remarks>
    public MemoryFileRecorded Write(Guid machineId, byte[] content, int? baseVersion, DateTimeOffset now, Provenance? provenance = null)
    {
        MemoryFileSizePolicy.Check(Path, content.LongLength);

        var hash = Sha256Hash.Of(content);
        if (IsErased && baseVersion is not null)
            throw new MemoryFileErasedException($"{Path.Value} was erased with every version. Create it again instead.");

        var current = _versions.Count == 0 ? null : Current();
        if (current is not null)
        {
            var currentHash = _versions.Single(v => v.Number == current.Version).Sha256;
            if (baseVersion is null && !current.DeletedEverywhere)
                throw new MemoryWriteRefusedException(current.Version, exists: true, $"{Path.Value} already exists, at version {current.Version}. Edit it instead.");
            if (baseVersion is not null)
            {
                // Only unchanged and stale are taken from the version line: a memory file's numbers are content-addressed,
                // so a new number comes from NextNumber below. Content a file deleted everywhere had is not unchanged:
                // the write brings it back.
                var decision = VersionLine.Decide(current.Version, current.DeletedEverywhere ? null : currentHash, hash, baseVersion, firstNumber: 1);
                if (decision.Outcome == VersionOutcome.Unchanged)
                    return new MemoryFileRecorded(MemoryFileChange.Unchanged, current.Version);
                if (decision.Outcome == VersionOutcome.Stale)
                    throw new MemoryWriteRefusedException(
                        current.Version, exists: false,
                        $"{Path.Value} was edited from version {baseVersion}, but the registry is at version {current.Version}: it changed elsewhere meanwhile.");
            }
        }

        var version = _versions.FirstOrDefault(v => v.Sha256 == hash);
        var change = MemoryFileChange.Unchanged;
        if (version is null)
        {
            change = _versions.Count == 0 ? MemoryFileChange.Created : MemoryFileChange.Versioned;
            var knownBase = _versions.Any(v => v.Number == baseVersion) ? baseVersion : null;
            version = MemoryFileVersion.Create(Id, NextNumber(), content, hash, machineId, knownBase, now, provenance);
            _versions.Add(version);
        }

        WrittenVersion = version.Number;
        WrittenAt = now;
        DeletedAt = null;
        ErasedAt = null;
        UpdatedAt = now;
        RaiseDomainEvent(new MemoryFileChanged(OwnerId, Id));
        return new MemoryFileRecorded(change, version.Number);
    }

    /// <summary>The version a checkout that does not have the file yet should take, and whether every copy has deleted it.</summary>
    /// <remarks>
    /// <para>
    /// The current version is the one the most recently changed present copy holds, not the highest number: a machine
    /// that reverted a note to earlier content points its copy at the earlier version, and that is what it holds now.
    /// A direct <see cref="Write"/> counts as a present copy changed when it was written.
    /// </para>
    /// <para>
    /// A copy deleted on one machine says nothing about the others, so deleted copies count only when no copy is
    /// present; then the current version is what the most recently changed copy last held, and
    /// <see cref="MemoryFileCurrent.DeletedEverywhere"/> is set. A written version is deleted everywhere only once
    /// every copy is deleted and one was deleted after the write: deleting the file from a machine that took the
    /// written version is how a write is deleted, and a deletion from before the write says nothing about it.
    /// </para>
    /// <para>
    /// A file deleted from the registry (<see cref="DeletedAt"/>) is deleted everywhere whatever its copies say, at the
    /// version they point at. An erased file has no version: call this only when <see cref="IsErased"/> is false.
    /// </para>
    /// </remarks>
    public MemoryFileCurrent Current()
    {
        if (IsErased)
            throw new InvalidOperationException($"{Path.Value} was erased and has no version; check IsErased first.");

        var current = CurrentOfCopies();
        return DeletedAt is null ? current : current with { DeletedEverywhere = true };
    }

    /// <summary>Deletes the file from the registry for every machine, keeping its versions.</summary>
    /// <returns><see cref="MemoryFileChange.Deleted"/> (raising <see cref="MemoryFileChanged"/>), or <see cref="MemoryFileChange.Unchanged"/> when it already was.</returns>
    /// <remarks>
    /// The CLI's <c>memory delete</c>. The file is then <see cref="MemoryFileCurrent.DeletedEverywhere"/>, so pulls stop
    /// writing it and search stops finding it, while every version can still be read by number. No machine's copy is
    /// touched: a machine's files are its own, and a later edit on any of them brings the file back.
    /// </remarks>
    public MemoryFileChange Delete(DateTimeOffset now)
    {
        if (DeletedAt is not null)
            return MemoryFileChange.Unchanged;

        DeletedAt = now;
        UpdatedAt = now;
        RaiseDomainEvent(new MemoryFileChanged(OwnerId, Id));
        return MemoryFileChange.Deleted;
    }

    /// <summary>Erases every version of the file, keeping only the path, the numbers used and the hashes of what was erased.</summary>
    /// <returns>How many versions were erased; 0 when the file already was.</returns>
    /// <remarks>
    /// <para>
    /// The CLI's <c>memory delete --all-versions</c>, for a secret written into a note. The versions and copies are removed
    /// (the persistence layer deletes their rows), and the file stays as a marker: every push of it is refused until it is
    /// created again (<see cref="Write"/>), and a push of any erased content is refused after that too.
    /// </para>
    /// <para>
    /// The caller removes the file's search entries in the same save: the index holds its text, and an entry left until the
    /// re-index after commit would keep the secret searchable if that failed.
    /// </para>
    /// </remarks>
    public int Erase(DateTimeOffset now)
    {
        if (IsErased)
            return 0;

        var erased = _versions.Count;
        foreach (var version in _versions)
        {
            if (!ErasedHashes.Contains(version.Sha256.Value))
                ErasedHashes.Add(version.Sha256.Value);
        }

        ErasedThrough = NextNumber() - 1;
        _versions.Clear();
        _copies.Clear();
        WrittenVersion = null;
        WrittenAt = null;
        DeletedAt ??= now;
        ErasedAt = now;
        UpdatedAt = now;
        RaiseDomainEvent(new MemoryFileChanged(OwnerId, Id));
        return erased;
    }

    /// <summary>Whether the checkout in <paramref name="folder"/> on <paramref name="machineId"/> is the only one that ever held the file.</summary>
    /// <remarks>
    /// False for a file with no copies (one only ever written), since then no folder can claim it. Deleted copies count: a
    /// folder that deleted the file still held it, and another folder's deleted copy says the note was that folder's too.
    /// </remarks>
    public bool HeldOnlyBy(Guid machineId, string folder) =>
        _copies.Count > 0 && _copies.All(c => c.MachineId == machineId && c.Folder == folder);

    /// <summary>Files this file under <paramref name="projectId"/>, the project its folder now belongs to: the one that replaced its stand-in (ADR 0008), or the one its folder was linked to.</summary>
    /// <remarks>For a file the destination has no file at this path for; otherwise <see cref="Absorb"/> it. Versions, numbers and copies stay as they are.</remarks>
    public void MoveTo(Guid projectId, DateTimeOffset now)
    {
        if (projectId == ProjectId)
            return;
        ProjectId = projectId;
        UpdatedAt = now;
        RaiseDomainEvent(new MemoryFileChanged(OwnerId, Id));
    }

    /// <summary>Takes in <paramref name="other"/>, the same path's file of a stand-in this file's project replaced or of a folder linked to it, so nothing it held is lost (ADR 0008).</summary>
    /// <returns>Each of <paramref name="other"/>'s version numbers, with the number its content has in this file now.</returns>
    /// <exception cref="InvalidOperationException">The two files are of different owners or paths, or are one file.</exception>
    /// <remarks>
    /// <para>
    /// Whatever else is taken in, <paramref name="other"/>'s id and the ids it had absorbed become this file's
    /// (<see cref="AbsorbedIds"/>), even when this file is erased, so a client holding the old id still finds the file (ADR 0009).
    /// </para>
    /// <para>
    /// The result is what this file would hold had the stand-in's pushes been filed here from the start. Each of the other
    /// file's versions, oldest first, is matched by content: content this file already has keeps that version's number, new
    /// content becomes the next number here, with its sender, its time and its base (renumbered) kept. No content of either
    /// file is dropped, and none is stored twice.
    /// </para>
    /// <para>
    /// The other file's copies come across pointing at the renumbered versions, unless this file already has a copy for the same
    /// machine and folder, in which case the one changed last is kept. <see cref="Current"/> is then decided as always: the
    /// most recently changed present copy, so another machine pulls the stand-in's version only if it is the newest, and then
    /// as a parallel edit, never over its own.
    /// </para>
    /// <para>
    /// The rules of <see cref="Record"/> hold. Content erased from either file is never taken in, and an erased file takes
    /// nothing in. New content brings a file deleted from the registry back; old content does not, and then the copies are
    /// left out, as a push of that content records none. A file the stand-in deleted from the registry gives only its
    /// history. A later write (<see cref="Write"/>) in the other file stays the written version.
    /// </para>
    /// </remarks>
    public IReadOnlyDictionary<int, int> Absorb(MemoryFile other, DateTimeOffset now)
    {
        if (other.Id == Id || other.OwnerId != OwnerId || other.Path != Path)
            throw new InvalidOperationException($"Only another file at {Path.Value} of the same owner can be taken into this one.");
        return TakeIn(other, now);
    }

    /// <summary>Moves the file by hand to <paramref name="path"/> in <paramref name="projectId"/>, keeping its id, versions and numbers (registry#161).</summary>
    /// <exception cref="MemoryFileErasedException">The file was erased: it has no content to move.</exception>
    /// <remarks>
    /// <para>
    /// Unlike <see cref="MoveTo"/>, which follows a folder, this moves the file away from the folders that held it: they stay in
    /// the project the file leaves. So its copies are dropped: a copy names a checkout of the file's project, and one left behind
    /// would claim a checkout the new project does not have, and would pin the version every other machine takes for as long as
    /// it stayed the most recently changed. The version that was current becomes the written version, at the time it became
    /// current, so <see cref="Current"/> answers it until a checkout of the new project sends or pulls the file.
    /// </para>
    /// <para>
    /// A file deleted on every machine stays deleted (<see cref="DeletedAt"/>), and the machines that held it in the old project
    /// stop finding it there: it moved, it was not deleted.
    /// </para>
    /// </remarks>
    public void MoveByHand(Guid projectId, RelativePath path, DateTimeOffset now)
    {
        LeaveCheckouts();
        ProjectId = projectId;
        Path = path;
        UpdatedAt = now;
        RaiseDomainEvent(new MemoryFileChanged(OwnerId, Id));
    }

    /// <summary>Takes in <paramref name="moving"/>, a file moved by hand to this file's project and path, so nothing it held is lost (registry#161).</summary>
    /// <returns>Each of <paramref name="moving"/>'s version numbers, with the number its content has in this file now.</returns>
    /// <exception cref="InvalidOperationException">The two files are of different owners, or are one file.</exception>
    /// <exception cref="MemoryFileErasedException">Either file was erased: this one would take nothing in, and the other has nothing.</exception>
    /// <remarks>
    /// As <see cref="Absorb"/>, after <paramref name="moving"/> leaves its checkouts as <see cref="MoveByHand"/> describes. Its
    /// current version then takes part in <see cref="Current"/> at the time it became current: when it is newer than every copy
    /// here, it is current, and the machines of this project get it as a parallel edit (a conflict copy beside theirs, or a line
    /// merge of <c>MEMORY.md</c>); otherwise it is kept as history only.
    /// </remarks>
    public IReadOnlyDictionary<int, int> TakeInMoved(MemoryFile moving, DateTimeOffset now)
    {
        if (moving.Id == Id || moving.OwnerId != OwnerId)
            throw new InvalidOperationException("Only another file of the same owner can be taken into this one.");
        if (IsErased)
            throw new MemoryFileErasedException($"{Path.Value} was erased with every version, so it takes nothing in.");

        moving.LeaveCheckouts();
        return TakeIn(moving, now);
    }

    // The checkouts that held the file stay where they are: their copies go, and the current version is kept as the written one.
    private void LeaveCheckouts()
    {
        if (IsErased)
            throw new MemoryFileErasedException($"{Path.Value} was erased with every version, so there is nothing of it to move.");

        var (version, deletedEverywhere) = CurrentOfCopies();
        var present = _copies.Where(c => c.DeletedAt is null).MaxBy(c => c.UpdatedAt);
        var since = version == WrittenVersion && WrittenAt is { } written && (present is null || present.UpdatedAt < written)
            ? written
            : (present ?? _copies.MaxBy(c => c.UpdatedAt))?.UpdatedAt ?? UpdatedAt;
        if (deletedEverywhere)
            DeletedAt ??= since;
        _copies.Clear();
        (WrittenVersion, WrittenAt) = (version, since);
    }

    private IReadOnlyDictionary<int, int> TakeIn(MemoryFile other, DateTimeOffset now)
    {
        foreach (var hash in other.ErasedHashes.Where(h => !ErasedHashes.Contains(h)))
            ErasedHashes.Add(hash);
        foreach (var absorbed in other.AbsorbedIds.Prepend(other.Id).Where(i => !AbsorbedIds.Contains(i)))
            AbsorbedIds.Add(absorbed);

        var numbers = new Dictionary<int, int>();
        if (IsErased)
            return numbers;

        var added = false;
        foreach (var version in other._versions.OrderBy(v => v.Number))
        {
            if (ErasedHashes.Contains(version.Sha256.Value))
                continue;
            if (_versions.FirstOrDefault(v => v.Sha256 == version.Sha256) is { } same)
            {
                numbers[version.Number] = same.Number;
                continue;
            }

            int? baseNumber = version.BaseNumber is { } b && numbers.TryGetValue(b, out var renumbered) ? renumbered : null;
            var taken = MemoryFileVersion.Create(Id, NextNumber(), version.Content, version.Sha256, version.MachineId, baseNumber, version.CreatedAt, version.Provenance, version.WrittenAt);
            _versions.Add(taken);
            numbers[version.Number] = taken.Number;
            added = true;
        }

        if (added)
            DeletedAt = null;

        if (other.DeletedAt is null && DeletedAt is null)
        {
            foreach (var copy in other._copies.Where(c => numbers.ContainsKey(c.VersionNumber)))
            {
                var mine = CopyOn(copy.MachineId, copy.Folder);
                if (mine is null)
                    _copies.Add(MemoryFileCopy.Create(Id, copy.MachineId, copy.Folder, numbers[copy.VersionNumber], copy.UpdatedAt, copy.DeletedAt));
                else if (mine.UpdatedAt < copy.UpdatedAt)
                    mine.Mirror(copy, numbers[copy.VersionNumber]);
            }

            if (other.WrittenAt is { } writtenAt && other.WrittenVersion is { } written && numbers.ContainsKey(written) && !(WrittenAt >= writtenAt))
                (WrittenVersion, WrittenAt) = (numbers[written], writtenAt);
        }

        UpdatedAt = now;
        RaiseDomainEvent(new MemoryFileChanged(OwnerId, Id));
        return numbers;
    }

    /// <summary>Files <paramref name="machineId"/>'s copy kept by <paramref name="from"/> under <paramref name="to"/> instead. Returns whether a copy moved.</summary>
    /// <remarks>
    /// A stand-in's copies are filed by the harness folder's name, since no one knew its directory (ADR 0008); once the
    /// folder is placed they belong to its checkout, so the next push from there finds them, and a deletion there is
    /// recorded on them. If a copy is already filed under <paramref name="to"/>, the one changed last is kept. Nothing
    /// else changes: the copy says what that checkout held, and when.
    /// </remarks>
    public bool RefileCopy(Guid machineId, string from, string to)
    {
        if (from == to || CopyOn(machineId, from) is not { } moving)
            return false;
        if (CopyOn(machineId, to) is { } there)
        {
            if (there.UpdatedAt < moving.UpdatedAt)
                there.Mirror(moving, moving.VersionNumber);
            _copies.Remove(moving);
            return true;
        }

        moving.FileUnder(to);
        return true;
    }

    // The next version number: after every kept version and every erased one.
    private int NextNumber() => Math.Max(_versions.Count == 0 ? 0 : _versions.Max(v => v.Number), ErasedThrough ?? 0) + 1;

    private MemoryFileCurrent CurrentOfCopies()
    {
        var present = _copies.Where(c => c.DeletedAt is null).MaxBy(c => c.UpdatedAt);
        if (WrittenAt is { } writtenAt && (present?.UpdatedAt ?? DateTimeOffset.MinValue) < writtenAt &&
            !(present is null && _copies.Any(c => c.DeletedAt > writtenAt)))
            return new MemoryFileCurrent(WrittenVersion!.Value, false);
        if (present is not null)
            return new MemoryFileCurrent(present.VersionNumber, false);

        // Every file has a copy or a write, and a file never deleted after its write returned above: so there is a
        // copy here, and the last one changed is later than any write.
        var last = _copies.MaxBy(c => c.UpdatedAt)!;
        return new MemoryFileCurrent(last.VersionNumber, true);
    }

    private MemoryFileCopy? CopyOn(Guid machineId, string folder) =>
        _copies.FirstOrDefault(c => c.MachineId == machineId && c.Folder == folder);
}

/// <summary>One distinct content of a <see cref="MemoryFile"/>, stored verbatim.</summary>
public sealed class MemoryFileVersion
{
    private MemoryFileVersion()
    {
    }

    public Guid Id { get; private set; }

    public Guid MemoryFileId { get; private set; }

    /// <summary>Numbered per file from 1, in the order the registry first saw each content.</summary>
    public int Number { get; private set; }

    /// <summary>The file's bytes, verbatim.</summary>
    public byte[] Content { get; private set; } = default!;

    /// <summary>The size of <see cref="Content"/> in bytes, kept for listing without loading it.</summary>
    public long Size { get; private set; }

    /// <summary>SHA-256 of <see cref="Content"/>.</summary>
    public Sha256Hash Sha256 { get; private set; } = default!;

    /// <summary>The machine that first sent this content.</summary>
    public Guid MachineId { get; private set; }

    /// <summary>The version this content was edited from, as the sending machine last synced it; <c>null</c> when unknown or none.</summary>
    /// <remarks>
    /// Lets a machine pulling the file tell a version that builds on what it has (its base is among this version's
    /// ancestors) from one made in parallel on another machine (protostar-cli#47). The number alone cannot: a
    /// machine that never saw version 1 still sends version 2.
    /// </remarks>
    public int? BaseNumber { get; private set; }

    /// <summary>When the registry first stored this content.</summary>
    public DateTimeOffset CreatedAt { get; private set; }

    /// <summary>When the content was last written on the machine that first sent it, as that machine said (registry#227); <c>null</c> when it did not say.</summary>
    /// <remarks>
    /// Kept by <see cref="MemoryWrittenAtPolicy"/>: never after <see cref="CreatedAt"/>, never before the Unix epoch. A reader
    /// dates the version by <see cref="DatedAt"/>. Only the push that creates the version sets it: content sent again, a pull
    /// or a copy record never moves it, and a version taken in by a move or merge keeps it.
    /// </remarks>
    public DateTimeOffset? WrittenAt { get; private set; }

    /// <summary>When the content was written: <see cref="WrittenAt"/> when known, else <see cref="CreatedAt"/>.</summary>
    public DateTimeOffset DatedAt => WrittenAt ?? CreatedAt;

    /// <summary>Where this content first came from, captured when it was sent (ADR 0012); <c>null</c> for a version stored before that.</summary>
    /// <remarks>A version taken in by a move or merge keeps the provenance it had.</remarks>
    public Provenance? Provenance { get; private set; }

    internal static MemoryFileVersion Create(
        Guid memoryFileId, int number, byte[] content, Sha256Hash hash, Guid machineId, int? baseNumber, DateTimeOffset now, Provenance? provenance = null,
        DateTimeOffset? writtenAt = null) => new()
    {
        Id = Guid.NewGuid(),
        MemoryFileId = memoryFileId,
        Number = number,
        Content = (byte[])content.Clone(),
        Size = content.LongLength,
        Sha256 = hash,
        MachineId = machineId,
        BaseNumber = baseNumber,
        CreatedAt = now,
        WrittenAt = writtenAt,
        Provenance = provenance,
    };
}

/// <summary>A checkout that backs a <see cref="MemoryFile"/> up: one machine and folder, the version it last sent, and whether it was deleted there.</summary>
/// <remarks>
/// Keyed by folder as well as machine because two clones of one repo on one machine are the same project but keep
/// separate memory folders. For a git checkout the folder is the main worktree, so its worktrees share one copy, as
/// they share one memory folder in the harness.
/// </remarks>
public sealed class MemoryFileCopy
{
    private MemoryFileCopy()
    {
    }

    public Guid Id { get; private set; }

    public Guid MemoryFileId { get; private set; }

    public Guid MachineId { get; private set; }

    /// <summary>The folder the memory belongs to on that machine: the main worktree for git, else the working directory.</summary>
    public string Folder { get; private set; } = default!;

    /// <summary>The version this copy last sent, or took in a pull (<see cref="MemoryFile.RecordPulled"/>).</summary>
    public int VersionNumber { get; private set; }

    /// <summary>When the file was found deleted on this copy; <c>null</c> while it is present.</summary>
    public DateTimeOffset? DeletedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    internal static MemoryFileCopy Create(Guid memoryFileId, Guid machineId, string folder, int versionNumber, DateTimeOffset now, DateTimeOffset? deletedAt = null) => new()
    {
        Id = Guid.NewGuid(),
        MemoryFileId = memoryFileId,
        MachineId = machineId,
        Folder = folder,
        VersionNumber = versionNumber,
        DeletedAt = deletedAt,
        UpdatedAt = now,
    };

    /// <summary>Takes <paramref name="source"/>'s state, at <paramref name="versionNumber"/>: the same checkout's later word, from a file being absorbed.</summary>
    internal void Mirror(MemoryFileCopy source, int versionNumber)
    {
        VersionNumber = versionNumber;
        DeletedAt = source.DeletedAt;
        UpdatedAt = source.UpdatedAt;
    }

    /// <summary>Files the copy under <paramref name="folder"/>, keeping what it says the checkout held and when.</summary>
    internal void FileUnder(string folder) => Folder = folder;

    /// <summary>Points the copy at <paramref name="versionNumber"/>, present. Returns whether anything changed.</summary>
    internal bool Holds(int versionNumber, DateTimeOffset now)
    {
        if (VersionNumber == versionNumber && DeletedAt is null)
            return false;
        VersionNumber = versionNumber;
        DeletedAt = null;
        UpdatedAt = now;
        return true;
    }

    /// <summary>Marks the copy deleted. Returns whether it was present.</summary>
    internal bool MarkDeleted(DateTimeOffset now)
    {
        if (DeletedAt is not null)
            return false;
        DeletedAt = now;
        UpdatedAt = now;
        return true;
    }
}

/// <summary>What recording or deleting a memory file did.</summary>
public enum MemoryFileChange
{
    /// <summary>The file was new to the registry; its first version was stored.</summary>
    Created,

    /// <summary>The content was new for this file; a new version was stored and the earlier ones kept.</summary>
    Versioned,

    /// <summary>Nothing new was stored: the content was already a version, or the copy was already marked deleted.</summary>
    Unchanged,

    /// <summary>The file was marked deleted on the sending checkout; it and its versions are kept.</summary>
    MarkedDeleted,

    /// <summary>A deletion of a path the registry has no file for; nothing to mark.</summary>
    Unknown,

    /// <summary>The file was deleted from the registry for every machine (<see cref="MemoryFile.Delete"/>); its versions are kept.</summary>
    Deleted,

    /// <summary>The file, or this content, was erased (<see cref="MemoryFile.Erase"/>); nothing was recorded.</summary>
    Erased,
}

/// <summary>What recording a pulled file did (<see cref="MemoryFile.RecordPulled"/>).</summary>
public enum MemoryPulledChange
{
    /// <summary>The checkout's copy now holds the version: it was new, or held another version, or was marked deleted.</summary>
    Recorded,

    /// <summary>The copy already held the version.</summary>
    Unchanged,

    /// <summary>The version is not the file's current one any more (or the file is deleted everywhere); nothing recorded.</summary>
    NotCurrent,

    /// <summary>The project has no memory file at that path; nothing recorded.</summary>
    Unknown,
}

/// <summary>The outcome of <see cref="MemoryFile.Current"/>.</summary>
/// <param name="Version">The version a checkout without the file should take.</param>
/// <param name="DeletedEverywhere">Whether every copy has deleted the file.</param>
public sealed record MemoryFileCurrent(int Version, bool DeletedEverywhere);

/// <summary>The outcome of <see cref="MemoryFile.Record"/> or <see cref="MemoryFile.MarkDeleted"/>.</summary>
/// <param name="Change">What changed.</param>
/// <param name="Version">The version the sending copy points at; <c>null</c> for <see cref="MemoryFileChange.Unknown"/>.</param>
public sealed record MemoryFileRecorded(MemoryFileChange Change, int? Version);
