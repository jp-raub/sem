using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddManualNotificationMail : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_UserNotificationPreference_Flags",
                table: "UserNotificationPreferences");

            migrationBuilder.AddColumn<bool>(
                name: "ManualMailOptedIn",
                table: "UserNotificationPreferences",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "ManualNotificationMailAdmissions",
                columns: table => new
                {
                    OperationId = table.Column<string>(type: "TEXT", nullable: false),
                    Mode = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false, defaultValue: "On"),
                    AcceptedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    ExpiresAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManualNotificationMailAdmissions", x => x.OperationId);
                    table.CheckConstraint("CK_ManualMailAdmission_Mode", "\"Mode\" IN ('On','Forced')");
                    table.CheckConstraint("CK_ManualMailAdmission_Operation", "substr(\"OperationId\",1,4)='mno:'");
                    table.CheckConstraint("CK_ManualMailAdmission_Time", "\"AcceptedAt\" >= 0 AND \"ExpiresAt\" > \"AcceptedAt\"");
                    table.ForeignKey(
                        name: "FK_ManualNotificationMailAdmissions_ManualNotificationOperations_OperationId",
                        column: x => x.OperationId,
                        principalTable: "ManualNotificationOperations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "ManualNotificationMailDeliveries",
                columns: table => new
                {
                    RecipientId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Due = table.Column<long>(type: "INTEGER", nullable: false),
                    Expires = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Pending"),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    Claim = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    LeaseUntil = table.Column<long>(type: "INTEGER", nullable: true),
                    SentAt = table.Column<long>(type: "INTEGER", nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ManualNotificationMailDeliveries", x => x.RecipientId);
                    table.CheckConstraint("CK_ManualMailDelivery_Attempts", "\"Attempts\" BETWEEN 0 AND 5");
                    table.CheckConstraint("CK_ManualMailDelivery_Claim", "(\"Status\" = 'Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\" <> 'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
                    table.CheckConstraint("CK_ManualMailDelivery_Sent", "(\"Status\" = 'Sent' AND \"SentAt\" IS NOT NULL) OR (\"Status\" <> 'Sent' AND \"SentAt\" IS NULL)");
                    table.CheckConstraint("CK_ManualMailDelivery_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
                    table.CheckConstraint("CK_ManualMailDelivery_Times", "\"Due\" >= 0 AND \"Expires\" >= 0");
                    table.ForeignKey(
                        name: "FK_ManualNotificationMailDeliveries_ManualNotificationRecipients_RecipientId",
                        column: x => x.RecipientId,
                        principalTable: "ManualNotificationRecipients",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_UserNotificationPreference_Flags",
                table: "UserNotificationPreferences",
                sql: "\"ManualPushOptedOut\" IN (0,1) AND \"DailyDigestOptedOut\" IN (0,1) AND \"ManualMailOptedIn\" IN (0,1)");

            migrationBuilder.CreateIndex(
                name: "IX_ManualNotificationMailDeliveries_Status_Due",
                table: "ManualNotificationMailDeliveries",
                columns: new[] { "Status", "Due" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ManualNotificationMailAdmissions");

            migrationBuilder.DropTable(
                name: "ManualNotificationMailDeliveries");

            migrationBuilder.DropCheckConstraint(
                name: "CK_UserNotificationPreference_Flags",
                table: "UserNotificationPreferences");

            migrationBuilder.DropColumn(
                name: "ManualMailOptedIn",
                table: "UserNotificationPreferences");

            migrationBuilder.AddCheckConstraint(
                name: "CK_UserNotificationPreference_Flags",
                table: "UserNotificationPreferences",
                sql: "\"ManualPushOptedOut\" IN (0,1) AND \"DailyDigestOptedOut\" IN (0,1)");
        }
    }
}
