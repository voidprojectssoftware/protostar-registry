namespace Protostar.Registry.Api.Agents;

/// <summary>One file of an agent push: its path relative to the agents folder, and its bytes.</summary>
public sealed record AgentFileUpload(string RelativePath, byte[] Content);
