using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace SenicBilling.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGatewayChargeRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "ChargedAmountSatang",
                table: "TenantSubscriptions",
                type: "bigint",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "GatewayChargeRecords",
                columns: table => new
                {
                    ChargeId = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Purpose = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    TenantId = table.Column<Guid>(type: "uuid", nullable: false),
                    TenantSubscriptionId = table.Column<Guid>(type: "uuid", nullable: true),
                    PaymentTransactionId = table.Column<Guid>(type: "uuid", nullable: true),
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: true),
                    AmountSatang = table.Column<long>(type: "bigint", nullable: false),
                    Currency = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ReviewReason = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    Source = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: false),
                    RecordedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolvedBy = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GatewayChargeRecords", x => x.ChargeId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GatewayChargeRecords_DocumentId",
                table: "GatewayChargeRecords",
                column: "DocumentId");

            migrationBuilder.CreateIndex(
                name: "IX_GatewayChargeRecords_Outcome_RecordedAt",
                table: "GatewayChargeRecords",
                columns: new[] { "Outcome", "RecordedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_GatewayChargeRecords_TenantSubscriptionId",
                table: "GatewayChargeRecords",
                column: "TenantSubscriptionId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GatewayChargeRecords");

            migrationBuilder.DropColumn(
                name: "ChargedAmountSatang",
                table: "TenantSubscriptions");
        }
    }
}
