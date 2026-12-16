using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEventRollbackOperations : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EventRollbackOperations",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 68, nullable: false),
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    ActorId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    RequestHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    SnapshotId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    SnapshotKind = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                    SnapshotAt = table.Column<long>(type: "INTEGER", nullable: false),
                    PreRollbackSnapshotId = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    PreRollbackAt = table.Column<long>(type: "INTEGER", nullable: false),
                    PreviewFingerprint = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    AffectedUsers = table.Column<int>(type: "INTEGER", nullable: false),
                    NotificationState = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false, defaultValue: "Unconnected"),
                    AcceptedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    ResultJson = table.Column<string>(type: "TEXT", maxLength: 16384, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventRollbackOperations", x => x.Id);
                    table.CheckConstraint("CK_EventRollbackOperations_Affected", "\"AffectedUsers\" >= 0");
                    table.CheckConstraint("CK_EventRollbackOperations_Hashes", "length(\"RequestHash\") = 64 AND length(\"PreviewFingerprint\") = 64");
                    table.CheckConstraint("CK_EventRollbackOperations_Id", "length(\"Id\") = 68 AND substr(\"Id\", 1, 4) = 'erb:'");
                    table.CheckConstraint("CK_EventRollbackOperations_Notification", "\"NotificationState\" IN ('Unconnected','Queued','NotRequired')");
                    table.CheckConstraint("CK_EventRollbackOperations_Reason", "length(\"Reason\") BETWEEN 1 AND 200");
                    table.CheckConstraint("CK_EventRollbackOperations_Result", "json_valid(\"ResultJson\") AND length(\"ResultJson\") <= 16384");
                    table.CheckConstraint("CK_EventRollbackOperations_Snapshot", "length(\"SnapshotId\") = 32 AND length(\"PreRollbackSnapshotId\") = 32 AND \"SnapshotKind\" IN ('auto','manual','prerb')");
                    table.CheckConstraint("CK_EventRollbackOperations_Times", "\"SnapshotAt\" >= 0 AND \"PreRollbackAt\" >= 0 AND \"AcceptedAt\" >= 0");
                    table.ForeignKey(
                        name: "FK_EventRollbackOperations_AspNetUsers_ActorId",
                        column: x => x.ActorId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_EventRollbackOperations_SessionEvents_EventId",
                        column: x => x.EventId,
                        principalTable: "SessionEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "EventRollbackAffectedUsers",
                columns: table => new
                {
                    OperationId = table.Column<string>(type: "TEXT", maxLength: 68, nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Change = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                    UserStatus = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                    ChangeHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    NoticeState = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false, defaultValue: "Pending")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventRollbackAffectedUsers", x => new { x.OperationId, x.UserId });
                    table.CheckConstraint("CK_EventRollbackAffectedUsers_Change", "\"Change\" IN ('added','removed','changed')");
                    table.CheckConstraint("CK_EventRollbackAffectedUsers_Hash", "length(\"ChangeHash\") = 64");
                    table.CheckConstraint("CK_EventRollbackAffectedUsers_Notice", "\"NoticeState\" IN ('Pending','Skipped','Queued')");
                    table.CheckConstraint("CK_EventRollbackAffectedUsers_Status", "\"UserStatus\" IN ('active','disabled')");
                    table.ForeignKey(
                        name: "FK_EventRollbackAffectedUsers_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_EventRollbackAffectedUsers_EventRollbackOperations_OperationId",
                        column: x => x.OperationId,
                        principalTable: "EventRollbackOperations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EventRollbackAffectedUsers_UserId",
                table: "EventRollbackAffectedUsers",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_EventRollbackOperations_ActorId",
                table: "EventRollbackOperations",
                column: "ActorId");

            migrationBuilder.CreateIndex(
                name: "IX_EventRollbackOperations_EventId_AcceptedAt",
                table: "EventRollbackOperations",
                columns: new[] { "EventId", "AcceptedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EventRollbackAffectedUsers");

            migrationBuilder.DropTable(
                name: "EventRollbackOperations");
        }
    }
}
