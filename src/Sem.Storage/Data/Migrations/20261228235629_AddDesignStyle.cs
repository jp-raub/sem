using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations.DataMigrations
{
    /// <inheritdoc />
    public partial class AddDesignStyle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "Style",
                table: "UserThemePreferences",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Style",
                table: "SiteThemePreferences",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_UserThemePreferences_Style",
                table: "UserThemePreferences",
                sql: "\"Style\" IS NULL OR \"Style\" IN (0,1,2,3)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SiteThemePreferences_Style",
                table: "SiteThemePreferences",
                sql: "\"Style\" IS NULL OR \"Style\" IN (0,1,2,3)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_UserThemePreferences_Style",
                table: "UserThemePreferences");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SiteThemePreferences_Style",
                table: "SiteThemePreferences");

            migrationBuilder.DropColumn(
                name: "Style",
                table: "UserThemePreferences");

            migrationBuilder.DropColumn(
                name: "Style",
                table: "SiteThemePreferences");
        }
    }
}
