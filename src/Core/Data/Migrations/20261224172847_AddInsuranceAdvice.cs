using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace LlmRag.Core.Data.Migrations
{
    /// <inheritdoc />
    public partial class AddInsuranceAdvice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "ClauseId",
                table: "Documents",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "EffectiveFrom",
                table: "Documents",
                type: "date",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AdviceRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    ActorVerified = table.Column<bool>(type: "boolean", nullable: false),
                    CaseNo = table.Column<string>(type: "text", nullable: false),
                    CaseKind = table.Column<string>(type: "text", nullable: false),
                    Line = table.Column<string>(type: "text", nullable: false),
                    BaseDate = table.Column<DateOnly>(type: "date", nullable: false),
                    CaseJson = table.Column<string>(type: "text", nullable: false),
                    Notes = table.Column<string>(type: "text", nullable: false),
                    DocumentIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    SourcesJson = table.Column<string>(type: "text", nullable: false),
                    ModelProvider = table.Column<string>(type: "text", nullable: false),
                    ModelName = table.Column<string>(type: "text", nullable: false),
                    PromptVersion = table.Column<string>(type: "text", nullable: false),
                    Prompt = table.Column<string>(type: "text", nullable: false),
                    RawOutput = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Error = table.Column<string>(type: "text", nullable: true),
                    Conclusion = table.Column<string>(type: "text", nullable: false),
                    ResultJson = table.Column<string>(type: "text", nullable: true),
                    DurationMs = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdviceRecords", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "ClauseFiles",
                columns: table => new
                {
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    FileName = table.Column<string>(type: "character varying(260)", maxLength: 260, nullable: false),
                    Bytes = table.Column<byte[]>(type: "bytea", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClauseFiles", x => x.DocumentId);
                    table.ForeignKey(
                        name: "FK_ClauseFiles_Documents_DocumentId",
                        column: x => x.DocumentId,
                        principalTable: "Documents",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "Clauses",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Line = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_Clauses", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AdviceDecisions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AdviceId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Actor = table.Column<string>(type: "text", nullable: false),
                    ActorVerified = table.Column<bool>(type: "boolean", nullable: false),
                    Kind = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    Reason = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AdviceDecisions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AdviceDecisions_AdviceRecords_AdviceId",
                        column: x => x.AdviceId,
                        principalTable: "AdviceRecords",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_Documents_ClauseId_EffectiveFrom",
                table: "Documents",
                columns: new[] { "ClauseId", "EffectiveFrom" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AdviceDecisions_AdviceId",
                table: "AdviceDecisions",
                column: "AdviceId");

            migrationBuilder.CreateIndex(
                name: "IX_AdviceRecords_CaseNo",
                table: "AdviceRecords",
                column: "CaseNo");

            migrationBuilder.CreateIndex(
                name: "IX_AdviceRecords_CreatedAt",
                table: "AdviceRecords",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_Clauses_Line_Name",
                table: "Clauses",
                columns: new[] { "Line", "Name" },
                unique: true);

            migrationBuilder.AddForeignKey(
                name: "FK_Documents_Clauses_ClauseId",
                table: "Documents",
                column: "ClauseId",
                principalTable: "Clauses",
                principalColumn: "Id",
                onDelete: ReferentialAction.Restrict);

            // 查核紀錄只能新增。TRUNCATE 不會觸發逐列的觸發器，所以另外擋。
            migrationBuilder.Sql("""
                CREATE FUNCTION reject_audit_change() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    RAISE EXCEPTION '查核紀錄不可修改或刪除（%）', TG_TABLE_NAME;
                END $$;
                CREATE TRIGGER advice_records_append_only BEFORE UPDATE OR DELETE ON "AdviceRecords" FOR EACH ROW EXECUTE FUNCTION reject_audit_change();
                CREATE TRIGGER advice_records_no_truncate BEFORE TRUNCATE ON "AdviceRecords" FOR EACH STATEMENT EXECUTE FUNCTION reject_audit_change();
                CREATE TRIGGER advice_decisions_append_only BEFORE UPDATE OR DELETE ON "AdviceDecisions" FOR EACH ROW EXECUTE FUNCTION reject_audit_change();
                CREATE TRIGGER advice_decisions_no_truncate BEFORE TRUNCATE ON "AdviceDecisions" FOR EACH STATEMENT EXECUTE FUNCTION reject_audit_change();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // 退回這個版本會連同查核紀錄一起刪除，執行前務必先備份
            migrationBuilder.DropForeignKey(
                name: "FK_Documents_Clauses_ClauseId",
                table: "Documents");

            migrationBuilder.DropTable(
                name: "AdviceDecisions");

            migrationBuilder.DropTable(
                name: "ClauseFiles");

            migrationBuilder.DropTable(
                name: "Clauses");

            migrationBuilder.DropTable(
                name: "AdviceRecords");

            migrationBuilder.Sql("DROP FUNCTION reject_audit_change();");

            migrationBuilder.DropIndex(
                name: "IX_Documents_ClauseId_EffectiveFrom",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "ClauseId",
                table: "Documents");

            migrationBuilder.DropColumn(
                name: "EffectiveFrom",
                table: "Documents");
        }
    }
}
