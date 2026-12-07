using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Financeiro.Migrations.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class CompleteSpreadsheetImportStaging : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_importacoes_tenant_id_espaco_id_content_hash",
                table: "importacoes");

            migrationBuilder.AlterColumn<string>(
                name: "issue_message",
                table: "registros_origem",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(1000)",
                oldMaxLength: 1000,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "issue_code",
                table: "registros_origem",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(50)",
                oldMaxLength: 50,
                oldNullable: true);

            migrationBuilder.AddColumn<int>(
                name: "month",
                table: "registros_origem",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "occurrence_key",
                table: "registros_origem",
                type: "character varying(200)",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "original_values_json",
                table: "registros_origem",
                type: "character varying(8000)",
                maxLength: 8000,
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "import_corrections",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    import_batch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    import_source_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    field_name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    original_value_json = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: true),
                    corrected_value_json = table.Column<string>(type: "character varying(8000)", maxLength: 8000, nullable: true),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    version = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    espaco_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_corrections", x => x.id);
                    table.UniqueConstraint("AK_import_corrections_tenant_id_espaco_id_id", x => new { x.tenant_id, x.espaco_id, x.id });
                    table.CheckConstraint("CK_ImportCorrection_version", "\"version\" > 0");
                    table.ForeignKey(
                        name: "FK_import_corrections_AspNetUsers_created_by",
                        column: x => x.created_by,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_corrections_espacos_tenant_id_espaco_id",
                        columns: x => new { x.tenant_id, x.espaco_id },
                        principalTable: "espacos",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_corrections_importacoes_tenant_id_espaco_id_import_b~",
                        columns: x => new { x.tenant_id, x.espaco_id, x.import_batch_id },
                        principalTable: "importacoes",
                        principalColumns: new[] { "tenant_id", "espaco_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_corrections_registros_origem_tenant_id_espaco_id_imp~",
                        columns: x => new { x.tenant_id, x.espaco_id, x.import_source_record_id },
                        principalTable: "registros_origem",
                        principalColumns: new[] { "tenant_id", "espaco_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "import_issues",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    import_batch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    import_source_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    message = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    severity = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    resolved = table.Column<bool>(type: "boolean", nullable: false),
                    resolved_by = table.Column<Guid>(type: "uuid", nullable: true),
                    resolved_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    version = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    espaco_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_issues", x => x.id);
                    table.UniqueConstraint("AK_import_issues_tenant_id_espaco_id_id", x => new { x.tenant_id, x.espaco_id, x.id });
                    table.CheckConstraint("CK_ImportIssue_severity_enum", "\"severity\" IN ('Error','Warning','Info')");
                    table.CheckConstraint("CK_ImportIssue_version", "\"version\" > 0");
                    table.ForeignKey(
                        name: "FK_import_issues_AspNetUsers_created_by",
                        column: x => x.created_by,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_issues_espacos_tenant_id_espaco_id",
                        columns: x => new { x.tenant_id, x.espaco_id },
                        principalTable: "espacos",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_issues_importacoes_tenant_id_espaco_id_import_batch_~",
                        columns: x => new { x.tenant_id, x.espaco_id, x.import_batch_id },
                        principalTable: "importacoes",
                        principalColumns: new[] { "tenant_id", "espaco_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_issues_registros_origem_tenant_id_espaco_id_import_s~",
                        columns: x => new { x.tenant_id, x.espaco_id, x.import_source_record_id },
                        principalTable: "registros_origem",
                        principalColumns: new[] { "tenant_id", "espaco_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "import_reconciliation_candidates",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    import_batch_id = table.Column<Guid>(type: "uuid", nullable: false),
                    source_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    candidate_record_id = table.Column<Guid>(type: "uuid", nullable: false),
                    match_kind = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    confidence = table.Column<decimal>(type: "numeric(19,2)", precision: 19, scale: 2, nullable: false),
                    reason = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    decision = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    version = table.Column<long>(type: "bigint", nullable: false),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    created_by = table.Column<Guid>(type: "uuid", nullable: true),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    espaco_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_import_reconciliation_candidates", x => x.id);
                    table.UniqueConstraint("AK_import_reconciliation_candidates_tenant_id_espaco_id_id", x => new { x.tenant_id, x.espaco_id, x.id });
                    table.CheckConstraint("CK_ImportReconciliationCandidate_confidence_amount", "\"confidence\" >= 0");
                    table.CheckConstraint("CK_ImportReconciliationCandidate_decision_enum", "\"decision\" IN ('Pending','Linked','Rejected')");
                    table.CheckConstraint("CK_ImportReconciliationCandidate_version", "\"version\" > 0");
                    table.ForeignKey(
                        name: "FK_import_reconciliation_candidates_AspNetUsers_created_by",
                        column: x => x.created_by,
                        principalTable: "AspNetUsers",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_reconciliation_candidates_espacos_tenant_id_espaco_id",
                        columns: x => new { x.tenant_id, x.espaco_id },
                        principalTable: "espacos",
                        principalColumns: new[] { "tenant_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_reconciliation_candidates_importacoes_tenant_id_espa~",
                        columns: x => new { x.tenant_id, x.espaco_id, x.import_batch_id },
                        principalTable: "importacoes",
                        principalColumns: new[] { "tenant_id", "espaco_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_reconciliation_candidates_registros_origem_tenant_id~",
                        columns: x => new { x.tenant_id, x.espaco_id, x.candidate_record_id },
                        principalTable: "registros_origem",
                        principalColumns: new[] { "tenant_id", "espaco_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_import_reconciliation_candidates_registros_origem_tenant_i~1",
                        columns: x => new { x.tenant_id, x.espaco_id, x.source_record_id },
                        principalTable: "registros_origem",
                        principalColumns: new[] { "tenant_id", "espaco_id", "id" },
                        onDelete: ReferentialAction.Restrict);
                });

            // Linhas existentes recebem chave de ocorrência única antes do índice único.
            migrationBuilder.Sql("UPDATE registros_origem SET occurrence_key = CAST(id AS character varying(200))");

            migrationBuilder.CreateIndex(
                name: "IX_registros_origem_import_batch_id_occurrence_key",
                table: "registros_origem",
                columns: new[] { "import_batch_id", "occurrence_key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_importacoes_tenant_id_espaco_id_content_hash",
                table: "importacoes",
                columns: new[] { "tenant_id", "espaco_id", "content_hash" });

            migrationBuilder.CreateIndex(
                name: "IX_import_corrections_created_by",
                table: "import_corrections",
                column: "created_by");

            migrationBuilder.CreateIndex(
                name: "IX_import_corrections_import_source_record_id_field_name_creat~",
                table: "import_corrections",
                columns: new[] { "import_source_record_id", "field_name", "created_at" });

            migrationBuilder.CreateIndex(
                name: "IX_import_corrections_tenant_id_espaco_id_import_batch_id",
                table: "import_corrections",
                columns: new[] { "tenant_id", "espaco_id", "import_batch_id" });

            migrationBuilder.CreateIndex(
                name: "IX_import_corrections_tenant_id_espaco_id_import_source_record~",
                table: "import_corrections",
                columns: new[] { "tenant_id", "espaco_id", "import_source_record_id" });

            migrationBuilder.CreateIndex(
                name: "IX_import_issues_created_by",
                table: "import_issues",
                column: "created_by");

            migrationBuilder.CreateIndex(
                name: "IX_import_issues_import_source_record_id_resolved",
                table: "import_issues",
                columns: new[] { "import_source_record_id", "resolved" });

            migrationBuilder.CreateIndex(
                name: "IX_import_issues_tenant_id_espaco_id_import_batch_id",
                table: "import_issues",
                columns: new[] { "tenant_id", "espaco_id", "import_batch_id" });

            migrationBuilder.CreateIndex(
                name: "IX_import_issues_tenant_id_espaco_id_import_source_record_id",
                table: "import_issues",
                columns: new[] { "tenant_id", "espaco_id", "import_source_record_id" });

            migrationBuilder.CreateIndex(
                name: "IX_import_reconciliation_candidates_created_by",
                table: "import_reconciliation_candidates",
                column: "created_by");

            migrationBuilder.CreateIndex(
                name: "IX_import_reconciliation_candidates_import_batch_id_source_rec~",
                table: "import_reconciliation_candidates",
                columns: new[] { "import_batch_id", "source_record_id", "candidate_record_id" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_import_reconciliation_candidates_tenant_id_espaco_id_candid~",
                table: "import_reconciliation_candidates",
                columns: new[] { "tenant_id", "espaco_id", "candidate_record_id" });

            migrationBuilder.CreateIndex(
                name: "IX_import_reconciliation_candidates_tenant_id_espaco_id_import~",
                table: "import_reconciliation_candidates",
                columns: new[] { "tenant_id", "espaco_id", "import_batch_id" });

            migrationBuilder.CreateIndex(
                name: "IX_import_reconciliation_candidates_tenant_id_espaco_id_source~",
                table: "import_reconciliation_candidates",
                columns: new[] { "tenant_id", "espaco_id", "source_record_id" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "import_corrections");

            migrationBuilder.DropTable(
                name: "import_issues");

            migrationBuilder.DropTable(
                name: "import_reconciliation_candidates");

            migrationBuilder.DropIndex(
                name: "IX_registros_origem_import_batch_id_occurrence_key",
                table: "registros_origem");

            migrationBuilder.DropIndex(
                name: "IX_importacoes_tenant_id_espaco_id_content_hash",
                table: "importacoes");

            migrationBuilder.DropColumn(
                name: "month",
                table: "registros_origem");

            migrationBuilder.DropColumn(
                name: "occurrence_key",
                table: "registros_origem");

            migrationBuilder.DropColumn(
                name: "original_values_json",
                table: "registros_origem");

            migrationBuilder.AlterColumn<string>(
                name: "issue_message",
                table: "registros_origem",
                type: "character varying(1000)",
                maxLength: 1000,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(2000)",
                oldMaxLength: 2000,
                oldNullable: true);

            migrationBuilder.AlterColumn<string>(
                name: "issue_code",
                table: "registros_origem",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(80)",
                oldMaxLength: 80,
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_importacoes_tenant_id_espaco_id_content_hash",
                table: "importacoes",
                columns: new[] { "tenant_id", "espaco_id", "content_hash" },
                unique: true);
        }
    }
}
