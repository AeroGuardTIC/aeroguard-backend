using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class AnalyticsReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AnalyticsReports",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    MissionId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    OrganizationUnitId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionNo = table.Column<int>(type: "int", nullable: false),
                    Code = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    TemplateId = table.Column<string>(type: "nvarchar(32)", maxLength: 32, nullable: false),
                    CreatedByUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false),
                    StorageKey = table.Column<string>(type: "nvarchar(200)", maxLength: 200, nullable: false),
                    SizeBytes = table.Column<long>(type: "bigint", nullable: false),
                    Sha256 = table.Column<byte[]>(type: "binary(32)", fixedLength: true, maxLength: 32, nullable: false),
                    SnapshotSha256 = table.Column<string>(type: "char(64)", unicode: false, fixedLength: true, maxLength: 64, nullable: false),
                    ContainsMock = table.Column<bool>(type: "bit", nullable: false),
                    SourceJson = table.Column<string>(type: "nvarchar(max)", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AnalyticsReports", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AnalyticsReports_AspNetUsers_CreatedByUserId",
                        column: x => x.CreatedByUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AnalyticsReports_Missions_MissionId",
                        column: x => x.MissionId,
                        principalTable: "Missions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AnalyticsReports_OrganizationUnits_OrganizationUnitId",
                        column: x => x.OrganizationUnitId,
                        principalTable: "OrganizationUnits",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AnalyticsReports_Code",
                table: "AnalyticsReports",
                column: "Code",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AnalyticsReports_CreatedByUserId",
                table: "AnalyticsReports",
                column: "CreatedByUserId");

            migrationBuilder.CreateIndex(
                name: "IX_AnalyticsReports_MissionId_VersionNo",
                table: "AnalyticsReports",
                columns: new[] { "MissionId", "VersionNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AnalyticsReports_OrganizationUnitId",
                table: "AnalyticsReports",
                column: "OrganizationUnitId");

            migrationBuilder.CreateIndex(
                name: "IX_AnalyticsReports_StorageKey",
                table: "AnalyticsReports",
                column: "StorageKey",
                unique: true);

            // Hand-added (reviewed): a stored analytics PDF version is never edited or deleted (C06).
            // EXEC keeps the idempotent script valid (CREATE TRIGGER must start its batch).
            migrationBuilder.Sql(@"EXEC(N'
CREATE TRIGGER dbo.TR_AnalyticsReports_AppendOnly ON dbo.AnalyticsReports INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51066, ''Analytics report versions are immutable.'', 1;
END')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Rolling back would drop stored analytics versions (evidence).
            migrationBuilder.Sql(@"EXEC(N'
IF EXISTS (SELECT 1 FROM dbo.AnalyticsReports)
    THROW 51067, ''Migration 17 holds analytics report versions; restore the pre-migration backup instead of rolling back.'', 1;')");
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_AnalyticsReports_AppendOnly;");
            migrationBuilder.DropTable(
                name: "AnalyticsReports");
        }
    }
}
