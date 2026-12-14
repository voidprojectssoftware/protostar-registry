using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Tests.Projects.Domain;

/// <summary>Contract tests for <see cref="ProjectReference"/>: the one rule for what a typed project argument names (registry#133).</summary>
public sealed class ProjectReferenceTests
{
    private static readonly ProjectCandidate Web = new(Guid.NewGuid(), "web", "github.com/acme/web");
    private static readonly ProjectCandidate Website = new(Guid.NewGuid(), "website", "github.com/acme/website");
    private static readonly ProjectCandidate Api = new(Guid.NewGuid(), "api", "github.com/acme/api-server");
    private static readonly ProjectCandidate ForkA = new(Guid.NewGuid(), "tools", "/home/me/tools");
    private static readonly ProjectCandidate ForkB = new(Guid.NewGuid(), "tools-2", "/home/me/tools-old");

    private static ProjectReferenceMatch Resolve(string? text, params ProjectCandidate[] projects) => ProjectReference.Resolve(text, projects);

    [Fact]
    public void An_id_names_that_project_exactly()
    {
        var match = Resolve(Website.Id.ToString(), Web, Website, Api);

        Assert.Equal((ProjectReferenceOutcome.Found, Website), (match.Outcome, match.Project));
    }

    [Fact]
    public void An_id_of_no_project_names_none_and_lists_every_project_by_name()
    {
        var match = Resolve(Guid.NewGuid().ToString(), Web, Api);

        Assert.Equal(ProjectReferenceOutcome.Unknown, match.Outcome);
        Assert.Equal([Api, Web], match.Candidates);
    }

    [Fact]
    public void A_whole_name_wins_over_the_projects_whose_names_contain_it()
    {
        var match = Resolve("WEB", Website, Web);

        Assert.Equal((ProjectReferenceOutcome.Found, Web), (match.Outcome, match.Project));
    }

    [Fact]
    public void Text_in_one_project_s_name_or_origin_names_it()
    {
        Assert.Equal(Api, Resolve("server", Web, Api).Project);
        Assert.Equal(Website, Resolve("SITE", Web, Website).Project);
    }

    [Fact]
    public void Text_in_several_projects_names_none_and_offers_them_in_the_order_given()
    {
        var match = Resolve("acme", Website, Web, Api);

        Assert.Equal(ProjectReferenceOutcome.Ambiguous, match.Outcome);
        Assert.Null(match.Project);
        Assert.Equal([Website, Web, Api], match.Candidates);
    }

    [Fact]
    public void Of_several_matches_the_one_whose_whole_origin_it_is_wins()
    {
        var match = Resolve("/home/me/tools", ForkA, ForkB);

        Assert.Equal((ProjectReferenceOutcome.Found, ForkA), (match.Outcome, match.Project));
    }

    [Fact]
    public void Surrounding_spaces_are_ignored()
    {
        Assert.Equal(Web, Resolve("  web ", Web, Website).Project);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData(" . ")]
    public void Blank_text_or_the_current_folder_is_invalid_with_a_reason(string? text)
    {
        var match = Resolve(text, Web);

        Assert.Equal(ProjectReferenceOutcome.Invalid, match.Outcome);
        Assert.False(string.IsNullOrEmpty(match.Problem));
        Assert.Empty(match.Candidates);
    }

    [Fact]
    public void No_project_at_all_is_unknown_with_no_candidates()
    {
        var match = Resolve("web");

        Assert.Equal(ProjectReferenceOutcome.Unknown, match.Outcome);
        Assert.Empty(match.Candidates);
    }
}
