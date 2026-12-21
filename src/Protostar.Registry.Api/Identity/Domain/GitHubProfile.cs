namespace Protostar.Registry.Api.Identity;

/// <summary>What a GitHub sign-in says about the person.</summary>
/// <param name="Id">The numeric GitHub id, which survives a rename. The Development sign-in puts <c>dev-...</c> here.</param>
/// <param name="Login">The GitHub login.</param>
/// <param name="Name">The display name, if they have one.</param>
/// <param name="AvatarUrl">Their avatar, if any.</param>
public sealed record GitHubProfile(string Id, string Login, string? Name, string? AvatarUrl);
