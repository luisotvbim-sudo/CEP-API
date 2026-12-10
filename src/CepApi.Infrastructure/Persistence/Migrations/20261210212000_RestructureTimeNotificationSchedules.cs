using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace CepApi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RestructureTimeNotificationSchedules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_notification_schedules_LocalTime",
                schema: "time_control",
                table: "notification_schedules");

            migrationBuilder.Sql("UPDATE time_control.notification_schedules SET \"IsEnabled\" = FALSE, \"IsDeleted\" = TRUE WHERE \"Id\" = '03321a5f-3dd2-4eb8-86ec-c9e154f3f012' AND \"Version\" = '03321a5f-3dd2-4eb8-86ec-c9e154f3f012'");
            migrationBuilder.Sql("UPDATE time_control.notification_schedules SET \"Message\" = 'Aviso CLT do dia anterior' WHERE \"Id\" = '03321a5f-3dd2-4eb8-86ec-c9e154f3f011' AND \"Version\" = '03321a5f-3dd2-4eb8-86ec-c9e154f3f011'");
            migrationBuilder.Sql("UPDATE time_control.notification_schedules SET \"Message\" = 'Aviso CLT de hoje' WHERE \"Id\" = '03321a5f-3dd2-4eb8-86ec-c9e154f3f013' AND \"Version\" = '03321a5f-3dd2-4eb8-86ec-c9e154f3f013'");

            migrationBuilder.InsertData(
                schema: "time_control",
                table: "notification_schedules",
                columns: new[] { "Id", "IsDeleted", "IsEnabled", "Kind", "LocalTime", "Message", "Version" },
                values: new object[,]
                {
                    { new Guid("03321a5f-3dd2-4eb8-86ec-c9e154f3f014"), false, true, "PjPreviousWeek", new TimeOnly(10, 0, 0), "Aviso PJ da semana anterior", new Guid("03321a5f-3dd2-4eb8-86ec-c9e154f3f014") },
                    { new Guid("03321a5f-3dd2-4eb8-86ec-c9e154f3f015"), false, true, "PjWeekProgress", new TimeOnly(17, 0, 0), "Aviso PJ da semana atual", new Guid("03321a5f-3dd2-4eb8-86ec-c9e154f3f015") }
                });

            migrationBuilder.CreateIndex(
                name: "IX_notification_schedules_LocalTime_Kind",
                schema: "time_control",
                table: "notification_schedules",
                columns: new[] { "LocalTime", "Kind" },
                unique: true,
                filter: "NOT \"IsDeleted\"");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_notification_schedules_LocalTime_Kind",
                schema: "time_control",
                table: "notification_schedules");

            migrationBuilder.DeleteData(
                schema: "time_control",
                table: "notification_schedules",
                keyColumn: "Id",
                keyValue: new Guid("03321a5f-3dd2-4eb8-86ec-c9e154f3f014"));

            migrationBuilder.DeleteData(
                schema: "time_control",
                table: "notification_schedules",
                keyColumn: "Id",
                keyValue: new Guid("03321a5f-3dd2-4eb8-86ec-c9e154f3f015"));

            migrationBuilder.Sql("UPDATE time_control.notification_schedules SET \"IsEnabled\" = TRUE, \"IsDeleted\" = FALSE WHERE \"Id\" = '03321a5f-3dd2-4eb8-86ec-c9e154f3f012' AND \"Version\" = '03321a5f-3dd2-4eb8-86ec-c9e154f3f012'");

            migrationBuilder.CreateIndex(
                name: "IX_notification_schedules_LocalTime",
                schema: "time_control",
                table: "notification_schedules",
                column: "LocalTime",
                unique: true,
                filter: "NOT \"IsDeleted\"");
        }
    }
}
