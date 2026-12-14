using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Skills;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="NewItemTemplate"/>: the text a new skill or agent starts from (registry#181).</summary>
public sealed class NewItemTemplateTests
{
    [Fact]
    public void A_plain_name_gives_the_bytes_the_CLI_wrote()
    {
        Assert.Equal("---\nname: tidy\ndescription: \n---\n\n", NewItemTemplate.Markdown("tidy"));
    }

    [Fact]
    public void A_name_YAML_would_misread_is_quoted_and_still_reads_back_as_the_name()
    {
        var text = NewItemTemplate.Markdown("notes: draft");

        Assert.Equal("---\nname: \"notes: draft\"\ndescription: \n---\n\n", text);
        Assert.Equal("notes: draft", SkillManifestParser.Parse(text)?.Name);
    }

    [Fact]
    public void The_template_names_the_agent_in_its_front_matter_and_leaves_the_description_to_fill_in()
    {
        var root = FrontMatter.Read(NewItemTemplate.Markdown("reviewer"))!;

        Assert.Equal(("reviewer", ""), (FrontMatter.Scalar(root, "name"), FrontMatter.Scalar(root, "description")));
    }
}
