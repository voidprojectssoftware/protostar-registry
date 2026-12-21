namespace Protostar.Registry.Api.Identity;

/// <summary>Thrown out of a cookie sign-in for someone who has no account and may not make one. Nothing was stored and no cookie is set.</summary>
/// <remarks>An event of the cookie handler can stop a sign-in in no other way. The message has no name and no code in it.</remarks>
/// <param name="login">The GitHub account that signed in.</param>
/// <param name="refusal">Why it got no account.</param>
/// <param name="returnUrl">The request that was waiting for the sign-in.</param>
public sealed class JoinRefusedException(string login, JoinRefusal refusal, string? returnUrl) : Exception($"A sign-in was given no account: {refusal}.")
{
    public string Login { get; } = login;

    public JoinRefusal Refusal { get; } = refusal;

    public string? ReturnUrl { get; } = returnUrl;
}

/// <summary>Answers a sign-in that was given no account with a page, whichever provider it came from (ADR 0017 section 3).</summary>
public static class JoinRefusals
{
    /// <summary>The item of a sign-in's properties that carries the invite's code. GitHub gets the properties sealed, in its <c>state</c>.</summary>
    public const string InviteItem = "invite";

    /// <summary>The item that carries the request to go on with after the sign-in. The GitHub handler takes it out of the properties' own place for it before it signs in.</summary>
    public const string ReturnUrlItem = "return_url";

    /// <summary>Shows the page. Goes before authentication, where the GitHub callback signs in.</summary>
    public static IApplicationBuilder UseJoinRefusals(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        try
        {
            await next(context);
        }
        catch (JoinRefusedException refused) when (!context.Response.HasStarted)
        {
            await JoinPages.Refused(context, refused.Login, refused.Refusal, refused.ReturnUrl).ExecuteAsync(context);
        }
    });
}
