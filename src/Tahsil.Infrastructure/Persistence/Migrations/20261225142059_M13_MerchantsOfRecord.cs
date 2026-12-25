using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Tahsil.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class M13_MerchantsOfRecord : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "ix_provider_customers_connection_id_reference",
                schema: "tahsil",
                table: "provider_customers");

            migrationBuilder.DropCheckConstraint(
                name: "ck_payments_amount",
                schema: "tahsil",
                table: "payments");

            migrationBuilder.DropIndex(
                name: "ix_invoices_subscription_id_billing_reason_period_start",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.AddColumn<Guid>(
                name: "managed_by_connection_id",
                schema: "tahsil",
                table: "subscriptions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "is_shared",
                schema: "tahsil",
                table: "provider_customers",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<Guid>(
                name: "connection_id",
                schema: "tahsil",
                table: "invoices",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "issued_by",
                schema: "tahsil",
                table: "invoices",
                type: "character varying(16)",
                maxLength: 16,
                nullable: false,
                defaultValue: "tahsil");

            migrationBuilder.AddColumn<string>(
                name: "provider_transaction_id",
                schema: "tahsil",
                table: "invoices",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "provider_version_at",
                schema: "tahsil",
                table: "invoices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "provider_subscriptions",
                schema: "tahsil",
                columns: table => new
                {
                    subscription_id = table.Column<Guid>(type: "uuid", nullable: false),
                    connection_id = table.Column<Guid>(type: "uuid", nullable: false),
                    reference = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    version_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    sync_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    last_synced_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: true),
                    change = table.Column<string>(type: "jsonb", nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_provider_subscriptions", x => x.subscription_id);
                    table.ForeignKey(
                        name: "fk_provider_subscriptions_provider_connections_connection_id",
                        column: x => x.connection_id,
                        principalSchema: "tahsil",
                        principalTable: "provider_connections",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "fk_provider_subscriptions_subscriptions_subscription_id",
                        column: x => x.subscription_id,
                        principalSchema: "tahsil",
                        principalTable: "subscriptions",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "ix_subscriptions_managed_by_connection_id",
                schema: "tahsil",
                table: "subscriptions",
                column: "managed_by_connection_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_subscriptions_managed",
                schema: "tahsil",
                table: "subscriptions",
                sql: "managed_by_connection_id IS NULL OR (next_cycle_at IS NULL AND default_payment_method_id IS NULL AND discount_id IS NULL AND status NOT IN ('incomplete', 'incomplete_expired'))");

            migrationBuilder.CreateIndex(
                name: "ix_refunds_payment_id_provider_refund_id",
                schema: "tahsil",
                table: "refunds",
                columns: new[] { "payment_id", "provider_refund_id" },
                unique: true,
                filter: "reason IN ('provider_decision', 'chargeback')");

            migrationBuilder.CreateIndex(
                name: "ix_provider_customers_connection_id_reference",
                schema: "tahsil",
                table: "provider_customers",
                columns: new[] { "connection_id", "reference" },
                unique: true,
                filter: "NOT is_shared");

            migrationBuilder.AddCheckConstraint(
                name: "ck_payments_amount",
                schema: "tahsil",
                table: "payments",
                sql: "amount > 0 OR (amount = 0 AND (purpose = 'setup' OR status = 'succeeded'))");

            migrationBuilder.CreateIndex(
                name: "ix_invoices_connection_id_provider_transaction_id",
                schema: "tahsil",
                table: "invoices",
                columns: new[] { "connection_id", "provider_transaction_id" },
                unique: true,
                filter: "issued_by = 'provider'");

            migrationBuilder.CreateIndex(
                name: "ix_invoices_legal_invoice_number",
                schema: "tahsil",
                table: "invoices",
                column: "legal_invoice_number",
                filter: "issued_by = 'provider'");

            migrationBuilder.CreateIndex(
                name: "ix_invoices_subscription_id_billing_reason_period_start",
                schema: "tahsil",
                table: "invoices",
                columns: new[] { "subscription_id", "billing_reason", "period_start" },
                unique: true,
                filter: "billing_reason IN ('subscription_create', 'subscription_cycle') AND issued_by = 'tahsil'");

            migrationBuilder.AddCheckConstraint(
                name: "ck_invoices_issued_by",
                schema: "tahsil",
                table: "invoices",
                sql: "(issued_by = 'provider') = (connection_id IS NOT NULL AND provider_transaction_id IS NOT NULL) AND (issued_by = 'tahsil' OR number IS NULL)");

            migrationBuilder.CreateIndex(
                name: "ix_provider_subscriptions_connection_id_reference",
                schema: "tahsil",
                table: "provider_subscriptions",
                columns: new[] { "connection_id", "reference" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "ix_provider_subscriptions_sync_at",
                schema: "tahsil",
                table: "provider_subscriptions",
                column: "sync_at",
                filter: "sync_at IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "fk_invoices_provider_connections_connection_id",
                schema: "tahsil",
                table: "invoices",
                column: "connection_id",
                principalSchema: "tahsil",
                principalTable: "provider_connections",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);

            migrationBuilder.AddForeignKey(
                name: "fk_subscriptions_provider_connections_managed_by_connection_id",
                schema: "tahsil",
                table: "subscriptions",
                column: "managed_by_connection_id",
                principalSchema: "tahsil",
                principalTable: "provider_connections",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_invoices_provider_connections_connection_id",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.DropForeignKey(
                name: "fk_subscriptions_provider_connections_managed_by_connection_id",
                schema: "tahsil",
                table: "subscriptions");

            migrationBuilder.DropTable(
                name: "provider_subscriptions",
                schema: "tahsil");

            migrationBuilder.DropIndex(
                name: "ix_subscriptions_managed_by_connection_id",
                schema: "tahsil",
                table: "subscriptions");

            migrationBuilder.DropCheckConstraint(
                name: "ck_subscriptions_managed",
                schema: "tahsil",
                table: "subscriptions");

            migrationBuilder.DropIndex(
                name: "ix_refunds_payment_id_provider_refund_id",
                schema: "tahsil",
                table: "refunds");

            migrationBuilder.DropIndex(
                name: "ix_provider_customers_connection_id_reference",
                schema: "tahsil",
                table: "provider_customers");

            migrationBuilder.DropCheckConstraint(
                name: "ck_payments_amount",
                schema: "tahsil",
                table: "payments");

            migrationBuilder.DropIndex(
                name: "ix_invoices_connection_id_provider_transaction_id",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.DropIndex(
                name: "ix_invoices_legal_invoice_number",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.DropIndex(
                name: "ix_invoices_subscription_id_billing_reason_period_start",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.DropCheckConstraint(
                name: "ck_invoices_issued_by",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "managed_by_connection_id",
                schema: "tahsil",
                table: "subscriptions");

            migrationBuilder.DropColumn(
                name: "is_shared",
                schema: "tahsil",
                table: "provider_customers");

            migrationBuilder.DropColumn(
                name: "connection_id",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "issued_by",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "provider_transaction_id",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "provider_version_at",
                schema: "tahsil",
                table: "invoices");

            migrationBuilder.CreateIndex(
                name: "ix_provider_customers_connection_id_reference",
                schema: "tahsil",
                table: "provider_customers",
                columns: new[] { "connection_id", "reference" },
                unique: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_payments_amount",
                schema: "tahsil",
                table: "payments",
                sql: "amount > 0 OR (purpose = 'setup' AND amount = 0)");

            migrationBuilder.CreateIndex(
                name: "ix_invoices_subscription_id_billing_reason_period_start",
                schema: "tahsil",
                table: "invoices",
                columns: new[] { "subscription_id", "billing_reason", "period_start" },
                unique: true,
                filter: "billing_reason IN ('subscription_create', 'subscription_cycle')");
        }
    }
}
