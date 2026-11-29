WITH events AS (
    SELECT "Id", "CreatedAt", "DeliveryCount"
    FROM "Events"
    WHERE "ApplicationId" = :'app_id'::uuid
      AND "Payload" ->> 'benchmarkRun' = :'run_id'
),
deliveries AS (
    SELECT d.* FROM "Deliveries" d JOIN events e ON e."Id" = d."EventId"
)
SELECT json_build_object(
    'persistedEvents', (SELECT count(*) FROM events),
    'expectedDeliveries', (SELECT coalesce(sum("DeliveryCount"), 0) FROM events),
    'persistedDeliveries', (SELECT count(*) FROM deliveries),
    'pending', (SELECT count(*) FROM deliveries WHERE "Status" IN ('Pending', 'Processing', 'RetryScheduled')),
    'delivered', (SELECT count(*) FROM deliveries WHERE "Status" = 'Delivered'),
    'deadLettered', (SELECT count(*) FROM deliveries WHERE "Status" = 'DeadLettered'),
    'cancelled', (SELECT count(*) FROM deliveries WHERE "Status" = 'Cancelled'),
    'firstAcceptedAt', (SELECT min("CreatedAt") FROM events),
    'lastAcceptedAt', (SELECT max("CreatedAt") FROM events),
    'firstFinishedAt', (SELECT min("UpdatedAt") FROM deliveries WHERE "Status" IN ('Delivered', 'DeadLettered', 'Cancelled')),
    'lastFinishedAt', (SELECT max("UpdatedAt") FROM deliveries WHERE "Status" IN ('Delivered', 'DeadLettered', 'Cancelled')),
    'acceptedToFinishedSeconds', (SELECT extract(epoch FROM (max("UpdatedAt") - (SELECT min("CreatedAt") FROM events))) FROM deliveries WHERE "Status" IN ('Delivered', 'DeadLettered', 'Cancelled')),
    'deliveryFinishWindowSeconds', (SELECT extract(epoch FROM (max("UpdatedAt") - min("UpdatedAt"))) FROM deliveries WHERE "Status" IN ('Delivered', 'DeadLettered', 'Cancelled'))
);
