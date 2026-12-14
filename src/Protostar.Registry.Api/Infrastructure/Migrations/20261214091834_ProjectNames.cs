using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Migrations
{
    /// <summary>Gives every project a short name a person can type, unique per owner, and keeps what was its name as its origin (ADR 0010).</summary>
    /// <remarks>
    /// The names are <see cref="Projects.ProjectName"/>'s defaults, computed here in SQL by the same rule, and made unique per owner
    /// in the order the projects were created (then by id), so the oldest keeps the plain name and the run gives the same names
    /// on every database with the same rows. Change the rule in one place and it must change in the other.
    /// </remarks>
    public partial class ProjectNames : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Origin",
                table: "Projects",
                type: "character varying(500)",
                maxLength: 500,
                nullable: false,
                defaultValue: "");

            migrationBuilder.Sql("""
                UPDATE "Projects" SET "Origin" = "Name";
                ALTER TABLE "Projects" ALTER COLUMN "Name" DROP NOT NULL;
                UPDATE "Projects" SET "Name" = NULL;

                DO $$
                DECLARE
                    project record;
                    source text;
                    max_length int;
                    marker text;
                    base text;
                    candidate text;
                    n int;
                BEGIN
                    FOR project IN
                        SELECT p."Id", p."OwnerId", p."Origin",
                               (SELECT regexp_replace(k."Key", '^[^:]*:[^:]*:', '') FROM "ProjectKeys" k
                                 WHERE k."ProjectId" = p."Id" AND k."Kind" = 'HarnessFolder' ORDER BY k."Key" LIMIT 1) AS harness_folder
                        FROM "Projects" p
                        ORDER BY p."CreatedAt", p."Id"
                    LOOP
                        -- ProjectName.DefaultForStandIn: the part of the folder name after its last '-', then '-unplaced'.
                        -- ProjectName.DefaultFor: the origin's last path segment.
                        IF project.harness_folder IS NOT NULL THEN
                            source := coalesce(substring(project.harness_folder from '([^-]+)-*$'), '');
                            marker := '-unplaced';
                        ELSE
                            source := regexp_replace(rtrim(project."Origin", '/\'), '^.*[/\\]', '');
                            marker := '';
                        END IF;
                        max_length := 64 - length(marker);

                        -- Slug: A to Z lowercased, each run of anything else one '-', '-', '.' and '_' trimmed, cut to length.
                        base := translate(source, 'ABCDEFGHIJKLMNOPQRSTUVWXYZ', 'abcdefghijklmnopqrstuvwxyz');
                        base := regexp_replace(base, '[^a-z0-9._-]+', '-', 'g');
                        base := regexp_replace(base, '^[-._]+|[-._]+$', '', 'g');
                        base := regexp_replace(left(base, max_length), '[-._]+$', '');
                        IF base = '' THEN
                            base := 'project';
                        END IF;
                        IF marker = '' AND base ~ '^([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{32})$' THEN
                            base := 'project-' || base;
                        END IF;
                        base := base || marker;

                        -- ProjectName.FirstFree: the name, or name-2, name-3, ... cutting the name, never the suffix.
                        candidate := base;
                        n := 1;
                        WHILE EXISTS (SELECT 1 FROM "Projects" WHERE "OwnerId" = project."OwnerId" AND "Name" = candidate) LOOP
                            n := n + 1;
                            candidate := regexp_replace(left(base, 64 - length('-' || n)), '[-._]+$', '') || '-' || n;
                        END LOOP;

                        UPDATE "Projects" SET "Name" = candidate WHERE "Id" = project."Id";
                    END LOOP;
                END $$;

                ALTER TABLE "Projects" ALTER COLUMN "Name" SET NOT NULL;
                """);

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "Projects",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(500)",
                oldMaxLength: 500);

            migrationBuilder.CreateIndex(
                name: "IX_Projects_OwnerId_Name",
                table: "Projects",
                columns: new[] { "OwnerId", "Name" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_Projects_OwnerId_Name",
                table: "Projects");

            migrationBuilder.AlterColumn<string>(
                name: "Name",
                table: "Projects",
                type: "character varying(500)",
                maxLength: 500,
                nullable: false,
                oldClrType: typeof(string),
                oldType: "character varying(64)",
                oldMaxLength: 64);

            migrationBuilder.Sql("""UPDATE "Projects" SET "Name" = "Origin";""");

            migrationBuilder.DropColumn(
                name: "Origin",
                table: "Projects");
        }
    }
}
