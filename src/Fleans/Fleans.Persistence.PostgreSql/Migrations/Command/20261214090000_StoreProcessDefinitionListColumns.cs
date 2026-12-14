using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleans.Persistence.PostgreSql.Migrations.Command
{
    /// <summary>
    /// ProcessDefinitions list columns (#1224): <c>ActivityCount</c>, <c>SequenceFlowCount</c> and
    /// <c>BpmnSha256</c> are written with each definition, so list endpoints and version fingerprints
    /// no longer read the BPMN XML or deserialize the workflow per row. The key index becomes a unique
    /// (<c>ProcessDefinitionKey</c>, <c>Version</c>) index. Pre-1.0 there is no data carry-over:
    /// existing rows get zero counts and an empty hash; a fresh database is the upgrade path.
    /// </summary>
    public partial class StoreProcessDefinitionListColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ProcessDefinitions_ProcessDefinitionKey",
                table: "ProcessDefinitions");

            migrationBuilder.AddColumn<int>(
                name: "ActivityCount",
                table: "ProcessDefinitions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string>(
                name: "BpmnSha256",
                table: "ProcessDefinitions",
                type: "character varying(64)",
                maxLength: 64,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<int>(
                name: "SequenceFlowCount",
                table: "ProcessDefinitions",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateIndex(
                name: "IX_ProcessDefinitions_ProcessDefinitionKey_Version",
                table: "ProcessDefinitions",
                columns: new[] { "ProcessDefinitionKey", "Version" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ProcessDefinitions_ProcessDefinitionKey_Version",
                table: "ProcessDefinitions");

            migrationBuilder.DropColumn(
                name: "ActivityCount",
                table: "ProcessDefinitions");

            migrationBuilder.DropColumn(
                name: "BpmnSha256",
                table: "ProcessDefinitions");

            migrationBuilder.DropColumn(
                name: "SequenceFlowCount",
                table: "ProcessDefinitions");

            migrationBuilder.CreateIndex(
                name: "IX_ProcessDefinitions_ProcessDefinitionKey",
                table: "ProcessDefinitions",
                column: "ProcessDefinitionKey");
        }
    }
}
