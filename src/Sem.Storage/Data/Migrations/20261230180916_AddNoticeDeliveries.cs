using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddNoticeDeliveries : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NoticeDeliveries",
                columns: table => new
                {
                    MessageId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    Channel = table.Column<string>(type: "TEXT", maxLength: 8, nullable: false),
                    UserId = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    Kind = table.Column<string>(type: "TEXT", maxLength: 48, nullable: false),
                    Due = table.Column<long>(type: "INTEGER", nullable: false),
                    Expires = table.Column<long>(type: "INTEGER", nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    Claim = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    LeaseUntil = table.Column<long>(type: "INTEGER", nullable: true),
                    SentAt = table.Column<long>(type: "INTEGER", nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    ExcludeSessionHash = table.Column<string>(type: "TEXT", maxLength: 64, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NoticeDeliveries", x => new { x.MessageId, x.Channel });
                    table.CheckConstraint("CK_NoticeDelivery_Attempts", "\"Attempts\">=0");
                    table.CheckConstraint("CK_NoticeDelivery_Channel", "\"Channel\" IN ('Mail','Push')");
                    table.CheckConstraint("CK_NoticeDelivery_Claim", "(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
                    table.CheckConstraint("CK_NoticeDelivery_Exclude", "\"ExcludeSessionHash\" IS NULL OR length(\"ExcludeSessionHash\") BETWEEN 1 AND 64");
                    table.CheckConstraint("CK_NoticeDelivery_Kind", "length(\"Kind\") BETWEEN 1 AND 48");
                    table.CheckConstraint("CK_NoticeDelivery_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
                    table.CheckConstraint("CK_NoticeDelivery_Times", "\"Due\">=0 AND \"Expires\">0");
                    table.ForeignKey(
                        name: "FK_NoticeDeliveries_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NoticeDeliveries_Status_Due",
                table: "NoticeDeliveries",
                columns: new[] { "Status", "Due" });

            migrationBuilder.CreateIndex(
                name: "IX_NoticeDeliveries_UserId",
                table: "NoticeDeliveries",
                column: "UserId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NoticeDeliveries");
        }
    }
}
