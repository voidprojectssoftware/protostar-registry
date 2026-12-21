namespace Protostar.Registry.Api.Identity;

/// <summary>The link an invite is sent as.</summary>
public static class InviteLink
{
    /// <summary><c>https://REGISTRY/join#CODE</c>. A browser does not send what follows the <c>#</c>, so opening the link puts the code in no log.</summary>
    public static string Of(Uri origin, InviteCode code) => new Uri(origin, $"{JoinPageEndpoints.Path}#{code.Value}").AbsoluteUri;
}
