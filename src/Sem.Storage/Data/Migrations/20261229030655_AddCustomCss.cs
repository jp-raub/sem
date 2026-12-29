using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCustomCss : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CustomCss",
                table: "UserThemePreferences",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CustomCssEnabled",
                table: "UserThemePreferences",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "CustomCss",
                table: "SiteThemePreferences",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "CustomCssEnabled",
                table: "SiteThemePreferences",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddCheckConstraint(
                name: "CK_UserThemePreferences_CustomCss",
                table: "UserThemePreferences",
                sql: "\"CustomCssEnabled\" IN (0,1) AND (\"CustomCss\" IS NULL OR length(\"CustomCss\")<=16384)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_SiteThemePreferences_CustomCss",
                table: "SiteThemePreferences",
                sql: "\"CustomCssEnabled\" IN (0,1) AND (\"CustomCss\" IS NULL OR length(\"CustomCss\")<=16384)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_UserThemePreferences_CustomCss",
                table: "UserThemePreferences");

            migrationBuilder.DropCheckConstraint(
                name: "CK_SiteThemePreferences_CustomCss",
                table: "SiteThemePreferences");

            migrationBuilder.DropColumn(
                name: "CustomCss",
                table: "UserThemePreferences");

            migrationBuilder.DropColumn(
                name: "CustomCssEnabled",
                table: "UserThemePreferences");

            migrationBuilder.DropColumn(
                name: "CustomCss",
                table: "SiteThemePreferences");

            migrationBuilder.DropColumn(
                name: "CustomCssEnabled",
                table: "SiteThemePreferences");
        }
    }
}
