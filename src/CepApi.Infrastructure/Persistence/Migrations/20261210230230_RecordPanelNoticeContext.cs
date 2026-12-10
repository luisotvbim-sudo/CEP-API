using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CepApi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RecordPanelNoticeContext : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PanelCriterion",
                schema: "time_control",
                table: "notification_dispatches",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PanelPersonId",
                schema: "time_control",
                table: "notification_dispatches",
                type: "uuid",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PanelCriterion",
                schema: "time_control",
                table: "notification_dispatches");

            migrationBuilder.DropColumn(
                name: "PanelPersonId",
                schema: "time_control",
                table: "notification_dispatches");
        }
    }
}
