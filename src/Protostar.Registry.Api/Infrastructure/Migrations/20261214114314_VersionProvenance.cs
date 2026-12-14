using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class VersionProvenance : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Provenance",
                table: "Transcripts",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provenance",
                table: "SkillVersions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provenance",
                table: "MemoryFileVersions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provenance",
                table: "MachineSnapshotVersions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provenance",
                table: "AgentVersions",
                type: "jsonb",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Provenance",
                table: "Transcripts");

            migrationBuilder.DropColumn(
                name: "Provenance",
                table: "SkillVersions");

            migrationBuilder.DropColumn(
                name: "Provenance",
                table: "MemoryFileVersions");

            migrationBuilder.DropColumn(
                name: "Provenance",
                table: "MachineSnapshotVersions");

            migrationBuilder.DropColumn(
                name: "Provenance",
                table: "AgentVersions");
        }
    }
}
