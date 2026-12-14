using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Tests.Common;

/// <summary>The contract of <see cref="DeleteConfirmation"/>: a delete through MCP goes ahead only when confirm names the item in full.</summary>
public sealed class DeleteConfirmationTests
{
    [Fact]
    public void The_full_name_confirms()
    {
        Assert.Null(DeleteConfirmation.Problem("notes", "notes"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public void A_missing_confirm_is_refused_and_names_the_value_wanted(string? confirm)
    {
        var problem = DeleteConfirmation.Problem("notes", confirm);

        Assert.NotNull(problem);
        Assert.Contains("'notes'", problem);
    }

    [Theory]
    [InlineData("note")]
    [InlineData("n")]
    public void A_prefix_is_refused_as_only_the_start(string confirm)
    {
        Assert.Contains("only the start", DeleteConfirmation.Problem("notes", confirm));
    }

    [Theory]
    [InlineData("notes2")]
    [InlineData("other")]
    [InlineData(" notes")]
    [InlineData("notes ")]
    [InlineData("Notes")]
    public void Anything_else_is_refused_without_trimming_or_ignoring_case(string confirm)
    {
        Assert.NotNull(DeleteConfirmation.Problem("notes", confirm));
    }

    [Fact]
    public void A_session_id_may_differ_in_case_when_asked_to_ignore_it_but_not_be_a_prefix()
    {
        const string id = "0a1b2c3d-4e5f-6789-abcd-ef0123456789";

        Assert.Null(DeleteConfirmation.Problem(id, id.ToUpperInvariant(), ignoreCase: true));
        Assert.Contains("only the start", DeleteConfirmation.Problem(id, id[..8].ToUpperInvariant(), ignoreCase: true));
    }

    [Fact]
    public void A_project_item_is_named_after_its_project()
    {
        Assert.Equal("github.com/example/demo/deploy", DeleteConfirmation.FullName("deploy", "github.com/example/demo"));
        Assert.Equal("deploy", DeleteConfirmation.FullName("deploy", null));
        Assert.NotNull(DeleteConfirmation.Problem(DeleteConfirmation.FullName("deploy", "github.com/example/demo"), "deploy"));
    }
}
