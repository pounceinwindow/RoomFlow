using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace RoomFlow.Core.Migrations
{
    /// <inheritdoc />
    public partial class BookingFieldSnapshot : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "FieldSnapshotJson",
                table: "Bookings",
                type: "jsonb",
                nullable: false,
                defaultValue: "[]");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "FieldSnapshotJson",
                table: "Bookings");
        }
    }
}
