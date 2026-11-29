using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace HookRelay.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class RetentionAndTransitions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_Events_CreatedAt",
                table: "Events",
                column: "CreatedAt");

            migrationBuilder.Sql("""
                CREATE FUNCTION hookrelay_check_delivery_transition() RETURNS trigger LANGUAGE plpgsql AS $$
                BEGIN
                    IF OLD."Status" = NEW."Status" THEN
                        RETURN NEW;
                    END IF;
                    IF (OLD."Status" = 'Pending' AND NEW."Status" IN ('Processing', 'Cancelled'))
                        OR (OLD."Status" = 'Processing' AND NEW."Status" IN ('Delivered', 'RetryScheduled', 'DeadLettered', 'Cancelled'))
                        OR (OLD."Status" = 'RetryScheduled' AND NEW."Status" IN ('Processing', 'DeadLettered', 'Cancelled'))
                        OR (OLD."Status" = 'DeadLettered' AND NEW."Status" = 'Pending') THEN
                        RETURN NEW;
                    END IF;
                    RAISE EXCEPTION 'invalid delivery status transition' USING ERRCODE = '23514', CONSTRAINT = 'CK_Delivery_Transition';
                END;
                $$;
                CREATE TRIGGER "CK_Delivery_Transition" BEFORE UPDATE OF "Status" ON "Deliveries"
                    FOR EACH ROW EXECUTE FUNCTION hookrelay_check_delivery_transition();
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TRIGGER "CK_Delivery_Transition" ON "Deliveries";
                DROP FUNCTION hookrelay_check_delivery_transition();
                """);

            migrationBuilder.DropIndex(
                name: "IX_Events_CreatedAt",
                table: "Events");
        }
    }
}
