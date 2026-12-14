using System.Text;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Skills;
using Xunit;

namespace Protostar.Registry.Tests.Memory.Domain;

/// <summary>Contract tests for moving one memory file by hand to another project (registry#161).</summary>
public sealed class MemoryFileMoveTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.UnixEpoch;
    private static readonly Guid Owner = Guid.NewGuid();
    private static readonly Guid Laptop = Guid.NewGuid();
    private static readonly Guid Desktop = Guid.NewGuid();
    private const string Parent = "/home/me/void-projects";
    private const string Repo = "/home/me/src/protostar";

    private static MemoryFile NewFile(string path = "notes.md") => MemoryFile.Create(Owner, Guid.NewGuid(), RelativePath.FromTrusted(path), T0);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    private static DateTimeOffset At(int minutes) => T0.AddMinutes(minutes);

    private static string Read(MemoryFile file, int version) => Encoding.UTF8.GetString(file.Versions.Single(v => v.Number == version).Content);

    [Fact]
    public void A_moved_file_keeps_its_id_versions_and_current_version_and_drops_the_old_folders_copies()
    {
        var file = NewFile();
        file.Record(Laptop, Parent, Text("a"), At(1));
        file.Record(Laptop, Parent, Text("b"), At(2), baseVersion: 1);
        file.Record(Desktop, Parent, Text("a"), At(3));
        var (id, project) = (file.Id, Guid.NewGuid());
        file.ClearDomainEvents();

        file.MoveByHand(project, RelativePath.FromTrusted("protostar.md"), At(4));

        Assert.Equal((id, project, "protostar.md"), (file.Id, file.ProjectId, file.Path.Value));
        Assert.Equal([1, 2], file.Versions.Select(v => v.Number).Order());
        Assert.Empty(file.Copies);
        Assert.Equal(new MemoryFileCurrent(1, false), file.Current());
        Assert.Single(file.DomainEvents);
    }

    [Fact]
    public void The_first_push_from_a_checkout_of_the_new_project_continues_the_file()
    {
        var file = NewFile();
        file.Record(Laptop, Parent, Text("a"), At(1));
        file.MoveByHand(Guid.NewGuid(), file.Path, At(2));

        var pulled = file.RecordPulled(Desktop, Repo, 1, At(3));
        var pushed = file.Record(Desktop, Repo, Text("a, edited"), At(4), baseVersion: 1);

        Assert.Equal(MemoryPulledChange.Recorded, pulled);
        Assert.Equal(new MemoryFileRecorded(MemoryFileChange.Versioned, 2), pushed);
        Assert.Equal(new MemoryFileCurrent(2, false), file.Current());
    }

    [Fact]
    public void A_file_deleted_on_every_machine_stays_deleted_after_a_move()
    {
        var file = NewFile();
        file.Record(Laptop, Parent, Text("a"), At(1));
        file.MarkDeleted(Laptop, Parent, At(2));

        file.MoveByHand(Guid.NewGuid(), file.Path, At(3));

        Assert.Equal(new MemoryFileCurrent(1, true), file.Current());
    }

    [Fact]
    public void An_erased_file_cannot_be_moved()
    {
        var file = NewFile();
        file.Record(Laptop, Parent, Text("secret"), At(1));
        file.Erase(At(2));

        Assert.Throws<MemoryFileErasedException>(() => file.MoveByHand(Guid.NewGuid(), file.Path, At(3)));
    }

    [Fact]
    public void Merging_a_moved_file_keeps_both_histories_and_the_moved_id_and_the_newer_content_is_current()
    {
        var there = NewFile("MEMORY.md");
        there.Record(Desktop, Repo, Text("repo index"), At(1));
        var moving = NewFile("index.md");
        moving.Record(Laptop, Parent, Text("parent index"), At(2));

        there.TakeInMoved(moving, At(3));

        Assert.Equal(["repo index", "parent index"], there.Versions.OrderBy(v => v.Number).Select(v => Read(there, v.Number)));
        Assert.Equal([moving.Id], there.AbsorbedIds);
        Assert.Equal(new MemoryFileCurrent(2, false), there.Current());
        Assert.Equal(Repo, Assert.Single(there.Copies).Folder);
    }

    [Fact]
    public void Merging_an_older_moved_file_keeps_its_history_and_the_destinations_content_current()
    {
        var moving = NewFile();
        moving.Record(Laptop, Parent, Text("parent note"), At(1));
        var there = NewFile();
        there.Record(Desktop, Repo, Text("repo note"), At(2));

        there.TakeInMoved(moving, At(3));

        Assert.Equal(2, there.Versions.Count);
        Assert.Equal(new MemoryFileCurrent(1, false), there.Current());
    }

    [Fact]
    public void An_erased_file_takes_no_moved_file_in()
    {
        var there = NewFile();
        there.Record(Desktop, Repo, Text("secret"), At(1));
        there.Erase(At(2));
        var moving = NewFile();
        moving.Record(Laptop, Parent, Text("note"), At(3));

        Assert.Throws<MemoryFileErasedException>(() => there.TakeInMoved(moving, At(4)));
        Assert.Single(moving.Copies);
    }
}
