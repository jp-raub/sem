using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Web.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddProxyAnswersNotificationKind : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_BusinessNotifications_Kind",
                table: "BusinessNotifications");

            migrationBuilder.AddCheckConstraint(
                name: "CK_BusinessNotifications_Kind",
                table: "BusinessNotifications",
                sql: "\"Kind\" IN ('Register','Release','Answers')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_BusinessNotifications_Kind",
                table: "BusinessNotifications");

            migrationBuilder.AddCheckConstraint(
                name: "CK_BusinessNotifications_Kind",
                table: "BusinessNotifications",
                sql: "\"Kind\" IN ('Register','Release')");
        }
    }
}
