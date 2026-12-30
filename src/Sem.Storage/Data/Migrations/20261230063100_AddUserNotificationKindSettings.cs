using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddUserNotificationKindSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "UserNotificationKindSettings",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    MailEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    PushEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    LeadMinutes = table.Column<int>(type: "INTEGER", nullable: true),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    ChangedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserNotificationKindSettings", x => new { x.UserId, x.Kind });
                    table.CheckConstraint("CK_UserNotificationKindSetting_Flags", "\"MailEnabled\" IN (0,1) AND \"PushEnabled\" IN (0,1)");
                    table.CheckConstraint("CK_UserNotificationKindSetting_Lead", "\"LeadMinutes\" IS NULL OR (\"LeadMinutes\">=1 AND \"LeadMinutes\"<=1440)");
                    table.CheckConstraint("CK_UserNotificationKindSetting_Version", "\"Version\">=1 AND \"ChangedAt\">0");
                    table.ForeignKey(
                        name: "FK_UserNotificationKindSettings_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UserNotificationKindSettings");
        }
    }
}
