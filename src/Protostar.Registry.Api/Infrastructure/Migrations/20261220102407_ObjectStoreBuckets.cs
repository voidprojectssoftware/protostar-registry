using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ObjectStoreBuckets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "MarkedAt",
                table: "ObjectStoreFolders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Provider",
                table: "ObjectStoreFolders",
                type: "text",
                nullable: false,
                defaultValue: "filesystem");

            // Every row so far is a folder's whose marker was written when the row was: seen marked then, so a folder
            // without its marker is still refused.
            migrationBuilder.Sql("""UPDATE "ObjectStoreFolders" SET "MarkedAt" = "RecordedAt";""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "MarkedAt",
                table: "ObjectStoreFolders");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "ObjectStoreFolders");
        }
    }
}
