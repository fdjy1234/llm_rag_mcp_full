using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LlmRag.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddModelTrust : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PersonalDataSent",
                table: "AdviceRecords",
                type: "boolean",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Prompt",
                table: "AdviceOriginals",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RawOutput",
                table: "AdviceOriginals",
                type: "text",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PersonalDataSent",
                table: "AdviceRecords");

            migrationBuilder.DropColumn(
                name: "Prompt",
                table: "AdviceOriginals");

            migrationBuilder.DropColumn(
                name: "RawOutput",
                table: "AdviceOriginals");
        }
    }
}
