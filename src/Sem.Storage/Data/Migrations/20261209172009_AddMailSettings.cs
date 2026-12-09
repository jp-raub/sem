using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMailSettings : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MailSettingsRevisions",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    Host = table.Column<string>(type: "TEXT", maxLength: 253, nullable: false),
                    Port = table.Column<int>(type: "INTEGER", nullable: false),
                    Security = table.Column<int>(type: "INTEGER", nullable: false),
                    Username = table.Column<string>(type: "TEXT", maxLength: 256, nullable: true),
                    ProtectedPassword = table.Column<byte[]>(type: "BLOB", nullable: true),
                    FromAddress = table.Column<string>(type: "TEXT", maxLength: 254, nullable: false),
                    FromDisplayName = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    CreatedBy = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false),
                    VerifiedAt = table.Column<long>(type: "INTEGER", nullable: true),
                    VerifiedBy = table.Column<string>(type: "TEXT", maxLength: 450, nullable: true),
                    State = table.Column<string>(type: "TEXT", maxLength: 16, nullable: false),
                    RowVersion = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MailSettingsRevisions", x => x.Id);
                    table.CheckConstraint("CK_MailSettingsRevision_Credentials", "(\"Username\" IS NULL) = (\"ProtectedPassword\" IS NULL)");
                    table.CheckConstraint("CK_MailSettingsRevision_From", "length(\"FromAddress\") BETWEEN 3 AND 254 AND length(\"FromDisplayName\") BETWEEN 1 AND 64");
                    table.CheckConstraint("CK_MailSettingsRevision_Host", "length(\"Host\") BETWEEN 1 AND 253");
                    table.CheckConstraint("CK_MailSettingsRevision_Id", "length(\"Id\") = 36");
                    table.CheckConstraint("CK_MailSettingsRevision_Password", "\"ProtectedPassword\" IS NULL OR (typeof(\"ProtectedPassword\") = 'blob' AND length(\"ProtectedPassword\") BETWEEN 36 AND 8192 AND substr(\"ProtectedPassword\", 1, 4) = X'09F0C9F0')");
                    table.CheckConstraint("CK_MailSettingsRevision_Port", "\"Port\" IN (587,465,2525)");
                    table.CheckConstraint("CK_MailSettingsRevision_Security", "\"Security\" IN (0,1)");
                    table.CheckConstraint("CK_MailSettingsRevision_State", "\"State\" IN ('Draft','Verified','Superseded') AND \"RowVersion\" > 0 AND \"CreatedAt\" >= 0");
                    table.CheckConstraint("CK_MailSettingsRevision_Username", "\"Username\" IS NULL OR length(\"Username\") BETWEEN 1 AND 256");
                    table.CheckConstraint("CK_MailSettingsRevision_Verified", "(\"VerifiedAt\" IS NULL) = (\"VerifiedBy\" IS NULL) AND (\"VerifiedAt\" IS NULL OR \"VerifiedAt\" >= \"CreatedAt\") AND (\"State\" <> 'Verified' OR \"VerifiedAt\" IS NOT NULL) AND (\"State\" <> 'Draft' OR \"VerifiedAt\" IS NULL)");
                    table.ForeignKey(
                        name: "FK_MailSettingsRevisions_AspNetUsers_CreatedBy",
                        column: x => x.CreatedBy,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MailSettingsRevisions_AspNetUsers_VerifiedBy",
                        column: x => x.VerifiedBy,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MailSettingsState",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    ActiveRevisionId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: true),
                    PreviousRevisionId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: true),
                    Epoch = table.Column<long>(type: "INTEGER", nullable: false),
                    ChangedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    ChangedBy = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MailSettingsState", x => x.Id);
                    table.CheckConstraint("CK_MailSettingsState_Epoch", "\"Epoch\" > 0 AND \"ChangedAt\" >= 0");
                    table.CheckConstraint("CK_MailSettingsState_Id", "\"Id\" = 1");
                    table.CheckConstraint("CK_MailSettingsState_Revisions", "\"PreviousRevisionId\" IS NULL OR (\"ActiveRevisionId\" IS NOT NULL AND \"PreviousRevisionId\" <> \"ActiveRevisionId\")");
                    table.ForeignKey(
                        name: "FK_MailSettingsState_AspNetUsers_ChangedBy",
                        column: x => x.ChangedBy,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MailSettingsState_MailSettingsRevisions_ActiveRevisionId",
                        column: x => x.ActiveRevisionId,
                        principalTable: "MailSettingsRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_MailSettingsState_MailSettingsRevisions_PreviousRevisionId",
                        column: x => x.PreviousRevisionId,
                        principalTable: "MailSettingsRevisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MailSettingsRevisions_CreatedBy",
                table: "MailSettingsRevisions",
                column: "CreatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_MailSettingsRevisions_VerifiedBy",
                table: "MailSettingsRevisions",
                column: "VerifiedBy");

            migrationBuilder.CreateIndex(
                name: "IX_MailSettingsState_ActiveRevisionId",
                table: "MailSettingsState",
                column: "ActiveRevisionId");

            migrationBuilder.CreateIndex(
                name: "IX_MailSettingsState_ChangedBy",
                table: "MailSettingsState",
                column: "ChangedBy");

            migrationBuilder.CreateIndex(
                name: "IX_MailSettingsState_PreviousRevisionId",
                table: "MailSettingsState",
                column: "PreviousRevisionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MailSettingsState");

            migrationBuilder.DropTable(
                name: "MailSettingsRevisions");
        }
    }
}
