using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations.DataMigrations
{
    /// <inheritdoc />
    public partial class AddAdminNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AdminNotificationDeliveries",
                columns: table => new
                {
                    MessageId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Channel = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 48, nullable: false),
                    Due = table.Column<long>(type: "INTEGER", nullable: false),
                    Expires = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    Claim = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    LeaseUntil = table.Column<long>(type: "INTEGER", nullable: true),
                    SentAt = table.Column<long>(type: "INTEGER", nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdminNotificationDeliveries", x => new { x.MessageId, x.Channel });
                    table.CheckConstraint("CK_AdminNotificationDelivery_Attempts", "\"Attempts\">=0");
                    table.CheckConstraint("CK_AdminNotificationDelivery_Channel", "\"Channel\" IN ('Mail','Push')");
                    table.CheckConstraint("CK_AdminNotificationDelivery_Claim", "(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
                    table.CheckConstraint("CK_AdminNotificationDelivery_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
                    table.CheckConstraint("CK_AdminNotificationDelivery_Times", "\"Due\">=0 AND \"Expires\">0");
                    table.ForeignKey(
                        name: "FK_AdminNotificationDeliveries_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "AdminNotificationPreferences",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 48, nullable: false),
                    MailEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    PushEnabled = table.Column<bool>(type: "INTEGER", nullable: false),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    ChangedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdminNotificationPreferences", x => new { x.UserId, x.Kind });
                    table.CheckConstraint("CK_AdminNotificationPreference_Kind", "length(\"Kind\") BETWEEN 1 AND 48");
                    table.CheckConstraint("CK_AdminNotificationPreference_Version", "\"Version\">=1 AND \"ChangedAt\">=0");
                    table.ForeignKey(
                        name: "FK_AdminNotificationPreferences_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AdminNotificationDeliveries_Status_Due",
                table: "AdminNotificationDeliveries",
                columns: new[] { "Status", "Due" });

            migrationBuilder.CreateIndex(
                name: "IX_AdminNotificationDeliveries_UserId",
                table: "AdminNotificationDeliveries",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AdminNotificationDeliveries");

            migrationBuilder.DropTable(
                name: "AdminNotificationPreferences");
        }
    }
}
