using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class RelaxEventQuestionPublicText : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_EventQuestions_PublicText",
                table: "EventQuestions");

            migrationBuilder.AddCheckConstraint(
                name: "CK_EventQuestions_PublicText",
                table: "EventQuestions",
                sql: "\"PublicText\"=0 OR \"Type\"='Text'");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_EventQuestions_PublicText",
                table: "EventQuestions");

            migrationBuilder.AddCheckConstraint(
                name: "CK_EventQuestions_PublicText",
                table: "EventQuestions",
                sql: "\"PublicText\"=0 OR (\"Type\"='Text' AND \"Public\"=1)");
        }
    }
}
