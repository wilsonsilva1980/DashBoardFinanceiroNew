using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Financeiro.Migrations.PostgreSql.Migrations
{
    /// <inheritdoc />
    public partial class ImportEntityReconciliation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ImportReconciliationCandidate_decision_enum",
                table: "import_reconciliation_candidates");

            migrationBuilder.AlterColumn<Guid>(
                name: "candidate_record_id",
                table: "import_reconciliation_candidates",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "differences_json",
                table: "import_reconciliation_candidates",
                type: "character varying(8000)",
                maxLength: 8000,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "target_entity_id",
                table: "import_reconciliation_candidates",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "target_entity_type",
                table: "import_reconciliation_candidates",
                type: "character varying(50)",
                maxLength: 50,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "target_entity_version",
                table: "import_reconciliation_candidates",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_import_reconciliation_candidates_import_batch_id_source_re~1",
                table: "import_reconciliation_candidates",
                columns: new[] { "import_batch_id", "source_record_id", "target_entity_type", "target_entity_id" });

            migrationBuilder.AddCheckConstraint(
                name: "CK_ImportReconciliationCandidate_decision_enum",
                table: "import_reconciliation_candidates",
                sql: "\"decision\" IN ('Pending','Linked','Rejected','LinkedWithChanges')");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_import_reconciliation_candidates_import_batch_id_source_re~1",
                table: "import_reconciliation_candidates");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ImportReconciliationCandidate_decision_enum",
                table: "import_reconciliation_candidates");

            migrationBuilder.DropColumn(
                name: "differences_json",
                table: "import_reconciliation_candidates");

            migrationBuilder.DropColumn(
                name: "target_entity_id",
                table: "import_reconciliation_candidates");

            migrationBuilder.DropColumn(
                name: "target_entity_type",
                table: "import_reconciliation_candidates");

            migrationBuilder.DropColumn(
                name: "target_entity_version",
                table: "import_reconciliation_candidates");

            migrationBuilder.AlterColumn<Guid>(
                name: "candidate_record_id",
                table: "import_reconciliation_candidates",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ImportReconciliationCandidate_decision_enum",
                table: "import_reconciliation_candidates",
                sql: "\"decision\" IN ('Pending','Linked','Rejected')");
        }
    }
}
