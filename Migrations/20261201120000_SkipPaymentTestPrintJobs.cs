using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Papey.Data;

namespace Papey.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261201120000_SkipPaymentTestPrintJobs")]
public sealed class SkipPaymentTestPrintJobs : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => SetTrigger(migrationBuilder, true);

    protected override void Down(MigrationBuilder migrationBuilder) => SetTrigger(migrationBuilder, false);

    private static void SetTrigger(MigrationBuilder migrationBuilder, bool skipTests) => migrationBuilder.Sql($$"""
        CREATE OR REPLACE FUNCTION papey_enqueue_paid_order_print_job() RETURNS trigger
        LANGUAGE plpgsql AS $function$
        BEGIN
            IF NEW."Status" = 1 AND NEW."PaidAt" IS NOT NULL
                AND NULLIF(NEW."PaymentRefId", '') IS NOT NULL
                {{(skipTests ? """AND NEW."OrderNumber" NOT LIKE 'PT-%'""" : "")}} THEN
                IF TG_OP = 'INSERT' OR OLD."PaidAt" IS NULL THEN
                    INSERT INTO "OrderPrintJobs" ("OrderId", "Attempts")
                    VALUES (NEW."Id", 0)
                    ON CONFLICT ("OrderId") DO NOTHING;
                END IF;
            END IF;
            RETURN NEW;
        END;
        $function$;
        """);
}
