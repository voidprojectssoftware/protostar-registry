using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AccountsWithoutGitHub : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "GitHubId",
                table: "Users",
                type: "text",
                nullable: true,
                oldClrType: typeof(string),
                oldType: "text");

            migrationBuilder.AddColumn<string>(
                name: "GitHubLogin",
                table: "Users",
                type: "text",
                nullable: true);

            // Every account so far was made by GitHub and is named by its GitHub login. An instance of the release before, still
            // serving while this runs, goes on inserting accounts without this column: they are read as User.GitHubName says.
            migrationBuilder.Sql("""UPDATE "Users" SET "GitHubLogin" = "Login";""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "GitHubLogin",
                table: "Users");

            migrationBuilder.AlterColumn<string>(
                name: "GitHubId",
                table: "Users",
                type: "text",
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "text",
                oldNullable: true);
        }
    }
}
