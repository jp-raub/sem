using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Sem.Storage.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddCheckinShortCode : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ShortCodeHash",
                table: "EventParticipantQrs",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_EventParticipantQrs_EventId_ShortCodeHash",
                table: "EventParticipantQrs",
                columns: new[] { "EventId", "ShortCodeHash" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ParticipantQr_ShortCode",
                table: "EventParticipantQrs",
                sql: "\"ShortCodeHash\" IS NULL OR length(\"ShortCodeHash\")=64");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_EventParticipantQrs_EventId_ShortCodeHash",
                table: "EventParticipantQrs");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ParticipantQr_ShortCode",
                table: "EventParticipantQrs");

            migrationBuilder.DropColumn(
                name: "ShortCodeHash",
                table: "EventParticipantQrs");
        }
    }
}
