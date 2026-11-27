using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class FlightName : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Name",
                table: "Flights",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Name",
                table: "Flights");
        }
    }
}
