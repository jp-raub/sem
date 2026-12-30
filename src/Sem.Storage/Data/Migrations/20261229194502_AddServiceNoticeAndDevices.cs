using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddServiceNoticeAndDevices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "AccountDeviceId",
                table: "PushDevices",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AccountDevices",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    DeviceClass = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Browser = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    Os = table.Column<string>(type: "TEXT", maxLength: 32, nullable: false),
                    FirstSeenAt = table.Column<long>(type: "INTEGER", nullable: false),
                    LastSeenAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountDevices", x => x.Id);
                    table.CheckConstraint("CK_AccountDevice_Class", "\"DeviceClass\" IN ('pc','smartphone','tablet','other')");
                    table.CheckConstraint("CK_AccountDevice_Times", "\"FirstSeenAt\">0 AND \"LastSeenAt\">=\"FirstSeenAt\"");
                    table.ForeignKey(
                        name: "FK_AccountDevices_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "UserServiceNoticeOptOuts",
                columns: table => new
                {
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ChangedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_UserServiceNoticeOptOuts", x => new { x.UserId, x.Kind });
                    table.CheckConstraint("CK_UserServiceNoticeOptOut_ChangedAt", "\"ChangedAt\">0");
                    table.ForeignKey(
                        name: "FK_UserServiceNoticeOptOuts_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccountDevices_UserId_Class_Browser_Os",
                table: "AccountDevices",
                columns: new[] { "UserId", "DeviceClass", "Browser", "Os" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "AccountDeviceId",
                table: "PushDevices");

            migrationBuilder.DropTable(
                name: "AccountDevices");

            migrationBuilder.DropTable(
                name: "UserServiceNoticeOptOuts");
        }
    }
}
