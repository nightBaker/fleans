using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleans.Persistence.PostgreSql.Migrations.Command
{
    /// <inheritdoc />
    public partial class ProcessDefinitionKeyOnSubscriptionsAndUserTasks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ProcessDefinitionKey",
                table: "UserTasks",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ProcessDefinitionKey",
                table: "SignalSubscriptions",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "ProcessDefinitionKey",
                table: "MessageSubscriptions",
                type: "character varying(256)",
                maxLength: 256,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "CorrelatedProcessDefinitionKey",
                table: "MessageDeduplications",
                type: "character varying(256)",
                maxLength: 256,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ProcessDefinitionKey",
                table: "UserTasks");

            migrationBuilder.DropColumn(
                name: "ProcessDefinitionKey",
                table: "SignalSubscriptions");

            migrationBuilder.DropColumn(
                name: "ProcessDefinitionKey",
                table: "MessageSubscriptions");

            migrationBuilder.DropColumn(
                name: "CorrelatedProcessDefinitionKey",
                table: "MessageDeduplications");
        }
    }
}
