using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleans.Persistence.PostgreSql.Migrations.Command
{
    /// <summary>
    /// Indexes the user-task inbox (#1222). <c>GetPendingUserTasks</c> reads live tasks only
    /// (<c>TaskState</c> Created = 0, Claimed = 1), so every index here is partial: finished tasks,
    /// which stay until their instance is purged, are not in them.
    /// The two GIN indexes are expression indexes on <c>("CandidateUsers"::jsonb)</c> /
    /// <c>("CandidateGroups"::jsonb)</c> for the <c>@&gt;</c> filter in
    /// <c>PostgresUserTaskFilterStrategy</c>; EF Core cannot model them, so they are raw SQL and
    /// absent from the model snapshot.
    /// </summary>
    public partial class AddUserTaskInboxIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_UserTasks_Assignee",
                table: "UserTasks",
                column: "Assignee",
                filter: "\"TaskState\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_UserTasks_ClaimedBy",
                table: "UserTasks",
                column: "ClaimedBy",
                filter: "\"TaskState\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_UserTasks_CreatedAt",
                table: "UserTasks",
                column: "CreatedAt",
                descending: new[] { true },
                filter: "\"TaskState\" IN (0, 1)");

            migrationBuilder.Sql(
                """CREATE INDEX "IX_UserTasks_CandidateUsers" ON "UserTasks" USING gin (("CandidateUsers"::jsonb) jsonb_path_ops) WHERE "TaskState" IN (0, 1);""");

            migrationBuilder.Sql(
                """CREATE INDEX "IX_UserTasks_CandidateGroups" ON "UserTasks" USING gin (("CandidateGroups"::jsonb) jsonb_path_ops) WHERE "TaskState" IN (0, 1);""");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DROP INDEX "IX_UserTasks_CandidateGroups";""");

            migrationBuilder.Sql("""DROP INDEX "IX_UserTasks_CandidateUsers";""");

            migrationBuilder.DropIndex(
                name: "IX_UserTasks_CreatedAt",
                table: "UserTasks");

            migrationBuilder.DropIndex(
                name: "IX_UserTasks_ClaimedBy",
                table: "UserTasks");

            migrationBuilder.DropIndex(
                name: "IX_UserTasks_Assignee",
                table: "UserTasks");
        }
    }
}
