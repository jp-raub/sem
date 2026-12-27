using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations.DataMigrations
{
    /// <inheritdoc />
    public partial class AddAccountRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AccountRecoveryRequests",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    DeletedUserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Explanation = table.Column<string>(type: "TEXT", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    DecidedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    DecidedBy = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountRecoveryRequests", x => x.Id);
                    table.CheckConstraint("CK_AccountRecoveryRequest_At", "\"CreatedAt\">0 AND \"UserId\"<>\"DeletedUserId\"");
                    table.CheckConstraint("CK_AccountRecoveryRequest_Decision", "(\"Status\"='Pending' AND \"DecidedAt\" IS NULL AND \"DecidedBy\" IS NULL AND length(\"Explanation\") BETWEEN 3 AND 500) OR (\"Status\"<>'Pending' AND \"DecidedAt\" IS NOT NULL AND \"Explanation\"='')");
                    table.CheckConstraint("CK_AccountRecoveryRequest_Status", "\"Status\" IN ('Pending','Approved','Rejected','Cancelled')");
                    table.ForeignKey(
                        name: "FK_AccountRecoveryRequests_AspNetUsers_DecidedBy",
                        column: x => x.DecidedBy,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AccountRecoveryRequests_AspNetUsers_DeletedUserId",
                        column: x => x.DeletedUserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_AccountRecoveryRequests_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_DecidedBy",
                table: "AccountRecoveryRequests",
                column: "DecidedBy");

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_DeletedUserId",
                table: "AccountRecoveryRequests",
                column: "DeletedUserId",
                unique: true,
                filter: "\"Status\"='Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_Status_CreatedAt",
                table: "AccountRecoveryRequests",
                columns: new[] { "Status", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AccountRecoveryRequests_UserId",
                table: "AccountRecoveryRequests",
                column: "UserId",
                unique: true,
                filter: "\"Status\"='Pending'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccountRecoveryRequests");
        }
    }
}
