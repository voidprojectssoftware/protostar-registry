using System.Text;
using Protostar.Registry.Api.Memory;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Tests.Memory.Domain;

/// <summary>Contract tests for when a memory version was written (registry#227): <see cref="MemoryWrittenAtPolicy"/> and <see cref="MemoryFile.Record"/>.</summary>
public sealed class MemoryWrittenAtTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
    private static readonly Guid Laptop = Guid.NewGuid();
    private static readonly Guid Desktop = Guid.NewGuid();
    private const string Repo = "/home/me/src/repo";

    private static readonly Guid Owner = Guid.NewGuid();

    private static MemoryFile NewFile() => MemoryFile.Create(Owner, Guid.NewGuid(), RelativePath.FromTrusted("MEMORY.md"), Now);

    private static byte[] Text(string text) => Encoding.UTF8.GetBytes(text);

    [Fact]
    public void No_written_time_keeps_none() => Assert.Null(MemoryWrittenAtPolicy.Accept(null, Now));

    [Fact]
    public void A_time_in_the_past_is_kept_in_utc()
    {
        var sent = new DateTimeOffset(2026, 11, 15, 9, 30, 0, TimeSpan.FromHours(-5));

        var kept = MemoryWrittenAtPolicy.Accept(sent, Now);

        Assert.Equal(sent, kept);
        Assert.Equal(TimeSpan.Zero, kept!.Value.Offset);
    }

    [Fact]
    public void The_unix_epoch_itself_is_kept() => Assert.Equal(DateTimeOffset.UnixEpoch, MemoryWrittenAtPolicy.Accept(DateTimeOffset.UnixEpoch, Now));

    [Fact]
    public void A_time_before_the_unix_epoch_is_dropped() =>
        Assert.Null(MemoryWrittenAtPolicy.Accept(DateTimeOffset.UnixEpoch.AddTicks(-1), Now));

    [Fact]
    public void A_time_after_now_by_more_than_the_skew_is_dropped() =>
        Assert.Null(MemoryWrittenAtPolicy.Accept(Now + MemoryWrittenAtPolicy.AllowedSkew + TimeSpan.FromSeconds(1), Now));

    [Theory]
    [InlineData(1)]
    [InlineData(300)]
    public void A_time_after_now_within_the_skew_is_kept_as_now(int seconds) =>
        Assert.Equal(Now, MemoryWrittenAtPolicy.Accept(Now.AddSeconds(seconds), Now));

    [Fact]
    public void A_new_version_keeps_its_written_time_and_when_it_was_stored()
    {
        var file = NewFile();
        var written = Now.AddDays(-30);

        file.Record(Laptop, Repo, Text("a"), Now, writtenAt: written);

        var version = Assert.Single(file.Versions);
        Assert.Equal(written, version.WrittenAt);
        Assert.Equal(Now, version.CreatedAt);
        Assert.Equal(written, version.DatedAt);
    }

    [Fact]
    public void A_version_pushed_without_a_written_time_is_dated_when_it_was_stored()
    {
        var file = NewFile();

        file.Record(Laptop, Repo, Text("a"), Now);

        var version = Assert.Single(file.Versions);
        Assert.Null(version.WrittenAt);
        Assert.Equal(Now, version.DatedAt);
    }

    [Fact]
    public void A_written_time_from_a_clock_far_ahead_is_dropped_on_the_version()
    {
        var file = NewFile();

        file.Record(Laptop, Repo, Text("a"), Now, writtenAt: Now.AddDays(1));

        Assert.Equal(Now, Assert.Single(file.Versions).DatedAt);
    }

    [Fact]
    public void Content_the_file_already_has_never_moves_its_written_time()
    {
        var file = NewFile();
        var written = Now.AddDays(-30);
        file.Record(Laptop, Repo, Text("a"), Now, writtenAt: written);

        file.Record(Desktop, "/home/me/work/repo", Text("a"), Now.AddHours(1), writtenAt: Now.AddHours(1));
        file.RecordPulled(Guid.NewGuid(), "/home/me/elsewhere/repo", 1, Now.AddHours(2));

        Assert.Equal(written, Assert.Single(file.Versions).WrittenAt);
    }

    [Fact]
    public void A_version_taken_in_by_a_merge_keeps_its_written_time()
    {
        var written = Now.AddDays(-30);
        var standIn = NewFile();
        standIn.Record(Laptop, Repo, Text("from the stand-in"), Now, writtenAt: written);
        var file = NewFile();
        file.Record(Laptop, Repo, Text("the project's own"), Now);

        file.Absorb(standIn, Now.AddHours(1));

        Assert.Equal(written, file.Versions.Single(v => v.Number == 2).WrittenAt);
    }
}
