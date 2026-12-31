using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddEventPhaseNotices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "EventPhaseNotices",
                columns: table => new
                {
                    EventId = table.Column<string>(type: "TEXT", nullable: false),
                    ObservedClass = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    ObservedPhaseId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    Published = table.Column<bool>(type: "INTEGER", nullable: false),
                    PendingBaseClass = table.Column<string>(type: "TEXT", maxLength: 16, nullable: true),
                    PendingBasePhaseId = table.Column<string>(type: "TEXT", maxLength: 128, nullable: true),
                    PendingAt = table.Column<long>(type: "INTEGER", nullable: true),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_EventPhaseNotices", x => x.EventId);
                    table.CheckConstraint("CK_EventPhaseNotice_At", "\"UpdatedAt\">0");
                    table.CheckConstraint("CK_EventPhaseNotice_Class", "\"ObservedClass\" IN ('Hidden','Registration','Other')");
                    table.CheckConstraint("CK_EventPhaseNotice_Pending", "(\"PendingAt\" IS NULL AND \"PendingBaseClass\" IS NULL AND \"PendingBasePhaseId\" IS NULL) OR (\"PendingAt\">0 AND \"PendingBaseClass\" IN ('Hidden','Registration','Other'))");
                    table.ForeignKey(
                        name: "FK_EventPhaseNotices_SessionEvents_EventId",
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
                name: "EventPhaseNotices");
        }
    }
}
