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
    UNIQUE (order_id, sequence)
);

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
    payload      JSONB NOT NULL
);
