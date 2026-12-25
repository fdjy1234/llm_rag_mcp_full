using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LlmRag.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class SeparatePersonalData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "PersonalDataSeparated",
                table: "AdviceRecords",
                type: "boolean",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AdviceOriginals",
                columns: table => new
                {
                    AdviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    CaseJson = table.Column<string>(type: "text", nullable: false),
                    Notes = table.Column<string>(type: "text", nullable: false),
                    ResultJson = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdviceOriginals", x => x.AdviceId);
                    table.ForeignKey(
                        name: "FK_AdviceOriginals_AdviceRecords_AdviceId",
                        column: x => x.AdviceId,
                        principalTable: "AdviceRecords",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "DecisionOriginals",
                columns: table => new
                {
                    DecisionId = table.Column<Guid>(type: "uuid", nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false),
                    Conditions = table.Column<string>(type: "text", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_DecisionOriginals", x => x.DecisionId);
                    table.ForeignKey(
                        name: "FK_DecisionOriginals_AdviceDecisions_DecisionId",
                        column: x => x.DecisionId,
                        principalTable: "AdviceDecisions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            // 原文到期可以刪除，但不能修改，否則無法當作查核的依據
            migrationBuilder.Sql("""
                CREATE FUNCTION reject_original_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '個資原文只能刪除，不可修改（%）', TG_TABLE_NAME;
                END $$;
                CREATE TRIGGER advice_originals_no_update BEFORE UPDATE ON "AdviceOriginals" FOR EACH ROW EXECUTE FUNCTION reject_original_change();
                CREATE TRIGGER decision_originals_no_update BEFORE UPDATE ON "DecisionOriginals" FOR EACH ROW EXECUTE FUNCTION reject_original_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AdviceOriginals");

            migrationBuilder.DropTable(
                name: "DecisionOriginals");

            migrationBuilder.Sql("DROP FUNCTION reject_original_change();");

            migrationBuilder.DropColumn(
                name: "PersonalDataSeparated",
                table: "AdviceRecords");
        }
    }
}
