using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations.DataMigrations
{
    /// <inheritdoc />
    public partial class AddAccountDeletion : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AccountDeletionRequests",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    DecidedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    DecidedBy = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountDeletionRequests", x => x.Id);
                    table.CheckConstraint("CK_AccountDeletionRequest_At", "\"CreatedAt\">0");
                    table.CheckConstraint("CK_AccountDeletionRequest_Decision", "(\"Status\"='Pending' AND \"DecidedAt\" IS NULL AND \"DecidedBy\" IS NULL AND length(\"Reason\") BETWEEN 3 AND 500) OR (\"Status\"<>'Pending' AND \"DecidedAt\" IS NOT NULL AND \"Reason\"='')");
                    table.CheckConstraint("CK_AccountDeletionRequest_Status", "\"Status\" IN ('Pending','Approved','Rejected','Cancelled')");
                    table.ForeignKey(
                        name: "FK_AccountDeletionRequests_AspNetUsers_DecidedBy",
                        column: x => x.DecidedBy,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AccountDeletionRequests_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DeletedAccounts",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    DeletedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    RecoveryKeyHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    RequestId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    RecoveredAt = table.Column<long>(type: "INTEGER", nullable: true),
                    RecoveredToUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DeletedAccounts", x => x.UserId);
                    table.CheckConstraint("CK_DeletedAccount_At", "\"DeletedAt\">0");
                    table.CheckConstraint("CK_DeletedAccount_Hash", "length(\"RecoveryKeyHash\")=64");
                    table.CheckConstraint("CK_DeletedAccount_Recovery", "(\"RecoveredAt\" IS NULL AND \"RecoveredToUserId\" IS NULL) OR (\"RecoveredAt\">0 AND \"RecoveredToUserId\" IS NOT NULL)");
                    table.ForeignKey(
                        name: "FK_DeletedAccounts_AccountDeletionRequests_RequestId",
                        column: x => x.RequestId,
                        principalTable: "AccountDeletionRequests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DeletedAccounts_AspNetUsers_RecoveredToUserId",
                        column: x => x.RecoveredToUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_DeletedAccounts_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccountDeletionRequests_DecidedBy",
                table: "AccountDeletionRequests",
                column: "DecidedBy");

            migrationBuilder.CreateIndex(
                name: "IX_AccountDeletionRequests_Status_CreatedAt",
                table: "AccountDeletionRequests",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AccountDeletionRequests_UserId",
                table: "AccountDeletionRequests",
                column: "UserId",
                unique: true,
                filter: "\"Status\"='Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_DeletedAccounts_RecoveredToUserId",
                table: "DeletedAccounts",
                column: "RecoveredToUserId");

            migrationBuilder.CreateIndex(
                name: "IX_DeletedAccounts_RecoveryKeyHash",
                table: "DeletedAccounts",
                column: "RecoveryKeyHash",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_DeletedAccounts_RequestId",
                table: "DeletedAccounts",
                column: "RequestId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "DeletedAccounts");

            migrationBuilder.DropTable(
                name: "AccountDeletionRequests");
        }
    }
}
