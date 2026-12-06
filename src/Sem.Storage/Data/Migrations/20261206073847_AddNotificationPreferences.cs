using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddNotificationPreferences : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "DeliveryRetentionDays",
                table: "ServiceSettings",
                type: "INTEGER",
                nullable: false,
                defaultValue: 90);

            migrationBuilder.AddColumn<string>(
                name: "ForceReason",
                table: "ManualNotificationOperations",
                type: "TEXT",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PushMode",
                table: "ManualNotificationOperations",
                type: "TEXT",
                nullable: false,
                defaultValue: "On");

            migrationBuilder.CreateTable(
                name: "UserNotificationPreferences",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    ManualPushOptedOut = table.Column<bool>(type: "INTEGER", nullable: false),
                    DailyDigestOptedOut = table.Column<bool>(type: "INTEGER", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    ChangedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserNotificationPreferences", x => x.UserId);
                    table.CheckConstraint("CK_UserNotificationPreference_Flags", "\"ManualPushOptedOut\" IN (0,1) AND \"DailyDigestOptedOut\" IN (0,1)");
                    table.CheckConstraint("CK_UserNotificationPreference_Version", "\"Version\">0");
                    table.ForeignKey(
                        name: "FK_UserNotificationPreferences_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ServiceSettings_DeliveryRetentionDays",
                table: "ServiceSettings",
                sql: "\"DeliveryRetentionDays\" >= -1");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ManualNotificationOperation_ForceReason",
                table: "ManualNotificationOperations",
                sql: "(\"PushMode\"='Forced' AND \"ForceReason\" IS NOT NULL AND length(trim(\"ForceReason\")) BETWEEN 1 AND 200) OR (\"PushMode\"<>'Forced' AND \"ForceReason\" IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ManualNotificationOperation_PushMode",
                table: "ManualNotificationOperations",
                sql: "\"PushMode\" IN ('Off','On','Forced')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "UserNotificationPreferences");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ServiceSettings_DeliveryRetentionDays",
                table: "ServiceSettings");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ManualNotificationOperation_ForceReason",
                table: "ManualNotificationOperations");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ManualNotificationOperation_PushMode",
                table: "ManualNotificationOperations");

            migrationBuilder.DropColumn(
                name: "DeliveryRetentionDays",
                table: "ServiceSettings");

            migrationBuilder.DropColumn(
                name: "ForceReason",
                table: "ManualNotificationOperations");

            migrationBuilder.DropColumn(
                name: "PushMode",
                table: "ManualNotificationOperations");
        }
    }
}
