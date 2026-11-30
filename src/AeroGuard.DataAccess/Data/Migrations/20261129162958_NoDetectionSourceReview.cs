using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class NoDetectionSourceReview : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SourceReviews",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    AttemptId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    ReviewerUserId = table.Column<Guid>(type: "uniqueidentifier", nullable: false),
                    VersionNo = table.Column<int>(type: "int", nullable: false),
                    Verdict = table.Column<string>(type: "nvarchar(20)", maxLength: 20, nullable: false),
                    Comment = table.Column<string>(type: "nvarchar(500)", maxLength: 500, nullable: true),
                    BatchId = table.Column<Guid>(type: "uniqueidentifier", nullable: true),
                    CreatedAtUtc = table.Column<DateTime>(type: "datetime2", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SourceReviews", x => x.Id);
                    table.CheckConstraint("CK_SourceReviews_IncorrectComment", "[Verdict] <> N'Incorrect' OR LEN([Comment]) > 0");
                    table.CheckConstraint("CK_SourceReviews_Verdict", "[Verdict] IN (N'Correct', N'Incorrect', N'Unsure')");
                    table.CheckConstraint("CK_SourceReviews_VersionNo", "[VersionNo] >= 1");
                    table.ForeignKey(
                        name: "FK_SourceReviews_AnalysisAttempts_AttemptId",
                        column: x => x.AttemptId,
                        principalTable: "AnalysisAttempts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SourceReviews_AspNetUsers_ReviewerUserId",
                        column: x => x.ReviewerUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SourceReviews_AttemptId_ReviewerUserId_VersionNo",
                table: "SourceReviews",
                columns: new[] { "AttemptId", "ReviewerUserId", "VersionNo" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_SourceReviews_BatchId",
                table: "SourceReviews",
                column: "BatchId");

            migrationBuilder.CreateIndex(
                name: "IX_SourceReviews_ReviewerUserId",
                table: "SourceReviews",
                column: "ReviewerUserId");

            // C-04 4.1 decisions are human evidence: versions are appended, never edited or deleted (as DetectionReviews).
            migrationBuilder.Sql(@"
CREATE TRIGGER dbo.TR_SourceReviews_AppendOnly ON dbo.SourceReviews INSTEAD OF UPDATE, DELETE AS
BEGIN
    THROW 51050, 'No-box review decisions are append-only.', 1;
END");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DROP TRIGGER IF EXISTS dbo.TR_SourceReviews_AppendOnly;");
            // Rolling back deletes every no-box decision recorded after the migration (data loss; needs separate approval).
            migrationBuilder.DropTable(
                name: "SourceReviews");
        }
    }
}
