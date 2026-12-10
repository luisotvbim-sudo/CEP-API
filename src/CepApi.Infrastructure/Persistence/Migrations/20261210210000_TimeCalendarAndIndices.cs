using System;
using Microsoft.EntityFrameworkCore.Migrations;
using System.Globalization;
using System.Text.Json;

#nullable disable

namespace CepApi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class TimeCalendarAndIndices : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "LimiteIndice",
                schema: "time_control",
                table: "app_settings",
                type: "numeric(7,3)",
                precision: 7,
                scale: 3,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<int>(
                name: "PjDailyHours",
                schema: "time_control",
                table: "app_settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "PjDailyLimitMinutes",
                schema: "time_control",
                table: "app_settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "PjWeeklyHours",
                schema: "time_control",
                table: "app_settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "PjWeeklyLimitMinutes",
                schema: "time_control",
                table: "app_settings",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "holidays",
                schema: "time_control",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Date = table.Column<DateOnly>(type: "date", nullable: false),
                    Name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Type = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    CountsAsHoliday = table.Column<bool>(type: "boolean", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_holidays", x => x.Id);
                    table.CheckConstraint("ck_holiday_type", "\"Type\" IN ('nacional', 'municipal', 'facultativo')");
                });

            migrationBuilder.UpdateData(
                schema: "time_control",
                table: "app_settings",
                keyColumn: "Id",
                keyValue: 1,
                columns: new[] { "LimiteIndice", "PjDailyHours", "PjDailyLimitMinutes", "PjWeeklyHours", "PjWeeklyLimitMinutes" },
                values: new object[] { 7m, 8, 60, 40, 300 });

            migrationBuilder.AddCheckConstraint(
                name: "ck_pj_limits",
                schema: "time_control",
                table: "app_settings",
                sql: "\"PjDailyHours\" > 0 AND \"PjDailyLimitMinutes\" >= 0 AND \"PjWeeklyHours\" > 0 AND \"PjWeeklyLimitMinutes\" >= 0 AND \"LimiteIndice\" >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_holidays_Date",
                schema: "time_control",
                table: "holidays",
                column: "Date",
                unique: true);

            using var stream = typeof(TimeCalendarAndIndices).Assembly.GetManifestResourceStream(
                "CepApi.Infrastructure.data.feriados-bh.json")
                ?? throw new InvalidOperationException("Embedded BH holiday seed is missing.");
            using var document = JsonDocument.Parse(stream);
            var index = 0;
            foreach (var item in document.RootElement.GetProperty("feriados").EnumerateArray())
            {
                index++;
                var type = item.GetProperty("tipo").GetString()!;
                migrationBuilder.InsertData(schema: "time_control", table: "holidays",
                    columns: new[] { "Id", "Date", "Name", "Type", "CountsAsHoliday", "Version" },
                    values: new object[]
                    {
                        Guid.Parse($"00000000-0000-4000-8000-{index:D12}"),
                        DateOnly.ParseExact(item.GetProperty("data").GetString()!, "yyyy-MM-dd", CultureInfo.InvariantCulture),
                        item.GetProperty("nome").GetString()!, type, type != "facultativo",
                        Guid.Parse($"00000000-0000-4001-8000-{index:D12}")
                    });
            }
            migrationBuilder.Sql("""
                DO $grant$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'cep_api_runtime') THEN
                        GRANT SELECT, INSERT, UPDATE, DELETE ON time_control.holidays TO cep_api_runtime;
                    END IF;
                END $grant$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "holidays",
                schema: "time_control");

            migrationBuilder.DropCheckConstraint(
                name: "ck_pj_limits",
                schema: "time_control",
                table: "app_settings");

            migrationBuilder.DropColumn(
                name: "LimiteIndice",
                schema: "time_control",
                table: "app_settings");

            migrationBuilder.DropColumn(
                name: "PjDailyHours",
                schema: "time_control",
                table: "app_settings");

            migrationBuilder.DropColumn(
                name: "PjDailyLimitMinutes",
                schema: "time_control",
                table: "app_settings");

            migrationBuilder.DropColumn(
                name: "PjWeeklyHours",
                schema: "time_control",
                table: "app_settings");

            migrationBuilder.DropColumn(
                name: "PjWeeklyLimitMinutes",
                schema: "time_control",
                table: "app_settings");
        }
    }
}
