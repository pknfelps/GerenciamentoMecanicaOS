-- Read-only reference. Bind @OrderId as a UUID with Npgsql/Dapper.
SELECT id AS "OrderId", status AS "Status" FROM orders WHERE id = @OrderId;

-- Completed intervals, by occurrence. A reopened diagnosis is a new interval.
WITH timeline AS (
    SELECT sequence, previous_status, new_status, occurred_at, reason,
        LAG(sequence) OVER w AS previous_sequence,
        LAG(new_status) OVER w AS previous_state,
        LAG(occurred_at) OVER w AS previous_at,
        MIN(occurred_at) FILTER (WHERE sequence = 1 AND new_status = 'Received' AND reason = 'OrderCreated') OVER () AS opened_at
    FROM order_status_history WHERE order_id = @OrderId
    WINDOW w AS (ORDER BY sequence)
), intervals AS (
    SELECT *, CASE
        WHEN previous_status = 'InDiagnosis' AND new_status = 'WaitingForQuote' AND reason = 'DiagnosisCompleted' THEN 'diagnosis'
        WHEN previous_status = 'InExecution' AND new_status = 'WaitingForPayment' AND reason = 'ServiceCompleted' THEN 'execution'
        WHEN previous_status = 'WaitingForDelivery' AND new_status = 'Delivered' AND reason = 'VehicleDelivered' THEN 'delivery_wait'
    END AS stage
    FROM timeline
    WHERE sequence = previous_sequence + 1 AND previous_status = previous_state
        AND opened_at <= previous_at AND previous_at <= occurred_at
)
SELECT stage AS "Stage", EXTRACT(EPOCH FROM occurred_at - previous_at)::double precision AS "Seconds"
FROM intervals WHERE stage IS NOT NULL
UNION ALL
SELECT 'service', EXTRACT(EPOCH FROM occurred_at - opened_at)::double precision
FROM intervals WHERE stage = 'execution';

-- Current stock of orders, unlike the transition counter which counts entries.
SELECT status AS "Status", COUNT(*) AS "Orders" FROM orders GROUP BY status ORDER BY status;
