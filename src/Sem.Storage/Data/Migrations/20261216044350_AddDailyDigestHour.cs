using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddDailyDigestHour : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DailyDigestHourJst",
                table: "ServiceSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 8);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ServiceSettings_DailyDigestHourJst",
                table: "ServiceSettings",
                sql: "\"DailyDigestHourJst\" BETWEEN 0 AND 23");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ServiceSettings_DailyDigestHourJst",
                table: "ServiceSettings");

            migrationBuilder.DropColumn(
                name: "DailyDigestHourJst",
                table: "ServiceSettings");
        }
    }
}
