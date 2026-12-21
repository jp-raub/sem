using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations.DataMigrations
{
    /// <inheritdoc />
    public partial class DropPartStartScope : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_EventNotificationSetting_PartStartScope",
                table: "EventNotificationSettings");

            migrationBuilder.DropColumn(
                name: "PartStartScope",
                table: "EventNotificationSettings");

            migrationBuilder.DropColumn(
                name: "PartStartScopeArmedAt",
                table: "EventNotificationSettings");

            migrationBuilder.DropColumn(
                name: "PartStartScopeArmedProgressVersion",
                table: "EventNotificationSettings");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PartStartScope",
                table: "EventNotificationSettings",
                type: "TEXT",
                maxLength: 8,
                nullable: false,
                defaultValue: "PerSong");

            migrationBuilder.AddColumn<long>(
                name: "PartStartScopeArmedAt",
                table: "EventNotificationSettings",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PartStartScopeArmedProgressVersion",
                table: "EventNotificationSettings",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_EventNotificationSetting_PartStartScope",
                table: "EventNotificationSettings",
                sql: "(\"PartStartScope\"='PerSong' AND \"PartStartScopeArmedAt\" IS NULL AND \"PartStartScopeArmedProgressVersion\" IS NULL) OR (\"PartStartScope\"='All' AND \"PartStartScopeArmedAt\" IS NOT NULL AND \"PartStartScopeArmedAt\">0 AND \"PartStartScopeArmedProgressVersion\" IS NOT NULL AND \"PartStartScopeArmedProgressVersion\">=0)");
        }
    }
}
