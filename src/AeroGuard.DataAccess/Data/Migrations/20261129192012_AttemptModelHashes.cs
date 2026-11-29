using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class AttemptModelHashes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CheckpointSha256",
                table: "AnalysisAttempts",
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ClassMapSha256",
                table: "AnalysisAttempts",
                type: "varchar(64)",
                unicode: false,
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_AnalysisAttempts_CheckpointSha256",
                table: "AnalysisAttempts",
                sql: "[CheckpointSha256] IS NULL OR (LEN([CheckpointSha256]) = 64 AND [CheckpointSha256] NOT LIKE '%[^0-9a-f]%')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_AnalysisAttempts_ClassMapSha256",
                table: "AnalysisAttempts",
                sql: "[ClassMapSha256] IS NULL OR (LEN([ClassMapSha256]) = 64 AND [ClassMapSha256] NOT LIKE '%[^0-9a-f]%')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_AnalysisAttempts_CheckpointSha256",
                table: "AnalysisAttempts");

            migrationBuilder.DropCheckConstraint(
                name: "CK_AnalysisAttempts_ClassMapSha256",
                table: "AnalysisAttempts");

            migrationBuilder.DropColumn(
                name: "CheckpointSha256",
                table: "AnalysisAttempts");

            migrationBuilder.DropColumn(
                name: "ClassMapSha256",
                table: "AnalysisAttempts");
        }
    }
}
