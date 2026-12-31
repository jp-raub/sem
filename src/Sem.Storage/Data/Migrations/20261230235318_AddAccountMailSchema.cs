using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddAccountMailSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "EmailConfirmedAt",
                table: "PasskeyDeletionProofs",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "EmailSentAt",
                table: "PasskeyDeletionProofs",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "EmailTokenHash",
                table: "PasskeyDeletionProofs",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AccountDeletionMails",
                columns: table => new
                {
                    RequestId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    ProtectedPayload = table.Column<string>(type: "TEXT", maxLength: 2048, nullable: false),
                    Status = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    Attempts = table.Column<int>(type: "INTEGER", nullable: false),
                    Due = table.Column<long>(type: "INTEGER", nullable: false),
                    Expires = table.Column<long>(type: "INTEGER", nullable: false),
                    Claim = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true),
                    LeaseUntil = table.Column<long>(type: "INTEGER", nullable: true),
                    SentAt = table.Column<long>(type: "INTEGER", nullable: true),
                    Error = table.Column<string>(type: "TEXT", maxLength: 32, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AccountDeletionMails", x => x.RequestId);
                    table.CheckConstraint("CK_AccountDeletionMail_Attempts", "\"Attempts\">=0");
                    table.CheckConstraint("CK_AccountDeletionMail_Claim", "(\"Status\"='Sending' AND \"Claim\" IS NOT NULL AND \"LeaseUntil\" IS NOT NULL) OR (\"Status\"<>'Sending' AND \"Claim\" IS NULL AND \"LeaseUntil\" IS NULL)");
                    table.CheckConstraint("CK_AccountDeletionMail_Payload", "length(\"ProtectedPayload\") BETWEEN 1 AND 2048");
                    table.CheckConstraint("CK_AccountDeletionMail_Status", "\"Status\" IN ('Pending','Sending','Sent','Cancelled','Failed')");
                    table.CheckConstraint("CK_AccountDeletionMail_Times", "\"Due\">=0 AND \"Expires\">0");
                });

            migrationBuilder.CreateIndex(
                name: "IX_AccountDeletionMails_Status_Due",
                table: "AccountDeletionMails",
                columns: new[] { "Status", "Due" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AccountDeletionMails");

            migrationBuilder.DropColumn(
                name: "EmailConfirmedAt",
                table: "PasskeyDeletionProofs");

            migrationBuilder.DropColumn(
                name: "EmailSentAt",
                table: "PasskeyDeletionProofs");

            migrationBuilder.DropColumn(
                name: "EmailTokenHash",
                table: "PasskeyDeletionProofs");
        }
    }
}
