using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace AeroGuard.DataAccess.Data.Migrations
{
    /// <inheritdoc />
    public partial class LocationCoordinates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "LocationAddress",
                table: "Missions",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LocationDataVersion",
                table: "Missions",
                type: "nvarchar(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "LocationLat",
                table: "Missions",
                type: "decimal(9,6)",
                precision: 9,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "LocationLon",
                table: "Missions",
                type: "decimal(9,6)",
                precision: 9,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LocationOsmRef",
                table: "Missions",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LocationPlaceName",
                table: "Missions",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LocationSource",
                table: "Missions",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SiteAddress",
                table: "Flights",
                type: "nvarchar(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SiteLat",
                table: "Flights",
                type: "decimal(9,6)",
                precision: 9,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "SiteLon",
                table: "Flights",
                type: "decimal(9,6)",
                precision: 9,
                scale: 6,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SiteName",
                table: "Flights",
                type: "nvarchar(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SiteOsmRef",
                table: "Flights",
                type: "nvarchar(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SiteSource",
                table: "Flights",
                type: "nvarchar(16)",
                maxLength: 16,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_Missions_Location_OsmRef",
                table: "Missions",
                sql: "[LocationOsmRef] IS NULL OR [LocationSource] = 'GEOCODER'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Missions_Location_Point",
                table: "Missions",
                sql: "([LocationLat] IS NULL AND [LocationLon] IS NULL AND [LocationSource] IS NULL) OR ([LocationLat] BETWEEN 5.5 AND 10.2 AND [LocationLon] BETWEEN 79.3 AND 82.2 AND [LocationSource] IN ('GEOCODER','MAP_PIN'))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Flights_Site_OsmRef",
                table: "Flights",
                sql: "[SiteOsmRef] IS NULL OR [SiteSource] = 'GEOCODER'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_Flights_Site_Point",
                table: "Flights",
                sql: "([SiteLat] IS NULL AND [SiteLon] IS NULL AND [SiteSource] IS NULL) OR ([SiteLat] BETWEEN 5.5 AND 10.2 AND [SiteLon] BETWEEN 79.3 AND 82.2 AND [SiteSource] IN ('GEOCODER','MAP_PIN'))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_Missions_Location_OsmRef",
                table: "Missions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Missions_Location_Point",
                table: "Missions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Flights_Site_OsmRef",
                table: "Flights");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Flights_Site_Point",
                table: "Flights");

            migrationBuilder.DropColumn(
                name: "LocationAddress",
                table: "Missions");

            migrationBuilder.DropColumn(
                name: "LocationDataVersion",
                table: "Missions");

            migrationBuilder.DropColumn(
                name: "LocationLat",
                table: "Missions");

            migrationBuilder.DropColumn(
                name: "LocationLon",
                table: "Missions");

            migrationBuilder.DropColumn(
                name: "LocationOsmRef",
                table: "Missions");

            migrationBuilder.DropColumn(
                name: "LocationPlaceName",
                table: "Missions");

            migrationBuilder.DropColumn(
                name: "LocationSource",
                table: "Missions");

            migrationBuilder.DropColumn(
                name: "SiteAddress",
                table: "Flights");

            migrationBuilder.DropColumn(
                name: "SiteLat",
                table: "Flights");

            migrationBuilder.DropColumn(
                name: "SiteLon",
                table: "Flights");

            migrationBuilder.DropColumn(
                name: "SiteName",
                table: "Flights");

            migrationBuilder.DropColumn(
                name: "SiteOsmRef",
                table: "Flights");

            migrationBuilder.DropColumn(
                name: "SiteSource",
                table: "Flights");
        }
    }
}
