using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleans.Persistence.PostgreSql.Migrations.Command
{
    /// <summary>
    /// Indexes the instance lists (#1223). <c>(ProcessDefinitionId, CreatedAt DESC, Id)</c> serves a
    /// version's list in its default newest-first order and replaces the single-column
    /// ProcessDefinitionId index (same prefix). The partial <c>(ProcessDefinitionId, Id)</c> index on
    /// unfinished instances serves the running-instance count and the keyset batches of instance
    /// migration without walking the finished history.
    /// </summary>
    public partial class AddWorkflowInstanceListIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WorkflowInstances_ProcessDefinitionId",
                table: "WorkflowInstances");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowInstances_ProcessDefinitionId_CreatedAt_Id",
                table: "WorkflowInstances",
                columns: new[] { "ProcessDefinitionId", "CreatedAt", "Id" },
                descending: new[] { false, true, false });

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowInstances_ProcessDefinitionId_Id_NotCompleted",
                table: "WorkflowInstances",
                columns: new[] { "ProcessDefinitionId", "Id" },
                filter: "NOT \"IsCompleted\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_WorkflowInstances_ProcessDefinitionId_CreatedAt_Id",
                table: "WorkflowInstances");

            migrationBuilder.DropIndex(
                name: "IX_WorkflowInstances_ProcessDefinitionId_Id_NotCompleted",
                table: "WorkflowInstances");

            migrationBuilder.CreateIndex(
                name: "IX_WorkflowInstances_ProcessDefinitionId",
                table: "WorkflowInstances",
                column: "ProcessDefinitionId");
        }
    }
}
