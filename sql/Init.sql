-- Initialize an empty PostgreSQL database for OS only.
CREATE TABLE orders
(
    id                     UUID PRIMARY KEY,
    customer_id            UUID NOT NULL,
    vehicle_id             UUID NOT NULL,
    status                 VARCHAR(50) NOT NULL,
    reservation_confirmed  BOOLEAN NOT NULL,
    quote_version          INT NOT NULL CHECK (quote_version >= 0),
    lock_operation_id      UUID,
    approved_quote_version INT CHECK (approved_quote_version > 0 AND approved_quote_version = quote_version)
);

CREATE INDEX ix_orders_vehicle ON orders (vehicle_id);

CREATE TABLE order_services
(
    order_id   UUID NOT NULL REFERENCES orders (id),
    service_id UUID NOT NULL,
    quantity   INT NOT NULL CHECK (quantity > 0),
    PRIMARY KEY (order_id, service_id)
);

CREATE TABLE order_materials
(
    order_id    UUID NOT NULL REFERENCES orders (id),
    material_id UUID NOT NULL,
    quantity    INT NOT NULL CHECK (quantity > 0),
    PRIMARY KEY (order_id, material_id)
);

-- Trace the order by UUID even when its operational record no longer exists.
CREATE TABLE order_status_history
(
    id              UUID PRIMARY KEY,
    order_id        UUID NOT NULL,
    sequence        INT NOT NULL CHECK (sequence > 0),
    previous_status VARCHAR(50),
    new_status      VARCHAR(50) NOT NULL,
    occurred_at     TIMESTAMPTZ NOT NULL,
    reason          VARCHAR(30) NOT NULL,
    charge_id       UUID,
    quote_version   INT CHECK (quote_version > 0),
    operation_id    UUID,
    message_id      UUID,
    UNIQUE (order_id, sequence)
);

-- Dates and duration are derived from operational transitions.
CREATE VIEW order_timeline AS
SELECT
    order_id,
    opened_at,
    repair_completed_at,
    repair_completed_at - opened_at AS duration
FROM (
    SELECT
        order_id,
        MIN(occurred_at) FILTER (WHERE sequence = 1 AND new_status = 'Received') AS opened_at,
        MIN(occurred_at) FILTER (WHERE reason = 'ServiceCompleted') AS repair_completed_at
    FROM order_status_history
    GROUP BY order_id
) AS dates;

-- A technical request is retained until its reservation outcome is known.
CREATE TABLE order_reservation_operations
(
    order_id UUID PRIMARY KEY REFERENCES orders (id),
    payload JSONB NOT NULL
);

-- Business changes store outgoing messages in the same transaction.
CREATE TABLE order_outbox
(
    message_id   UUID PRIMARY KEY,
    order_id     UUID NOT NULL REFERENCES orders (id),
    message_type VARCHAR(30) NOT NULL,
    created_at   TIMESTAMPTZ NOT NULL,
    trace_parent VARCHAR(55) NOT NULL CHECK (
        trace_parent ~ '^00-[0-9a-f]{32}-[0-9a-f]{16}-[0-9a-f]{2}$'
        AND substring(trace_parent from 4 for 32) <> repeat('0', 32)
        AND substring(trace_parent from 37 for 16) <> repeat('0', 16)),
    payload      JSONB NOT NULL,
    status       TEXT NOT NULL DEFAULT 'PENDING' CHECK (status IN ('PENDING', 'PUBLISHED', 'FAILED')),
    attempt_count INT NOT NULL DEFAULT 0 CHECK (attempt_count BETWEEN 0 AND 5),
    next_attempt_at TIMESTAMPTZ NOT NULL DEFAULT CURRENT_TIMESTAMP,
    published_at TIMESTAMPTZ,
    last_error   TEXT,
    CHECK ((status = 'PUBLISHED') = (published_at IS NOT NULL))
);

CREATE INDEX ix_order_outbox_pending ON order_outbox (next_attempt_at, created_at, message_id)
    WHERE status = 'PENDING';

-- Incoming business IDs remain available for deduplication after delivery.
CREATE TABLE order_processed_messages (
    message_id   UUID PRIMARY KEY,
    order_id     UUID NOT NULL,
    processed_at TIMESTAMPTZ NOT NULL
);
