using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddNoticeQuestions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "NoticeOperationQuestions",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    OperationId = table.Column<string>(type: "TEXT", nullable: false),
                    Text = table.Column<string>(type: "TEXT", nullable: false),
                    Type = table.Column<string>(type: "TEXT", nullable: false),
                    Required = table.Column<bool>(type: "INTEGER", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NoticeOperationQuestions", x => x.Id);
                    table.CheckConstraint("CK_NoticeOperationQuestions_Text", "length(trim(\"Text\")) BETWEEN 1 AND 200");
                    table.CheckConstraint("CK_NoticeOperationQuestions_Type", "\"Type\" IN ('YesNo','Text')");
                    table.ForeignKey(
                        name: "FK_NoticeOperationQuestions_ManualNotificationOperations_OperationId",
                        column: x => x.OperationId,
                        principalTable: "ManualNotificationOperations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "NoticeQuestionSets",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    OwnerId = table.Column<string>(type: "TEXT", nullable: false),
                    Name = table.Column<string>(type: "TEXT", nullable: false),
                    Shared = table.Column<bool>(type: "INTEGER", nullable: false),
                    CreatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false),
                    DeletedAt = table.Column<long>(type: "INTEGER", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NoticeQuestionSets", x => x.Id);
                    table.CheckConstraint("CK_NoticeQuestionSets_Name", "length(trim(\"Name\")) BETWEEN 1 AND 80");
                    table.ForeignKey(
                        name: "FK_NoticeQuestionSets_AspNetUsers_OwnerId",
                        column: x => x.OwnerId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "NoticeAnswers",
                columns: table => new
                {
                    QuestionId = table.Column<string>(type: "TEXT", nullable: false),
                    UserId = table.Column<string>(type: "TEXT", nullable: false),
                    Value = table.Column<string>(type: "TEXT", nullable: true),
                    UpdatedAt = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NoticeAnswers", x => new { x.QuestionId, x.UserId });
                    table.CheckConstraint("CK_NoticeAnswers_Value", "\"Value\" IS NULL OR length(\"Value\") <= 2000");
                    table.ForeignKey(
                        name: "FK_NoticeAnswers_AspNetUsers_UserId",
                        column: x => x.UserId,
                        principalTable: "AspNetUsers",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_NoticeAnswers_NoticeOperationQuestions_QuestionId",
                        column: x => x.QuestionId,
                        principalTable: "NoticeOperationQuestions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "NoticeQuestions",
                columns: table => new
                {
                    Id = table.Column<string>(type: "TEXT", nullable: false),
                    SetId = table.Column<string>(type: "TEXT", nullable: false),
                    Text = table.Column<string>(type: "TEXT", nullable: false),
                    Type = table.Column<string>(type: "TEXT", nullable: false),
                    Required = table.Column<bool>(type: "INTEGER", nullable: false),
                    SortOrder = table.Column<int>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_NoticeQuestions", x => x.Id);
                    table.CheckConstraint("CK_NoticeQuestions_Text", "length(trim(\"Text\")) BETWEEN 1 AND 200");
                    table.CheckConstraint("CK_NoticeQuestions_Type", "\"Type\" IN ('YesNo','Text')");
                    table.ForeignKey(
                        name: "FK_NoticeQuestions_NoticeQuestionSets_SetId",
                        column: x => x.SetId,
                        principalTable: "NoticeQuestionSets",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_NoticeAnswers_UserId",
                table: "NoticeAnswers",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "IX_NoticeOperationQuestions_OperationId_SortOrder",
                table: "NoticeOperationQuestions",
                columns: new[] { "OperationId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_NoticeQuestions_SetId_SortOrder",
                table: "NoticeQuestions",
                columns: new[] { "SetId", "SortOrder" });

            migrationBuilder.CreateIndex(
                name: "IX_NoticeQuestionSets_OwnerId_DeletedAt",
                table: "NoticeQuestionSets",
                columns: new[] { "OwnerId", "DeletedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "NoticeAnswers");

            migrationBuilder.DropTable(
                name: "NoticeQuestions");

            migrationBuilder.DropTable(
                name: "NoticeOperationQuestions");

            migrationBuilder.DropTable(
                name: "NoticeQuestionSets");
        }
    }
}
