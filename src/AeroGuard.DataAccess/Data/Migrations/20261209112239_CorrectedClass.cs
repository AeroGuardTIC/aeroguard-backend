using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class CorrectedClass : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "EffectiveCorrectedClassId",
                table: "ReviewDisputes",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EffectiveCorrectedClassName",
                table: "ReviewDisputes",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "EffectiveCorrectedClassId",
                table: "ReviewDisputeEvents",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EffectiveCorrectedClassName",
                table: "ReviewDisputeEvents",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CorrectedClassId",
                table: "DetectionReviews",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CorrectedClassName",
                table: "DetectionReviews",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReviewDisputes_EffectiveCorrectedClass",
                table: "ReviewDisputes",
                sql: "([EffectiveVerdict] = N'WrongClass' OR [EffectiveCorrectedClassId] IS NULL) AND ([EffectiveCorrectedClassId] IS NULL AND [EffectiveCorrectedClassName] IS NULL OR [EffectiveCorrectedClassId] IS NOT NULL AND [EffectiveCorrectedClassName] IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReviewDisputeEvents_EffectiveCorrectedClass",
                table: "ReviewDisputeEvents",
                sql: "([EffectiveVerdict] = N'WrongClass' OR [EffectiveCorrectedClassId] IS NULL) AND ([EffectiveCorrectedClassId] IS NULL AND [EffectiveCorrectedClassName] IS NULL OR [EffectiveCorrectedClassId] IS NOT NULL AND [EffectiveCorrectedClassName] IS NOT NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_DetectionReviews_CorrectedClass",
                table: "DetectionReviews",
                sql: "([Verdict] = N'WrongClass' OR [CorrectedClassId] IS NULL) AND ([CorrectedClassId] IS NULL AND [CorrectedClassName] IS NULL OR [CorrectedClassId] IS NOT NULL AND [CorrectedClassName] IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ReviewDisputes_EffectiveCorrectedClass",
                table: "ReviewDisputes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReviewDisputeEvents_EffectiveCorrectedClass",
                table: "ReviewDisputeEvents");

            migrationBuilder.DropCheckConstraint(
                name: "CK_DetectionReviews_CorrectedClass",
                table: "DetectionReviews");

            migrationBuilder.DropColumn(
                name: "EffectiveCorrectedClassId",
                table: "ReviewDisputes");

            migrationBuilder.DropColumn(
                name: "EffectiveCorrectedClassName",
                table: "ReviewDisputes");

            migrationBuilder.DropColumn(
                name: "EffectiveCorrectedClassId",
                table: "ReviewDisputeEvents");

            migrationBuilder.DropColumn(
                name: "EffectiveCorrectedClassName",
                table: "ReviewDisputeEvents");

            migrationBuilder.DropColumn(
                name: "CorrectedClassId",
                table: "DetectionReviews");

            migrationBuilder.DropColumn(
                name: "CorrectedClassName",
                table: "DetectionReviews");
        }
    }
}
