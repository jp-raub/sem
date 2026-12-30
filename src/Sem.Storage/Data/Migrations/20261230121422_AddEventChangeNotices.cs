using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEventChangeNotices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EventChangeNotices",
                columns: table => new
                {
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    BaseScheduledDate = table.Column<string>(type: "TEXT", nullable: false),
                    BaseOpensAt = table.Column<string>(type: "TEXT", nullable: true),
                    BaseLocation = table.Column<string>(type: "TEXT", nullable: false),
                    LastChangedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventChangeNotices", x => x.EventId);
                    table.CheckConstraint("CK_EventChangeNotice_At", "\"LastChangedAt\">0");
                    table.ForeignKey(
                        name: "FK_EventChangeNotices_SessionEvents_EventId",
                        column: x => x.EventId,
                        principalTable: "SessionEvents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "EventChangeNotices");
        }
    }
}
