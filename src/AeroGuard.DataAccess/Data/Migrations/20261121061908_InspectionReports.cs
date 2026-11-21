using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class InspectionReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "InspectionReports",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MissionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionNo = table.Column<int>(type: "int", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    Kind = table.Column<string>(type: "nvarchar(10)", maxLength: 10, nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    StorageKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    ContainsMock = table.Column<bool>(type: "bit", nullable: false),
                    SourceJson = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_InspectionReports", x => x.Id);
                    table.ForeignKey(
                        name: "FK_InspectionReports_AspNetUsers_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_InspectionReports_Missions_MissionId",
                        column: x => x.MissionId,
                        principalTable: "Missions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_InspectionReports_OrganizationUnits_OrganizationUnitId",
                        column: x => x.OrganizationUnitId,
                        principalTable: "OrganizationUnits",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_InspectionReports_Code",
                table: "InspectionReports",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_InspectionReports_CreatedByUserId",
                table: "InspectionReports",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_InspectionReports_MissionId_VersionNo",
                table: "InspectionReports",
                columns: new[] { "MissionId", "VersionNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_InspectionReports_OrganizationUnitId",
                table: "InspectionReports",
                column: "OrganizationUnitId");

            migrationBuilder.CreateIndex(
                name: "IX_InspectionReports_StorageKey",
                table: "InspectionReports",
                column: "StorageKey",
                unique: true);

            // Hand-added (reviewed): a published report version is never edited or deleted (S10 §10.6).
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_InspectionReports_AppendOnly ON dbo.InspectionReports INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51030, 'Inspection report versions are immutable.', 1;
END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_InspectionReports_AppendOnly;");

            migrationBuilder.DropTable(
                name: "InspectionReports");
        }
    }
}
