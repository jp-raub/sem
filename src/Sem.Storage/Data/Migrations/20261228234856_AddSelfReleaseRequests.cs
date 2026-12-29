using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations.DataMigrations
{
    /// <inheritdoc />
    public partial class AddSelfReleaseRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SelfReleaseRequests",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    EventId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Target = table.Column<string>(type: "TEXT", maxLength: 128, nullable: false),
                    Reason = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    DecidedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    DecidedBy = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SelfReleaseRequests", x => x.Id);
                    table.CheckConstraint("CK_SelfReleaseRequest_At", "\"CreatedAt\">0 AND length(\"Target\")>0");
                    table.CheckConstraint("CK_SelfReleaseRequest_Reason", "(\"Status\"='Pending' AND \"DecidedAt\" IS NULL AND \"DecidedBy\" IS NULL AND length(\"Reason\") BETWEEN 3 AND 500) OR (\"Status\"<>'Pending' AND \"DecidedAt\" IS NOT NULL AND \"Reason\"='')");
                    table.CheckConstraint("CK_SelfReleaseRequest_Status", "\"Status\" IN ('Pending','Approved','Rejected','Cancelled')");
                    table.ForeignKey(
                        name: "FK_SelfReleaseRequests_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SelfReleaseRequests_SessionEvents_EventId",
                        column: x => x.EventId,
                        principalTable: "SessionEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SelfReleaseRequests_EventId_Status",
                table: "SelfReleaseRequests",
                columns: new[] { "EventId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_SelfReleaseRequests_EventId_UserId_Target",
                table: "SelfReleaseRequests",
                columns: new[] { "EventId", "UserId", "Target" },
                unique: true,
                filter: "\"Status\"='Pending'");

            migrationBuilder.CreateIndex(
                name: "IX_SelfReleaseRequests_UserId",
                table: "SelfReleaseRequests",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SelfReleaseRequests");
        }
    }
}
