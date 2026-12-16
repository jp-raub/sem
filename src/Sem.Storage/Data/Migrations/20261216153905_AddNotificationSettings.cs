using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddNotificationSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EventNotificationSettings",
                columns: table => new
                {
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    PushOpening = table.Column<bool>(type: "INTEGER", nullable: false),
                    PushPreparation = table.Column<bool>(type: "INTEGER", nullable: false),
                    PushPartStart = table.Column<bool>(type: "INTEGER", nullable: false),
                    MailOpening = table.Column<bool>(type: "INTEGER", nullable: false),
                    MailPreparation = table.Column<bool>(type: "INTEGER", nullable: false),
                    MailPartStart = table.Column<bool>(type: "INTEGER", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    ChangedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    CopiedFromDefaultAt = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventNotificationSettings", x => new { x.EventId, x.UserId });
                    table.CheckConstraint("CK_EventNotificationSetting_Copied", "\"CopiedFromDefaultAt\" IS NULL OR \"CopiedFromDefaultAt\">0");
                    table.CheckConstraint("CK_EventNotificationSetting_Flags", "\"PushOpening\" IN (0,1) AND \"PushPreparation\" IN (0,1) AND \"PushPartStart\" IN (0,1) AND \"MailOpening\" IN (0,1) AND \"MailPreparation\" IN (0,1) AND \"MailPartStart\" IN (0,1)");
                    table.CheckConstraint("CK_EventNotificationSetting_Version", "\"Version\">0");
                    table.ForeignKey(
                        name: "FK_EventNotificationSettings_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_EventNotificationSettings_SessionEvents_EventId",
                        column: x => x.EventId,
                        principalTable: "SessionEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "UserEventNotificationDefaults",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    PushOpening = table.Column<bool>(type: "INTEGER", nullable: false),
                    PushPreparation = table.Column<bool>(type: "INTEGER", nullable: false),
                    PushPartStart = table.Column<bool>(type: "INTEGER", nullable: false),
                    MailOpening = table.Column<bool>(type: "INTEGER", nullable: false),
                    MailPreparation = table.Column<bool>(type: "INTEGER", nullable: false),
                    MailPartStart = table.Column<bool>(type: "INTEGER", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    ChangedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserEventNotificationDefaults", x => x.UserId);
                    table.CheckConstraint("CK_UserEventNotificationDefault_Flags", "\"PushOpening\" IN (0,1) AND \"PushPreparation\" IN (0,1) AND \"PushPartStart\" IN (0,1) AND \"MailOpening\" IN (0,1) AND \"MailPreparation\" IN (0,1) AND \"MailPartStart\" IN (0,1)");
                    table.CheckConstraint("CK_UserEventNotificationDefault_Version", "\"Version\">0");
                    table.ForeignKey(
                        name: "FK_UserEventNotificationDefaults_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EventNotificationSettings_UserId",
                table: "EventNotificationSettings",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EventNotificationSettings");

            migrationBuilder.DropTable(
                name: "UserEventNotificationDefaults");
        }
    }
}
