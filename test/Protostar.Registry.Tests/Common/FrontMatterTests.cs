using Protostar.Registry.Api.Common;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="FrontMatter.WithName"/>: only the <c>name:</c> line of the front matter changes.</summary>
public sealed class FrontMatterTests
{
    [Fact]
    public void The_name_line_is_replaced_and_everything_else_kept()
    {
        var text = "﻿---\r\nname: old\r\ndescription: Does things\r\n---\r\nBody name: old\r\n";

        Assert.Equal("﻿---\r\nname: new-name\r\ndescription: Does things\r\n---\r\nBody name: old\r\n", FrontMatter.WithName(text, "new-name"));
    }

    [Fact]
    public void A_name_yaml_would_misread_is_quoted()
    {
        Assert.Equal("---\nname: \"a: b\"\n---\n", FrontMatter.WithName("---\nname: x\n---\n", "a: b"));
    }

    [Theory]
    [InlineData("no front matter\nname: x\n")]
    [InlineData("---\ndescription: none\n---\nname: x\n")]
    public void Text_without_a_front_matter_name_gives_null(string text) => Assert.Null(FrontMatter.WithName(text, "y"));
}
