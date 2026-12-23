using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <summary>Maps a memory file's row version to Postgres's system xmin column (ADR 0023, registry#341).</summary>
    /// <remarks>
    /// xmin is a system column every row already has, so the SQL this migration runs creates nothing: Npgsql leaves the column out.
    /// The migration exists so the model snapshot and the history agree.
    /// </remarks>
    public partial class MemoryFileRowVersion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<uint>(
                name: "xmin",
                table: "MemoryFiles",
                type: "xid",
                rowVersion: true,
                nullable: false,
                defaultValue: 0u);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "xmin",
                table: "MemoryFiles");
        }
    }
}
