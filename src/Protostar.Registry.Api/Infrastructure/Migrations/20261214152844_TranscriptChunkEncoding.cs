using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TranscriptChunkEncoding : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Encoding",
                table: "TranscriptChunks",
                type: "character varying(10)",
                maxLength: 10,
                nullable: false,
                defaultValue: "gzip");

            // Every chunk stored until now is gzip, and the default fills them with that. New rows always name their
            // encoding, so the default goes again: a row that forgot it should fail, not claim to be gzip.
            migrationBuilder.Sql("""ALTER TABLE "TranscriptChunks" ALTER COLUMN "Encoding" DROP DEFAULT;""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Encoding",
                table: "TranscriptChunks");
        }
    }
}
