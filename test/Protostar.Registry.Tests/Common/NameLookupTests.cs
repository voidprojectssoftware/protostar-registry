using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Projects;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="NameLookup"/>: which of a person's items of one name a lookup means (registry#181, registry#200).</summary>
public sealed class NameLookupTests
{
    private sealed record Item(string Label, Guid? ProjectId);

    private static readonly Guid Web = Guid.NewGuid();
    private static readonly Guid Website = Guid.NewGuid();
    private static readonly Guid Api = Guid.NewGuid();
    private static readonly Item Unscoped = new("unscoped", null);
    private static readonly Item OfWeb = new("web", Web);
    private static readonly Item OfWebsite = new("website", Website);
    private static readonly Item OfApi = new("api", Api);

    // The caller's projects a typed project argument resolves among, by ProjectReference's rule, before the name is decided.
    private static readonly ProjectCandidate[] Projects =
    [
        new(Web, "web", "github.com/acme/web"),
        new(Website, "website", "github.com/acme/website"),
        new(Api, "api", "github.com/acme/backend"),
    ];

    private static NameLookupResult<Item> Decide(NameScope scope, params Item[] named) => NameLookup.Decide(named, scope, i => i.ProjectId);

    // A lookup with project text as the services run it: the text names one project by the project rule, or the lookup is refused.
    private static (ProjectReferenceMatch Project, NameLookupResult<Item>? Name) LookUp(string projectText, params Item[] named)
    {
        var project = ProjectReference.Resolve(projectText, Projects);
        return (project, project.Project is { } found ? Decide(new NameScope(false, found.Id), named) : null);
    }

    [Fact]
    public void No_scope_and_one_item_finds_it_wherever_it_is()
    {
        var result = Decide(NameScope.Any, OfWeb);

        Assert.Equal((NameLookupOutcome.Found, OfWeb), (result.Outcome, result.Item));
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public void No_scope_and_items_in_two_scopes_is_ambiguous_with_both_as_candidates()
    {
        var result = Decide(NameScope.Any, Unscoped, OfWeb);

        Assert.Equal(NameLookupOutcome.Ambiguous, result.Outcome);
        Assert.Null(result.Item);
        Assert.Equal([Unscoped, OfWeb], result.Candidates);
    }

    [Fact]
    public void The_unscoped_scope_finds_only_the_unscoped_item()
    {
        var result = Decide(new NameScope(true, null), Unscoped, OfWeb, OfApi);

        Assert.Equal((NameLookupOutcome.Found, Unscoped), (result.Outcome, result.Item));
    }

    [Fact]
    public void A_project_scope_finds_only_that_projects_item()
    {
        var result = Decide(new NameScope(false, Api), Unscoped, OfWeb, OfApi);

        Assert.Equal((NameLookupOutcome.Found, OfApi), (result.Outcome, result.Item));
    }

    [Fact]
    public void A_project_scope_holding_no_item_of_the_name_is_not_found_with_the_items_elsewhere()
    {
        var result = Decide(new NameScope(false, Web), OfWebsite, OfApi);

        Assert.Equal(NameLookupOutcome.NotFound, result.Outcome);
        Assert.Equal([OfWebsite, OfApi], result.Candidates);
    }

    [Fact]
    public void Project_text_that_is_a_whole_name_finds_that_projects_item_over_projects_whose_names_hold_it()
    {
        // Before registry#200 "web" matched web and website alike, so an item of the name in both was ambiguous.
        var (project, name) = LookUp("WEB", Unscoped, OfWeb, OfWebsite);

        Assert.Equal((ProjectReferenceOutcome.Found, Web), (project.Outcome, project.Project!.Id));
        Assert.Equal((NameLookupOutcome.Found, OfWeb), (name!.Outcome, name.Item));
    }

    [Fact]
    public void Project_text_in_one_projects_name_finds_that_projects_item()
    {
        var (project, name) = LookUp("SITE", OfWeb, OfWebsite);

        Assert.Equal(Website, project.Project!.Id);
        Assert.Equal(OfWebsite, name!.Item);
    }

    [Fact]
    public void Project_text_in_one_projects_origin_finds_that_projects_item()
    {
        // Before registry#200 only the name was searched, so origin text found nothing.
        var (project, name) = LookUp("backend", OfWeb, OfApi);

        Assert.Equal(Api, project.Project!.Id);
        Assert.Equal(OfApi, name!.Item);
    }

    [Fact]
    public void Project_text_several_projects_share_names_no_project_and_offers_the_matches()
    {
        // Before registry#200 the item was found when only one of the matching projects held the name; now the project is asked for.
        var (project, name) = LookUp("we", OfWebsite, OfApi);

        Assert.Equal(ProjectReferenceOutcome.Ambiguous, project.Outcome);
        Assert.Equal(new[] { Web, Website }.Order().ToArray(), project.Candidates.Select(p => p.Id).Order().ToArray());
        Assert.Null(name);
    }

    [Fact]
    public void Project_text_matching_no_project_names_none_and_offers_every_project_by_name()
    {
        var (project, name) = LookUp("nothing", OfWeb);

        Assert.Equal(ProjectReferenceOutcome.Unknown, project.Outcome);
        Assert.Equal(["api", "web", "website"], project.Candidates.Select(p => p.Name));
        Assert.Null(name);
    }

    [Fact]
    public void A_project_id_that_is_not_one_of_the_callers_projects_names_none()
    {
        var (project, name) = LookUp(Guid.NewGuid().ToString(), OfWeb);

        Assert.Equal(ProjectReferenceOutcome.Unknown, project.Outcome);
        Assert.Null(name);
    }

    [Fact]
    public void The_unscoped_scope_and_a_project_together_refuse_when_both_hold_the_name_and_never_pick_the_project_one()
    {
        // The CLI's skills commands took the project skill here; the one rule refuses, as its agents commands did.
        var result = Decide(new NameScope(true, Web), Unscoped, OfWeb, OfApi);

        Assert.Equal(NameLookupOutcome.Ambiguous, result.Outcome);
        Assert.Equal([Unscoped, OfWeb], result.Candidates);
    }

    [Fact]
    public void The_unscoped_scope_and_a_project_together_find_the_one_that_holds_the_name()
    {
        Assert.Equal(OfWeb, Decide(new NameScope(true, Web), OfWeb, OfApi).Item);
        Assert.Equal(Unscoped, Decide(new NameScope(true, Web), Unscoped, OfApi).Item);
    }

    [Fact]
    public void Nothing_in_the_scopes_asked_is_not_found_with_the_items_elsewhere_as_candidates()
    {
        var result = Decide(new NameScope(true, null), OfWeb, OfApi);

        Assert.Equal(NameLookupOutcome.NotFound, result.Outcome);
        Assert.Null(result.Item);
        Assert.Equal([OfWeb, OfApi], result.Candidates);
    }

    [Fact]
    public void No_item_of_the_name_at_all_is_not_found_with_no_candidates()
    {
        var result = Decide(NameScope.Any);

        Assert.Equal(NameLookupOutcome.NotFound, result.Outcome);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public void A_candidate_list_writes_every_field_null_included_in_one_shape()
    {
        var id = Guid.NewGuid();

        var json = NameCandidate.Json([new NameCandidate(id, "tidy", null, null, 3)]).ToJsonString();

        Assert.Equal($"[{{\"id\":\"{id}\",\"name\":\"tidy\",\"projectId\":null,\"project\":null,\"version\":3}}]", json);
    }
}
