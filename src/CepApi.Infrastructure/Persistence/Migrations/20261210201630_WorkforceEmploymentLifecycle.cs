using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace CepApi.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class WorkforceEmploymentLifecycle : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_workforce_people_MondayIdentityId",
                table: "workforce_people");

            migrationBuilder.DropIndex(
                name: "IX_workforce_people_VrMaisIdentityId",
                table: "workforce_people");

            migrationBuilder.AlterColumn<Guid>(
                name: "VrMaisIdentityId",
                table: "workforce_people",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "EmploymentType",
                table: "workforce_people",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "Clt");

            migrationBuilder.AddColumn<bool>(
                name: "IsActive",
                table: "workforce_people",
                type: "boolean",
                nullable: false,
                defaultValue: true);

            migrationBuilder.Sql("UPDATE workforce_people SET \"EmploymentType\" = 'Clt', \"IsActive\" = true");

            migrationBuilder.CreateIndex(
                name: "IX_workforce_people_MondayIdentityId",
                table: "workforce_people",
                column: "MondayIdentityId",
                unique: true,
                filter: "\"IsActive\" = true");

            migrationBuilder.CreateIndex(
                name: "IX_workforce_people_VrMaisIdentityId",
                table: "workforce_people",
                column: "VrMaisIdentityId",
                unique: true,
                filter: "\"IsActive\" = true AND \"VrMaisIdentityId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_workforce_people_MondayIdentityId",
                table: "workforce_people");

            migrationBuilder.DropIndex(
                name: "IX_workforce_people_VrMaisIdentityId",
                table: "workforce_people");

            migrationBuilder.DropColumn(
                name: "EmploymentType",
                table: "workforce_people");

            migrationBuilder.DropColumn(
                name: "IsActive",
                table: "workforce_people");

            migrationBuilder.AlterColumn<Guid>(
                name: "VrMaisIdentityId",
                table: "workforce_people",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_workforce_people_MondayIdentityId",
                table: "workforce_people",
                column: "MondayIdentityId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_workforce_people_VrMaisIdentityId",
                table: "workforce_people",
                column: "VrMaisIdentityId",
                unique: true);
        }
    }
}
