using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddOperationHistory : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AfterState",
                table: "Audits",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "BeforeState",
                table: "Audits",
                type: "TEXT",
                maxLength: 4000,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "ApprovalRecords",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    RequestId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    EventId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true),
                    ApplicantId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    ReviewerId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Result = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    RequestedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    DecidedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    Summary = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    ApplicantReason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true),
                    DecisionReason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ApprovalRecords", x => x.Id);
                    table.CheckConstraint("CK_ApprovalRecord_At", "\"RequestedAt\">0 AND \"DecidedAt\">=\"RequestedAt\"");
                    table.CheckConstraint("CK_ApprovalRecord_Kind", "\"Kind\" IN ('AccountDeletion','AccountRecovery','InvitationRequest','SelfRelease')");
                    table.CheckConstraint("CK_ApprovalRecord_Result", "\"Result\" IN ('Approved','Rejected')");
                    table.CheckConstraint("CK_ApprovalRecord_Text", "length(\"Summary\") BETWEEN 1 AND 200 AND (\"ApplicantReason\" IS NULL OR length(\"ApplicantReason\") BETWEEN 1 AND 500) AND (\"DecisionReason\" IS NULL OR length(\"DecisionReason\") BETWEEN 1 AND 500)");
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_Audit_State",
                table: "Audits",
                sql: "(\"BeforeState\" IS NULL OR length(\"BeforeState\") BETWEEN 1 AND 4000) AND (\"AfterState\" IS NULL OR length(\"AfterState\") BETWEEN 1 AND 4000)");

            migrationBuilder.CreateIndex(
                name: "IX_ApprovalRecords_ApplicantId",
                table: "ApprovalRecords",
                column: "ApplicantId");

            migrationBuilder.CreateIndex(
                name: "IX_ApprovalRecords_DecidedAt",
                table: "ApprovalRecords",
                column: "DecidedAt");

            migrationBuilder.CreateIndex(
                name: "IX_ApprovalRecords_Kind_RequestId",
                table: "ApprovalRecords",
                columns: new[] { "Kind", "RequestId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ApprovalRecords");

            migrationBuilder.DropCheckConstraint(
                name: "CK_Audit_State",
                table: "Audits");

            migrationBuilder.DropColumn(
                name: "AfterState",
                table: "Audits");

            migrationBuilder.DropColumn(
                name: "BeforeState",
                table: "Audits");
        }
    }
}
