using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Migrations
{
    /// <inheritdoc />
    public partial class AgentTombstoneVersions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Versions",
                table: "AgentTombstones",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'[]'::jsonb");

            // As SkillTombstoneVersions did for skills: a rename tombstone from before this column still has its versions, on
            // the agent it names (RenamedTo follows later renames), so fill them in and a copy of an agent renamed before this
            // release is recognised too. A deleted agent's versions went with it (the foreign key cascades), so its tombstone
            // stays empty. The hashes are what an agent version stores (uppercase hex), under the jsonb keys the column uses.
            migrationBuilder.Sql(
                """
                UPDATE "AgentTombstones" AS t
                SET "Versions" = v.versions
                FROM (
                    SELECT t2."Id" AS id,
                           jsonb_agg(jsonb_build_object('number', av."VersionNumber", 'contentHash', av."ContentHash") ORDER BY av."VersionNumber") AS versions
                    FROM "AgentTombstones" AS t2
                    JOIN "Agents" AS a
                      ON a."CreatorId" = t2."CreatorId" AND a."ProjectId" IS NOT DISTINCT FROM t2."ProjectId" AND a."Name" = t2."RenamedTo"
                    JOIN "AgentVersions" AS av
                      ON av."AgentId" = a."Id" AND av."VersionNumber" <= t2."LastVersion"
                    WHERE t2."RenamedTo" IS NOT NULL
                    GROUP BY t2."Id"
                ) AS v
                WHERE t."Id" = v.id;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Versions",
                table: "AgentTombstones");
        }
    }
}
