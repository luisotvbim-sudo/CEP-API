using CepApi.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace CepApi.Infrastructure.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261210213000_AddDecember2026BhHoliday")]
public sealed class AddDecember2026BhHoliday : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            INSERT INTO time_control.holidays ("Id", "Date", "Name", "Type", "CountsAsHoliday", "Version")
            VALUES ('00000000-0000-4000-8000-000000000047', DATE '2026-12-08',
                    'Imaculada Conceição', 'municipal', TRUE,
                    '00000000-0000-4001-8000-000000000047');
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DELETE FROM time_control.holidays WHERE "Id" = '00000000-0000-4000-8000-000000000047';
            """);
    }
}
