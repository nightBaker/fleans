using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Fleans.Persistence.PostgreSql.Migrations.Command
{
    /// <inheritdoc />
    public partial class MessageCorrelationDeliveryOperationId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DeliveryAttempted",
                table: "MessageCorrelations");

            migrationBuilder.AddColumn<Guid>(
                name: "DeliveryOperationId",
                table: "MessageCorrelations",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DeliveryOperationId",
                table: "MessageCorrelations");

            migrationBuilder.AddColumn<bool>(
                name: "DeliveryAttempted",
                table: "MessageCorrelations",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }
    }
}
