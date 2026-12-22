namespace Protostar.Registry.Api.Infrastructure;

/// <summary>The span attribute keys the registry sets: its own <c>protostar.*</c> names (ADR 0011) and the few semantic conventions it sets itself.</summary>
/// <remarks>
/// Telemetry carries names, ids, versions, counts, sizes and outcomes, never content: file contents, transcript, memory or
/// search text, skill or agent bodies, configuration values, tokens, secrets, git remote URLs or absolute local paths.
/// Each key says what its value is and why it is safe. A key not declared here is refused by
/// <c>TelemetryArchitectureTests</c>; a new one needs its doc comment, and a row in ADR 0011's table.
/// </remarks>
public static class ProtostarAttributes
{
    /// <summary>What kind of resource the span acted on, one of <see cref="ResourceKinds"/>.</summary>
    /// <remarks>A fixed vocabulary of words this code writes, so it carries nothing of the caller's.</remarks>
    public const string ResourceKind = "protostar.resource.kind";

    /// <summary>The resource's name or relative path as the user named it (<c>code-review</c>, <c>notes/deploy.md</c>), when one resource is acted on.</summary>
    /// <remarks>A name is what the registry lists and the user picks; it is the same information the registry's database indexes, never the resource's content.</remarks>
    public const string ResourceName = "protostar.resource.name";

    /// <summary>The resource's Guid, when known.</summary>
    /// <remarks>A random identifier the registry assigned; it reveals nothing without the database.</remarks>
    public const string ResourceId = "protostar.resource.id";

    /// <summary>The version number pushed or read.</summary>
    /// <remarks>A counter.</remarks>
    public const string ResourceVersion = "protostar.resource.version";

    /// <summary>The project's Guid, for a project-scoped action.</summary>
    /// <remarks>A random identifier; never the project's folder path or git remote, which can carry a user name or token.</remarks>
    public const string ProjectId = "protostar.project.id";

    /// <summary>The machine's Guid, when the caller's credential or the request names one.</summary>
    /// <remarks>A random identifier the CLI generated; never a host name.</remarks>
    public const string MachineId = "protostar.machine.id";

    /// <summary>The Guid of the user the action is for.</summary>
    /// <remarks>The registry's own user id, not a login, email or display name.</remarks>
    public const string OwnerId = "protostar.owner.id";

    /// <summary>How the operation ended, one of <see cref="ProtostarOutcome"/>.</summary>
    /// <remarks>A fixed vocabulary of words this code writes.</remarks>
    public const string Outcome = "protostar.outcome";

    /// <summary>Why the operation was refused, as a kebab-case slug (<c>stale-version</c>, <c>name-taken</c>), when <see cref="Outcome"/> is <c>refused</c>.</summary>
    /// <remarks>Made from the name of an error case in this code, never from a message, so it is low-cardinality and carries no input.</remarks>
    public const string Refusal = "protostar.refusal";

    /// <summary>How many items a batch, list or search held.</summary>
    /// <remarks>A count.</remarks>
    public const string ItemCount = "protostar.item.count";

    /// <summary>How many bytes an upload or read carried.</summary>
    /// <remarks>A size.</remarks>
    public const string Bytes = "protostar.bytes";

    /// <summary>Semantic convention <c>error.type</c>: the full name of the exception's type, on a failed span.</summary>
    /// <remarks>A type name from the code, not a message.</remarks>
    public const string ErrorType = "error.type";

    /// <summary>Semantic convention <c>exception.message</c>, on an <c>exception</c> event.</summary>
    /// <remarks>Set only for an exception whose type is ours (<c>Protostar.*</c>); for any other it is set to nothing, because a library's message can quote input.</remarks>
    public const string ExceptionMessage = "exception.message";

    /// <summary>Semantic convention <c>exception.stacktrace</c>, on an <c>exception</c> event.</summary>
    /// <remarks>Types and frames only; a message appears in it only when the exception's type is ours.</remarks>
    public const string ExceptionStacktrace = "exception.stacktrace";

    /// <summary>Semantic convention <c>rpc.system.name</c> on an object store span: always <c>aws-api</c>.</summary>
    /// <remarks>A constant. The S3 conventions (Development) renamed <c>rpc.system</c> to this and deprecated <c>rpc.service</c>.</remarks>
    public const string RpcSystemName = "rpc.system.name";

    /// <summary>Semantic convention <c>rpc.method</c> on an object store span: the S3 operation (<c>PutObject</c>).</summary>
    /// <remarks>One of four operation names this code writes.</remarks>
    public const string RpcMethod = "rpc.method";

    /// <summary>Semantic convention <c>aws.s3.bucket</c>: the bucket an object store call went to.</summary>
    /// <remarks>The operator's configured bucket name (<c>ObjectStore:Bucket</c>), not a secret and the same for every call.</remarks>
    public const string AwsS3Bucket = "aws.s3.bucket";

    /// <summary>Semantic convention <c>aws.s3.key</c>: the object key a call read, wrote or deleted.</summary>
    /// <remarks>
    /// Every key the registry makes is built from Guids, a revision and an offset
    /// (<c>transcripts/{owner}/{transcript}/r{revision}/{offset}-{guid}.jsonl.gz</c>), so it carries no name or content. A key
    /// that ever included a name the user typed would stop being safe to record; see <see cref="TracedBlobStore"/>.
    /// </remarks>
    public const string AwsS3Key = "aws.s3.key";

    /// <summary>The key a filesystem object store call read, wrote or deleted (ADR 0013).</summary>
    /// <remarks>The filesystem counterpart of <see cref="AwsS3Key"/>, with the same reason to be safe: keys are made of ids. Never the file's path.</remarks>
    public const string BlobKey = "protostar.blob.key";

    /// <summary>Semantic convention <c>process.exit.code</c>: the code an operator command ended with.</summary>
    public const string ProcessExitCode = "process.exit.code";

    /// <summary>Which OTLP signal the telemetry relay carried: <c>traces</c> or <c>logs</c>.</summary>
    /// <remarks>A fixed vocabulary of words this code writes. The relay records sizes and counts beside it, never the payload.</remarks>
    public const string TelemetrySignal = "protostar.telemetry.signal";

    /// <summary>Why the telemetry relay dropped an export: <c>queue-full</c>, <c>upstream-refused</c> or <c>upstream-failed</c>.</summary>
    /// <remarks>A fixed vocabulary of words this code writes, on the relay's drop counter.</remarks>
    public const string TelemetryDropReason = "protostar.telemetry.drop_reason";

    /// <summary>The values of <see cref="ResourceKind"/>.</summary>
    public static class ResourceKinds
    {
        public const string Skill = "skill";
        public const string Agent = "agent";
        public const string Memory = "memory";
        public const string Session = "session";
        public const string Project = "project";
        public const string Cluster = "cluster";
        public const string Snapshot = "snapshot";
        public const string Configuration = "configuration";
        public const string Machine = "machine";
        public const string Account = "account";
        public const string AccessToken = "access-token";
        public const string Invite = "invite";
        public const string Passkey = "passkey";
        public const string RecoveryCode = "recovery-code";
        public const string Password = "password";
        public const string ClientConsent = "client-consent";
        public const string SyncState = "sync-state";
        public const string Search = "search";
        public const string SecretPatterns = "secret-patterns";
        public const string Telemetry = "telemetry";
    }
}

/// <summary>The values of <see cref="ProtostarAttributes.Outcome"/>.</summary>
public static class ProtostarOutcome
{
    /// <summary>A read, or a change that did what was asked.</summary>
    public const string Ok = "ok";

    /// <summary>A new resource or version was stored.</summary>
    public const string Created = "created";

    /// <summary>A write that matched what was already stored, so nothing changed.</summary>
    public const string Unchanged = "unchanged";

    /// <summary>The request was refused (a 4xx answer); <see cref="ProtostarAttributes.Refusal"/> says why. Not an error.</summary>
    public const string Refused = "refused";

    /// <summary>There was nothing to do.</summary>
    public const string Skipped = "skipped";

    /// <summary>The operation failed (status Error); set by <see cref="ProtostarTelemetry.RecordFailure"/>.</summary>
    public const string Failed = "failed";
}
