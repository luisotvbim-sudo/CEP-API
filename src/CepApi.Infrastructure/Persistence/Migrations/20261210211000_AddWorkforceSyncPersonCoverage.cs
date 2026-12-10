using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CepApi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddWorkforceSyncPersonCoverage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "workforce_sync_person_coverage",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrganizationId = table.Column<Guid>(type: "uuid", nullable: false),
                    WorkforcePersonId = table.Column<Guid>(type: "uuid", nullable: false),
                    Source = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    CoverageFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    CoverageTo = table.Column<DateOnly>(type: "date", nullable: false),
                    CompletedAt = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_workforce_sync_person_coverage", x => x.Id);
                    table.ForeignKey(
                        name: "FK_workforce_sync_person_coverage_workforce_people_WorkforcePe~",
                        column: x => x.WorkforcePersonId,
                        principalTable: "workforce_people",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_workforce_sync_person_coverage_OrganizationId_WorkforcePers~",
                table: "workforce_sync_person_coverage",
                columns: new[] { "OrganizationId", "WorkforcePersonId", "Source", "CompletedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_workforce_sync_person_coverage_WorkforcePersonId",
                table: "workforce_sync_person_coverage",
                column: "WorkforcePersonId");

            migrationBuilder.Sql("""
                DO $grant$
                BEGIN
                    IF EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'cep_api_runtime') THEN
                        GRANT SELECT, INSERT, UPDATE, DELETE ON public.workforce_sync_person_coverage TO cep_api_runtime;
                    END IF;
                END $grant$;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "workforce_sync_person_coverage");
        }
    }
}
