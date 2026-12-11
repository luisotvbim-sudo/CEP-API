using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CepApi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class PersistPanelNoticePeriod : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateOnly>(
                name: "PanelFrom",
                schema: "time_control",
                table: "notification_dispatches",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "PanelTo",
                schema: "time_control",
                table: "notification_dispatches",
                type: "date",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PanelFrom",
                schema: "time_control",
                table: "notification_dispatches");

            migrationBuilder.DropColumn(
                name: "PanelTo",
                schema: "time_control",
                table: "notification_dispatches");
        }
    }
}
