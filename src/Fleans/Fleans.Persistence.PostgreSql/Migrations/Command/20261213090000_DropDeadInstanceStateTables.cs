using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleans.Persistence.PostgreSql.Migrations.Command
{
    /// <summary>
    /// Drops GatewayForks, ComplexGatewayJoinStates and TimerCycleTracking (#1221): since instance
    /// state moved to the journal, nothing writes or reads them; the grain keeps that state in its
    /// snapshot.
    /// </summary>
    public partial class DropDeadInstanceStateTables : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ComplexGatewayJoinStates");

            migrationBuilder.DropTable(
                name: "GatewayForks");

            migrationBuilder.DropTable(
                name: "TimerCycleTracking");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ComplexGatewayJoinStates",
                columns: table => new
                {
                    WorkflowInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    FirstActivityInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    GatewayActivityId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    WaitingTokenCount = table.Column<int>(type: "integer", nullable: false),
                    HasFired = table.Column<bool>(type: "boolean", nullable: false),
                    ActivationCondition = table.Column<string>(type: "character varying(1024)", maxLength: 1024, nullable: true),
                    ScopeId = table.Column<Guid>(type: "uuid", nullable: true),
                    ExpectedTokenCount = table.Column<int>(type: "integer", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ComplexGatewayJoinStates", x => new { x.WorkflowInstanceId, x.FirstActivityInstanceId });
                    table.ForeignKey(
                        name: "FK_ComplexGatewayJoinStates_WorkflowInstances_WorkflowInstance~",
                        column: x => x.WorkflowInstanceId,
                        principalTable: "WorkflowInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "GatewayForks",
                columns: table => new
                {
                    ForkInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConsumedTokenId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedTokenIds = table.Column<string>(type: "text", nullable: false),
                    WorkflowInstanceId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GatewayForks", x => x.ForkInstanceId);
                    table.ForeignKey(
                        name: "FK_GatewayForks_WorkflowInstances_WorkflowInstanceId",
                        column: x => x.WorkflowInstanceId,
                        principalTable: "WorkflowInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "TimerCycleTracking",
                columns: table => new
                {
                    HostActivityInstanceId = table.Column<Guid>(type: "uuid", nullable: false),
                    TimerActivityId = table.Column<string>(type: "character varying(256)", maxLength: 256, nullable: false),
                    TimerType = table.Column<int>(type: "integer", nullable: false),
                    TimerExpression = table.Column<string>(type: "character varying(512)", maxLength: 512, nullable: false),
                    WorkflowInstanceId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_TimerCycleTracking", x => new { x.HostActivityInstanceId, x.TimerActivityId });
                    table.ForeignKey(
                        name: "FK_TimerCycleTracking_WorkflowInstances_WorkflowInstanceId",
                        column: x => x.WorkflowInstanceId,
                        principalTable: "WorkflowInstances",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GatewayForks_WorkflowInstanceId",
                table: "GatewayForks",
                column: "WorkflowInstanceId");

            migrationBuilder.CreateIndex(
                name: "IX_TimerCycleTracking_WorkflowInstanceId",
                table: "TimerCycleTracking",
                column: "WorkflowInstanceId");
        }
    }
}
