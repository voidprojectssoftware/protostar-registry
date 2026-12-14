using System.Text.Json.Nodes;
using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="NameLookup"/>: which of a person's items of one name a lookup means (registry#181).</summary>
public sealed class NameLookupTests
{
    private sealed record Item(string Label, Guid? ProjectId, string? ProjectName);

    private static readonly Guid Web = Guid.NewGuid();
    private static readonly Guid Api = Guid.NewGuid();
    private static readonly Item Unscoped = new("unscoped", null, null);
    private static readonly Item OfWeb = new("web", Web, "web-app");
    private static readonly Item OfApi = new("api", Api, "api-server");

    private static NameLookupResult<Item> Decide(NameScope scope, params Item[] named) =>
        NameLookup.Decide(named, scope, i => i.ProjectId, i => i.ProjectName);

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
    public void A_project_id_finds_only_that_projects_item()
    {
        var result = Decide(new NameScope(false, Api.ToString()), Unscoped, OfWeb, OfApi);

        Assert.Equal((NameLookupOutcome.Found, OfApi), (result.Outcome, result.Item));
    }

    [Fact]
    public void Project_text_matches_a_project_name_ignoring_case()
    {
        var result = Decide(new NameScope(false, "WEB"), Unscoped, OfWeb, OfApi);

        Assert.Equal((NameLookupOutcome.Found, OfWeb), (result.Outcome, result.Item));
    }

    [Fact]
    public void Project_text_matching_two_projects_is_ambiguous_with_both()
    {
        var result = Decide(new NameScope(false, "-"), Unscoped, OfWeb, OfApi);

        Assert.Equal(NameLookupOutcome.Ambiguous, result.Outcome);
        Assert.Equal([OfWeb, OfApi], result.Candidates);
    }

    [Fact]
    public void The_unscoped_scope_and_a_project_together_refuse_when_both_hold_the_name_and_never_pick_the_project_one()
    {
        // The CLI's skills commands took the project skill here; the one rule refuses, as its agents commands did.
        var result = Decide(new NameScope(true, Web.ToString()), Unscoped, OfWeb, OfApi);

        Assert.Equal(NameLookupOutcome.Ambiguous, result.Outcome);
        Assert.Equal([Unscoped, OfWeb], result.Candidates);
    }

    [Fact]
    public void The_unscoped_scope_and_a_project_together_find_the_one_that_holds_the_name()
    {
        Assert.Equal(OfWeb, Decide(new NameScope(true, Web.ToString()), OfWeb, OfApi).Item);
        Assert.Equal(Unscoped, Decide(new NameScope(true, Web.ToString()), Unscoped, OfApi).Item);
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
