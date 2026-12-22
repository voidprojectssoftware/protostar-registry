using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <summary>Drops the user part, and with it any password or token, from every remote URL stored with a session (registry#312).</summary>
    /// <remarks>
    /// <para>
    /// The rule is <see cref="Projects.RemoteUrl.WithoutUserInfo"/>, computed here in SQL from the same two patterns, so a
    /// remote stored before is left as the registry now stores it. Change the rule in one place and it must change in the other;
    /// the acceptance scenarios in RemoteAddressSecrets.feature hold the two to agree. It is SQL, not a pass at startup,
    /// because a deployment that migrates as its own step (<c>migrate</c>, or the SQL <c>migrate --script</c> prints) runs
    /// only migrations, and its registry runs with <c>Database:Migrate=validate</c>.
    /// </para>
    /// <para>
    /// The user part is the one <see cref="Projects.RemoteUrl.Normalise"/> ignores, so every session stays filed under its
    /// project, and a later refile, which groups sessions by their stored facts, resolves each group to the project it had.
    /// Rows with no user part in any remote are not touched. Down restores nothing: the secrets are gone on purpose.
    /// </para>
    /// </remarks>
    public partial class StripRemoteUserInfo : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // RemoteUrl.WithoutUserInfo, on the trimmed URL:
            //   WithScheme: ^[A-Za-z][A-Za-z0-9+.-]*://(?<user>[^@/]*@)?(?<host>[^/:]*)(?::\d*)?(?<path>/.*)?$
            //   ScpLike:    ^(?<user>[^@/\\]+@)?(?<host>[^/\\:]{2,}):(?<path>[^/\\].*)$
            // Each is tried with its user part, which the .NET pattern prefers; a URL that matches only without one has none to
            // drop. A URL with a scheme never matches ScpLike, so testing them in turn gives .NET's first match. '.' is written
            // [^\n] and \d is written [0-9], as .NET reads them here.
            migrationBuilder.Sql("""
                WITH stripped AS (
                    SELECT t."Id",
                           jsonb_set(t."ProjectFactsJson", '{remotes}', (
                               SELECT jsonb_agg(
                                          CASE WHEN jsonb_typeof(e.remote -> 'url') = 'string'
                                               THEN jsonb_set(e.remote, '{url}', to_jsonb(
                                                   CASE
                                                       WHEN btrim(e.remote ->> 'url', E' \t\n\r\x0B\f') ~ '^[A-Za-z][A-Za-z0-9+.-]*://[^@/]*@[^/:]*(:[0-9]*)?(/[^\n]*)?$'
                                                       THEN regexp_replace(btrim(e.remote ->> 'url', E' \t\n\r\x0B\f'), '^([A-Za-z][A-Za-z0-9+.-]*://)[^@/]*@', '\1')
                                                       WHEN btrim(e.remote ->> 'url', E' \t\n\r\x0B\f') ~ '^[^@/\\]+@[^/\\:]{2,}:[^/\\][^\n]*$'
                                                       THEN regexp_replace(btrim(e.remote ->> 'url', E' \t\n\r\x0B\f'), '^[^@/\\]+@', '')
                                                       ELSE e.remote ->> 'url'
                                                   END))
                                               ELSE e.remote
                                          END
                                          ORDER BY e.position)
                               FROM jsonb_array_elements(t."ProjectFactsJson" -> 'remotes') WITH ORDINALITY AS e(remote, position))) AS facts
                    FROM "Transcripts" t
                    WHERE jsonb_typeof(t."ProjectFactsJson" -> 'remotes') = 'array'
                      AND jsonb_array_length(t."ProjectFactsJson" -> 'remotes') > 0
                      AND t."ProjectFactsJson"::text LIKE '%@%'
                )
                UPDATE "Transcripts" t
                SET "ProjectFactsJson" = s.facts
                FROM stripped s
                WHERE t."Id" = s."Id" AND t."ProjectFactsJson" IS DISTINCT FROM s.facts;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Nothing to restore: the user parts were dropped so that no copy of them is kept.
        }
    }
}
