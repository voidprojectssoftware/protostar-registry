using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Protostar.Registry.Api.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ClusterConfigurations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ClusterMembers_OneItem",
                table: "ClusterMembers");

            migrationBuilder.AddColumn<Guid>(
                name: "ConfigurationId",
                table: "ClusterMembers",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_ClusterMembers_ConfigurationId",
                table: "ClusterMembers",
                column: "ConfigurationId");

            migrationBuilder.CreateIndex(
                name: "IX_ClusterMembers_OneConfiguration",
                table: "ClusterMembers",
                column: "ClusterId",
                unique: true,
                filter: "\"ConfigurationId\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ClusterMembers_OneItem",
                table: "ClusterMembers",
                sql: "num_nonnulls(\"SkillId\", \"AgentId\", \"ProjectId\", \"ConfigurationId\") = 1 AND \"ItemId\" = COALESCE(\"SkillId\", \"AgentId\", \"ProjectId\", \"ConfigurationId\")");

            migrationBuilder.AddForeignKey(
                name: "FK_ClusterMembers_Configurations_ConfigurationId",
                table: "ClusterMembers",
                column: "ConfigurationId",
                principalTable: "Configurations",
                principalColumn: "Id",
                onDelete: ReferentialAction.Cascade);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_ClusterMembers_Configurations_ConfigurationId",
                table: "ClusterMembers");

            migrationBuilder.DropIndex(
                name: "IX_ClusterMembers_ConfigurationId",
                table: "ClusterMembers");

            migrationBuilder.DropIndex(
                name: "IX_ClusterMembers_OneConfiguration",
                table: "ClusterMembers");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ClusterMembers_OneItem",
                table: "ClusterMembers");

            migrationBuilder.DropColumn(
                name: "ConfigurationId",
                table: "ClusterMembers");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ClusterMembers_OneItem",
                table: "ClusterMembers",
                sql: "num_nonnulls(\"SkillId\", \"AgentId\", \"ProjectId\") = 1 AND \"ItemId\" = COALESCE(\"SkillId\", \"AgentId\", \"ProjectId\")");
        }
    }
}
