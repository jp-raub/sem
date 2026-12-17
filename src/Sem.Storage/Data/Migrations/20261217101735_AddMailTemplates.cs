using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddMailTemplates : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "MailTemplates",
                columns: table => new
                {
                    KindId = table.Column<string>(type: "TEXT", maxLength: 64, nullable: false),
                    SubjectTemplate = table.Column<string>(type: "TEXT", nullable: true),
                    BodyTemplate = table.Column<string>(type: "TEXT", nullable: true),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MailTemplates", x => x.KindId);
                    table.CheckConstraint("CK_MailTemplates_Content", "(\"SubjectTemplate\" IS NULL AND \"BodyTemplate\" IS NULL) OR (\"SubjectTemplate\" IS NOT NULL AND \"BodyTemplate\" IS NOT NULL AND length(\"SubjectTemplate\") BETWEEN 1 AND 120 AND length(\"BodyTemplate\") BETWEEN 1 AND 4000)");
                    table.CheckConstraint("CK_MailTemplates_KindId", "length(\"KindId\") BETWEEN 1 AND 64 AND \"KindId\" GLOB '[a-z]*' AND \"KindId\" NOT GLOB '*[^a-z0-9._]*'");
                    table.CheckConstraint("CK_MailTemplates_Version", "\"Version\" >= 1 AND \"UpdatedAt\" >= 0");
                    table.ForeignKey(
                        name: "FK_MailTemplates_AspNetUsers_UpdatedBy",
                        column: x => x.UpdatedBy,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "MailTemplateSettings",
                columns: table => new
                {
                    Id = table.Column<int>(type: "INTEGER", nullable: false),
                    ServiceName = table.Column<string>(type: "TEXT", maxLength: 30, nullable: false, defaultValue: "SEM"),
                    Signature = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false, defaultValue: ""),
                    Version = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedBy = table.Column<string>(type: "TEXT", maxLength: 450, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MailTemplateSettings", x => x.Id);
                    table.CheckConstraint("CK_MailTemplateSettings_Id", "\"Id\" = 1");
                    table.CheckConstraint("CK_MailTemplateSettings_ServiceName", "length(\"ServiceName\") BETWEEN 1 AND 30");
                    table.CheckConstraint("CK_MailTemplateSettings_Signature", "length(\"Signature\") <= 200");
                    table.CheckConstraint("CK_MailTemplateSettings_Version", "\"Version\" >= 1 AND \"UpdatedAt\" >= 0");
                    table.ForeignKey(
                        name: "FK_MailTemplateSettings_AspNetUsers_UpdatedBy",
                        column: x => x.UpdatedBy,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MailTemplates_UpdatedBy",
                table: "MailTemplates",
                column: "UpdatedBy");

            migrationBuilder.CreateIndex(
                name: "IX_MailTemplateSettings_UpdatedBy",
                table: "MailTemplateSettings",
                column: "UpdatedBy");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "MailTemplates");

            migrationBuilder.DropTable(
                name: "MailTemplateSettings");
        }
    }
}
