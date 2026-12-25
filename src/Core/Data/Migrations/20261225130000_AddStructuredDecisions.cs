using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LlmRag.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddStructuredDecisions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "Conditions",
                table: "AdviceDecisions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FinalConclusion",
                table: "AdviceDecisions",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "SawAdvice",
                table: "AdviceDecisions",
                type: "boolean",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Conditions",
                table: "AdviceDecisions");

            migrationBuilder.DropColumn(
                name: "FinalConclusion",
                table: "AdviceDecisions");

            migrationBuilder.DropColumn(
                name: "SawAdvice",
                table: "AdviceDecisions");
        }
    }
}
