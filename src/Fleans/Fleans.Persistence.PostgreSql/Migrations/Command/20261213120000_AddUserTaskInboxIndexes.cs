using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleans.Persistence.PostgreSql.Migrations.Command
{
    /// <summary>
    /// Indexes the user-task inbox (#1222). <c>GetPendingUserTasks</c> reads live tasks only
    /// (<c>TaskState</c> Created = 0, Claimed = 1), so every index here is partial: finished tasks,
    /// which stay until their instance is purged, are not in them.
    /// <c>CandidateUsers</c> / <c>CandidateGroups</c> change from JSON <c>text</c> to <c>text[]</c> with
    /// GIN indexes for the <c>@&gt;</c> filter. Pre-1.0 there is no data carry-over: existing rows get
    /// empty candidate lists; a fresh database is the upgrade path.
    /// </summary>
    public partial class AddUserTaskInboxIndexes : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // No implicit cast from text to text[], so AlterColumn alone fails; USING sets the new value.
            migrationBuilder.Sql(
                """ALTER TABLE "UserTasks" ALTER COLUMN "CandidateGroups" TYPE text[] USING '{}'::text[];""");

            migrationBuilder.Sql(
                """ALTER TABLE "UserTasks" ALTER COLUMN "CandidateUsers" TYPE text[] USING '{}'::text[];""");

            migrationBuilder.CreateIndex(
                name: "IX_UserTasks_Assignee",
                table: "UserTasks",
                column: "Assignee",
                filter: "\"TaskState\" IN (0, 1)");

            migrationBuilder.CreateIndex(
                name: "IX_UserTasks_CandidateGroups",
                table: "UserTasks",
                column: "CandidateGroups",
                filter: "\"TaskState\" IN (0, 1)")
                .Annotation("Npgsql:IndexMethod", "gin");

            migrationBuilder.CreateIndex(
                name: "IX_UserTasks_CandidateUsers",
                table: "UserTasks",
                column: "CandidateUsers",
                filter: "\"TaskState\" IN (0, 1)")
                .Annotation("Npgsql:IndexMethod", "gin");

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
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_UserTasks_CreatedAt",
                table: "UserTasks");

            migrationBuilder.DropIndex(
                name: "IX_UserTasks_ClaimedBy",
                table: "UserTasks");

            migrationBuilder.DropIndex(
                name: "IX_UserTasks_CandidateUsers",
                table: "UserTasks");

            migrationBuilder.DropIndex(
                name: "IX_UserTasks_CandidateGroups",
                table: "UserTasks");

            migrationBuilder.DropIndex(
                name: "IX_UserTasks_Assignee",
                table: "UserTasks");

            migrationBuilder.Sql(
                """ALTER TABLE "UserTasks" ALTER COLUMN "CandidateUsers" TYPE text USING '[]';""");

            migrationBuilder.Sql(
                """ALTER TABLE "UserTasks" ALTER COLUMN "CandidateGroups" TYPE text USING '[]';""");
        }
    }
}
