using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckinItems : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "CheckinItemPresets",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    Text = table.Column<string>(type: "TEXT", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_CheckinItemPresets", x => x.Id);
                    table.CheckConstraint("CK_CheckinItemPresets_Text", "length(\"Text\") BETWEEN 1 AND 200");
                });

            migrationBuilder.CreateTable(
                name: "EventCheckinConfirmations",
                columns: table => new
                {
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    ConfirmedAt = table.Column<string>(type: "TEXT", nullable: false),
                    ItemsHash = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventCheckinConfirmations", x => new { x.EventId, x.UserId });
                    table.CheckConstraint("CK_EventCheckinConfirmations_Hash", "length(\"ItemsHash\")=64");
                    table.ForeignKey(
                        name: "FK_EventCheckinConfirmations_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_EventCheckinConfirmations_SessionEvents_EventId",
                        column: x => x.EventId,
                        principalTable: "SessionEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "EventCheckinItems",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    Text = table.Column<string>(type: "TEXT", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventCheckinItems", x => x.Id);
                    table.CheckConstraint("CK_EventCheckinItems_Text", "length(\"Text\") BETWEEN 1 AND 200");
                    table.ForeignKey(
                        name: "FK_EventCheckinItems_SessionEvents_EventId",
                        column: x => x.EventId,
                        principalTable: "SessionEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_EventCheckinConfirmations_UserId",
                table: "EventCheckinConfirmations",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_EventCheckinItems_EventId_SortOrder",
                table: "EventCheckinItems",
                columns: new[] { "EventId", "SortOrder" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "CheckinItemPresets");

            migrationBuilder.DropTable(
                name: "EventCheckinConfirmations");

            migrationBuilder.DropTable(
                name: "EventCheckinItems");
        }
    }
}
