using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class InspectionArea : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "InspectionRadiusM",
                table: "Missions",
                type: "int",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Missions_InspectionRadius",
                table: "Missions",
                sql: "[InspectionRadiusM] IS NULL OR ([InspectionRadiusM] BETWEEN 50 AND 5000 AND [InspectionRadiusM] % 50 = 0)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Missions_InspectionRadius",
                table: "Missions");

            migrationBuilder.DropColumn(
                name: "InspectionRadiusM",
                table: "Missions");
        }
    }
}
