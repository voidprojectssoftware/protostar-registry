using System.Text;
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

    // ----- Named -----

    [Fact]
    public void Named_sets_the_name_line_of_a_file_and_keeps_its_byte_order_mark()
    {
        var content = Encoding.UTF8.GetBytes("﻿---\nname: old\ndescription: d\n---\nBody\n");

        var named = FrontMatter.Named(content, "new");

        Assert.Equal(Encoding.UTF8.GetBytes("﻿---\nname: new\ndescription: d\n---\nBody\n"), named);
    }

    [Theory]
    [InlineData("---\nname: same\n---\nBody\n")]
    [InlineData("---\ndescription: no name\n---\nBody\n")]
    [InlineData("no front matter\n")]
    public void Named_gives_null_when_nothing_would_change(string text) => Assert.Null(FrontMatter.Named(Encoding.UTF8.GetBytes(text), "same"));

    [Fact]
    public void Named_gives_null_for_bytes_that_are_not_utf8() => Assert.Null(FrontMatter.Named([0x2D, 0x2D, 0x2D, 0x0A, 0xFF, 0xFE], "x"));
}
