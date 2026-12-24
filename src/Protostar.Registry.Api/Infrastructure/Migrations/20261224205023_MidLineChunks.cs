using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class MidLineChunks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "PendingLineBytes",
                table: "Transcripts",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<long>(
                name: "CarriedBytes",
                table: "TranscriptChunks",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PendingLineBytes",
                table: "Transcripts");

            migrationBuilder.DropColumn(
                name: "CarriedBytes",
                table: "TranscriptChunks");
        }
    }
}
