using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEventRollbackMails : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EventRollbackMails",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    OperationId = table.Column<string>(type: "TEXT", maxLength: 68, nullable: false),
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    ChangedAt = table.Column<long>(type: "INTEGER", nullable: false),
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
                    table.PrimaryKey("PK_EventRollbackMails", x => x.Id);
                    table.CheckConstraint("CK_EventRollbackMails_Attempts", "\"Attempts\" BETWEEN 0 AND 5");
                    table.CheckConstraint("CK_EventRollbackMails_Claim", "(\"Status\" = 'Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\" <> 'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
                    table.CheckConstraint("CK_EventRollbackMails_Id", "length(\"Id\") = 64");
                    table.CheckConstraint("CK_EventRollbackMails_Sent", "(\"Status\" = 'Sent' AND \"SentAt\" IS NOT NULL) OR (\"Status\" <> 'Sent' AND \"SentAt\" IS NULL)");
                    table.CheckConstraint("CK_EventRollbackMails_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
                    table.CheckConstraint("CK_EventRollbackMails_Times", "\"ChangedAt\" >= 0 AND \"Due\" >= 0 AND \"Expires\" >= 0");
                    table.ForeignKey(
                        name: "FK_EventRollbackMails_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_EventRollbackMails_EventRollbackOperations_OperationId",
                        column: x => x.OperationId,
                        principalTable: "EventRollbackOperations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_EventRollbackMails_SessionEvents_EventId",
                        column: x => x.EventId,
                        principalTable: "SessionEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EventRollbackMails_EventId",
                table: "EventRollbackMails",
                column: "EventId");

            migrationBuilder.CreateIndex(
                name: "IX_EventRollbackMails_OperationId_UserId",
                table: "EventRollbackMails",
                columns: new[] { "OperationId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_EventRollbackMails_Status_Due",
                table: "EventRollbackMails",
                columns: new[] { "Status", "Due" });

            migrationBuilder.CreateIndex(
                name: "IX_EventRollbackMails_UserId",
                table: "EventRollbackMails",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EventRollbackMails");
        }
    }
}
