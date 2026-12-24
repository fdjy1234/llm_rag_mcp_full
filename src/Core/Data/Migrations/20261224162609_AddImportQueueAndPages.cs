using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LlmRag.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddImportQueueAndPages : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PendingContent",
                table: "Documents",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingHash",
                table: "Documents",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ProcessedChunks",
                table: "Documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "TotalChunks",
                table: "Documents",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "Page",
                table: "Chunks",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PendingContent",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "PendingHash",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "ProcessedChunks",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "TotalChunks",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "Page",
                table: "Chunks");
        }
    }
}
