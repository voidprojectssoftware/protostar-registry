namespace Protostar.Registry.Api.Common;

/// <summary>The text a new skill's SKILL.md or a new custom agent's file starts from (registry#181, ADR 0007).</summary>
/// <remarks>
/// The smallest valid document: front matter naming the item, with an empty description to fill in, and nothing after it. A
/// skill and an agent start from the same text (ADR 0003: an agent file is a skill manifest's sibling). It was the CLI's own
/// (<c>skills create</c> and <c>agents create</c> wrote <c>---\nname: {name}\ndescription: \n---\n\n</c>); the registry serves it
/// so every client starts from the same one. The name is written as a YAML scalar, quoted when it needs to be, where the CLI
/// wrote it as it was typed; a plain name gives the same bytes.
/// </remarks>
public static class NewItemTemplate
{
    /// <summary>The template for an item named <paramref name="name"/>, which the caller has already checked is a valid name.</summary>
    public static string Markdown(string name) => $"---\nname: {FrontMatter.YamlScalar(name)}\ndescription: \n---\n\n";
}
