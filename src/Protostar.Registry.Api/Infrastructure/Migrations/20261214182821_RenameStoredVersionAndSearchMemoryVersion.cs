using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RenameStoredVersionAndSearchMemoryVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "StoredVersion",
                table: "SkillTombstones",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "MemoryFileVersionId",
                table: "SearchEntries",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StoredVersion",
                table: "AgentTombstones",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "StoredVersion",
                table: "SkillTombstones");

            migrationBuilder.DropColumn(
                name: "MemoryFileVersionId",
                table: "SearchEntries");

            migrationBuilder.DropColumn(
                name: "StoredVersion",
                table: "AgentTombstones");
        }
    }
}
