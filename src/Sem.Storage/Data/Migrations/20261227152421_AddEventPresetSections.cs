using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations.DataMigrations
{
    /// <inheritdoc />
    public partial class AddEventPresetSections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EventPresetSections",
                columns: table => new
                {
                    Section = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Body = table.Column<string>(type: "TEXT", nullable: false),
                    RowVersion = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventPresetSections", x => x.Section);
                    table.CheckConstraint("CK_EventPresetSections_Body", "json_valid(\"Body\") AND length(\"Body\") <= 65536");
                    table.CheckConstraint("CK_EventPresetSections_Section", "\"Section\" IN ('Phase','Timetable','Question')");
                    table.CheckConstraint("CK_EventPresetSections_Version", "\"RowVersion\" >= 1");
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EventPresetSections");
        }
    }
}
