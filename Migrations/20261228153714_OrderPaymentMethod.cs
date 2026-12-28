using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Papey.Migrations
{
    /// <inheritdoc />
    public partial class OrderPaymentMethod : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "PaymentMethod",
                table: "Orders",
                type: "character varying(30)",
                maxLength: 30,
                nullable: true);

            migrationBuilder.Sql("""
                UPDATE "Orders"
                SET "PaymentMethod" = CASE
                    WHEN "PaymentRefId" = 'FREE' THEN 'free'
                    WHEN "PaymentAuthority" LIKE 'test:pec:%' THEN 'parsian'
                    WHEN "PaymentAuthority" LIKE 'test:PT-%' THEN 'digipay'
                    WHEN "PaymentAuthority" IS NOT NULL THEN 'zarinpal'
                    ELSE NULL
                END
                WHERE "PaymentMethod" IS NULL
                  AND ("PaymentRefId" = 'FREE' OR "PaymentAuthority" IS NOT NULL);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "PaymentMethod",
                table: "Orders");
        }
    }
}
