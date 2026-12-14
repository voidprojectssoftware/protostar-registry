using Protostar.Registry.Api.Common;
using Protostar.Registry.Api.Search;

namespace Protostar.Registry.Tests.Common;

/// <summary>Contract tests for <see cref="RedactedEdit"/>: replacements matched in the redacted view, applied to the stored text.</summary>
/// <remarks>Fake secrets are assembled at run time, so no string here has a real secret's shape for a scanner to flag.</remarks>
public sealed class RedactedEditTests
{
    private static readonly string Token = "gh" + "p_" + string.Concat(Enumerable.Repeat("Zx9Kq2Lm4N", 4))[..36];

    private static readonly string Stored = $"# Deploy\n\nUse the token {Token} to push.\nRotate it monthly.\n";

    private static string Redacted => SecretRedactor.Redact(Stored);

    [Fact]
    public void An_edit_elsewhere_keeps_the_secret_the_editor_only_saw_redacted()
    {
        Assert.Contains("[redacted:github-token]", Redacted);

        var result = RedactedEdit.Apply(Stored, [new("Rotate it monthly.", "Rotate it weekly.")], "deploy.md");

        Assert.Equal(RedactedEditRefusal.None, result.Refusal);
        Assert.Equal(Stored.Replace("monthly", "weekly"), result.Text);
        Assert.Contains(Token, result.Text);
    }

    [Fact]
    public void An_edit_after_a_marker_lands_at_the_stored_position()
    {
        var result = RedactedEdit.Apply(Stored, [new("to push.", "to deploy.")], "deploy.md");

        Assert.Equal($"# Deploy\n\nUse the token {Token} to deploy.\nRotate it monthly.\n", result.Text);
    }

    [Fact]
    public void An_edit_beside_a_marker_keeps_the_secret()
    {
        var result = RedactedEdit.Apply(Stored, [new("Use the token ", "Use ")], "deploy.md");

        Assert.Equal($"# Deploy\n\nUse {Token} to push.\nRotate it monthly.\n", result.Text);
    }

    [Theory]
    [InlineData("[redacted:github-token]")]
    [InlineData("token [redacted")]
    [InlineData("github-token] to")]
    public void An_old_text_overlapping_a_marker_is_refused(string oldText)
    {
        var result = RedactedEdit.Apply(Stored, [new(oldText, "x")], "deploy.md");

        Assert.Equal(RedactedEditRefusal.TouchesSecret, result.Refusal);
        Assert.Null(result.Text);
    }

    [Fact]
    public void An_old_text_not_in_the_view_is_refused()
    {
        Assert.Equal(RedactedEditRefusal.NotFound, RedactedEdit.Apply(Stored, [new("nowhere", "x")], "deploy.md").Refusal);
        Assert.Equal(RedactedEditRefusal.NotFound, RedactedEdit.Apply(Stored, [new(Token, "x")], "deploy.md").Refusal);
    }

    [Fact]
    public void An_old_text_found_twice_is_refused()
    {
        var result = RedactedEdit.Apply(Stored, [new("it", "that")], "deploy.md");

        Assert.Equal(RedactedEditRefusal.Ambiguous, result.Refusal);
    }

    [Fact]
    public void Several_edits_match_the_same_view_and_apply_together()
    {
        var result = RedactedEdit.Apply(Stored, [new("Rotate", "Renew"), new("# Deploy", "# Ship")], "deploy.md");

        Assert.Equal($"# Ship\n\nUse the token {Token} to push.\nRenew it monthly.\n", result.Text);
    }

    [Fact]
    public void Overlapping_edits_and_empty_ones_are_refused()
    {
        Assert.Equal(RedactedEditRefusal.Invalid, RedactedEdit.Apply(Stored, [new("Rotate it", "x"), new("it monthly", "y")], "deploy.md").Refusal);
        Assert.Equal(RedactedEditRefusal.Invalid, RedactedEdit.Apply(Stored, [new("", "x")], "deploy.md").Refusal);
        Assert.Equal(RedactedEditRefusal.Invalid, RedactedEdit.Apply(Stored, [], "deploy.md").Refusal);
    }

    [Fact]
    public void New_text_holding_a_placeholder_is_refused_naming_the_file_and_line()
    {
        var result = RedactedEdit.Apply(Stored, [new("Rotate it monthly.", "Keep it.\nAlso [redacted:github-token] here.")], "deploy.md");

        Assert.Equal(RedactedEditRefusal.Placeholder, result.Refusal);
        Assert.Contains("deploy.md line 5", result.Message);
    }

    [Fact]
    public void A_whole_content_edit_is_refused_over_a_redacted_secret_and_allowed_otherwise()
    {
        Assert.Equal(RedactedEditRefusal.WholeContentOverSecret, RedactedEdit.Replace(Stored, "new", "deploy.md").Refusal);

        var plain = RedactedEdit.Replace("no secrets here", "new text", "notes.md");
        Assert.Equal("new text", plain.Text);
    }

    [Fact]
    public void New_content_holding_a_placeholder_is_refused()
    {
        var problem = RedactedEdit.PlaceholderProblem("line one\nkey [redacted:openai-key]\n", "SKILL.md");

        Assert.NotNull(problem);
        Assert.Equal(RedactedEditRefusal.Placeholder, problem.Refusal);
        Assert.Contains("SKILL.md line 2", problem.Message);
        Assert.Null(RedactedEdit.PlaceholderProblem("nothing redacted", "SKILL.md"));
    }

    [Fact]
    public void Line_endings_and_a_byte_order_mark_survive_an_edit()
    {
        var stored = "﻿first\r\nsecond\r\n";

        var result = RedactedEdit.Apply(stored, [new("second", "2nd")], "a.md");

        Assert.Equal("﻿first\r\n2nd\r\n", result.Text);
        Assert.Equal(System.Text.Encoding.UTF8.GetBytes("﻿first\r\n2nd\r\n"), System.Text.Encoding.UTF8.GetBytes(result.Text!));
    }

    [Fact]
    public void Bytes_that_are_not_utf8_are_not_text()
    {
        Assert.Null(RedactedEdit.Text([0xFF, 0xFE, 0x00, 0xC3]));
        Assert.Equal("ok", RedactedEdit.Text("ok"u8.ToArray()));
    }

    [Fact]
    public void A_secret_assignment_keeps_its_name_editable_and_its_value_kept()
    {
        var stored = "db_password=hunter2hunter2\nhost=db.local\n";
        Assert.Equal("db_password=[redacted:secret]\nhost=db.local\n", SecretRedactor.Redact(stored));

        var result = RedactedEdit.Apply(stored, [new("db_", "pg_"), new("db.local", "db.prod")], "env.md");

        Assert.Equal("pg_password=hunter2hunter2\nhost=db.prod\n", result.Text);
    }
}
