using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class TranscriptChunkBlobOffset : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TranscriptChunks_BlobKey",
                table: "TranscriptChunks");

            migrationBuilder.AddColumn<int>(
                name: "BlobOffset",
                table: "TranscriptChunks",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptChunks_BlobKey",
                table: "TranscriptChunks",
                column: "BlobKey");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_TranscriptChunks_BlobKey",
                table: "TranscriptChunks");

            migrationBuilder.DropColumn(
                name: "BlobOffset",
                table: "TranscriptChunks");

            migrationBuilder.CreateIndex(
                name: "IX_TranscriptChunks_BlobKey",
                table: "TranscriptChunks",
                column: "BlobKey",
                unique: true);
        }
    }
}
