using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RoomFlow.Core.Migrations
{
    /// <inheritdoc />
    public partial class WaitlistCustomFields : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "CustomValuesJson",
                table: "WaitEntries",
                type: "jsonb",
                nullable: false,
                defaultValue: "{}");

            migrationBuilder.AddColumn<string>(
                name: "FieldSnapshotJson",
                table: "WaitEntries",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CustomValuesJson",
                table: "WaitEntries");

            migrationBuilder.DropColumn(
                name: "FieldSnapshotJson",
                table: "WaitEntries");
        }
    }
}
