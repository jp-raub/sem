using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCombinedPartRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ApprovalRecord_Kind",
                table: "ApprovalRecords");

            migrationBuilder.CreateTable(
                name: "PartExceptionRequests",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    EventId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    SlotId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    DecidedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    DecidedBy = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PartExceptionRequests", x => x.Id);
                    table.CheckConstraint("CK_PartExceptionRequest_At", "\"CreatedAt\">0 AND length(\"SlotId\")>0");
                    table.CheckConstraint("CK_PartExceptionRequest_Reason", "(\"Status\"='Pending' AND \"DecidedAt\" IS NULL AND \"DecidedBy\" IS NULL AND length(\"Reason\") BETWEEN 3 AND 500) OR (\"Status\"<>'Pending' AND \"DecidedAt\" IS NOT NULL AND \"Reason\"='')");
                    table.CheckConstraint("CK_PartExceptionRequest_Status", "\"Status\" IN ('Pending','Approved','Rejected','Cancelled')");
                    table.ForeignKey(
                        name: "FK_PartExceptionRequests_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PartExceptionRequests_SessionEvents_EventId",
                        column: x => x.EventId,
                        principalTable: "SessionEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ApprovalRecord_Kind",
                table: "ApprovalRecords",
                sql: "\"Kind\" IN ('AccountDeletion','AccountRecovery','InvitationRequest','SelfRelease','PartException')");

            migrationBuilder.CreateIndex(
                name: "IX_PartExceptionRequests_EventId_Status",
                table: "PartExceptionRequests",
                columns: new[] { "EventId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_PartExceptionRequests_EventId_UserId_SlotId",
                table: "PartExceptionRequests",
                columns: new[] { "EventId", "UserId", "SlotId" },
                unique: true,
                filter: "\"Status\"='Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_PartExceptionRequests_UserId",
                table: "PartExceptionRequests",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PartExceptionRequests");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ApprovalRecord_Kind",
                table: "ApprovalRecords");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ApprovalRecord_Kind",
                table: "ApprovalRecords",
                sql: "\"Kind\" IN ('AccountDeletion','AccountRecovery','InvitationRequest','SelfRelease')");
        }
    }
}
