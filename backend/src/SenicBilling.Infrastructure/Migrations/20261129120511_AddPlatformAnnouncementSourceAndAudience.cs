using System;
using System.Collections.Generic;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SenicBilling.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPlatformAnnouncementSourceAndAudience : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<List<string>>(
                name: "AudiencePlanCodes",
                table: "PlatformAnnouncements",
                type: "text[]",
                nullable: false,
                defaultValueSql: "'{}'");

            migrationBuilder.AddColumn<List<Guid>>(
                name: "AudienceTenantIds",
                table: "PlatformAnnouncements",
                type: "uuid[]",
                nullable: false,
                defaultValueSql: "'{}'");

            migrationBuilder.AddColumn<long>(
                name: "PlatformVersion",
                table: "PlatformAnnouncements",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Source",
                table: "PlatformAnnouncements",
                type: "character varying(20)",
                maxLength: 20,
                nullable: false,
                defaultValue: "Local");

            migrationBuilder.CreateIndex(
                name: "IX_PlatformAnnouncements_Source_StartsAt",
                table: "PlatformAnnouncements",
                columns: new[] { "Source", "StartsAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PlatformAnnouncements_Source_StartsAt",
                table: "PlatformAnnouncements");

            migrationBuilder.DropColumn(
                name: "AudiencePlanCodes",
                table: "PlatformAnnouncements");

            migrationBuilder.DropColumn(
                name: "AudienceTenantIds",
                table: "PlatformAnnouncements");

            migrationBuilder.DropColumn(
                name: "PlatformVersion",
                table: "PlatformAnnouncements");

            migrationBuilder.DropColumn(
                name: "Source",
                table: "PlatformAnnouncements");
        }
    }
}
