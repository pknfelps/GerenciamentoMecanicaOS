-- Run as the schema initializer after Init.sql.
GRANT SELECT, INSERT ON TABLE public.orders, public.order_status_history, public.order_outbox
    TO mecanica_os_app;
GRANT UPDATE (status, reservation_confirmed, quote_version, lock_operation_id, approved_quote_version)
    ON TABLE public.orders TO mecanica_os_app;
GRANT SELECT, INSERT, DELETE ON TABLE public.order_services, public.order_materials, public.order_reservation_operations
    TO mecanica_os_app;
GRANT UPDATE (payload) ON TABLE public.order_reservation_operations
    TO mecanica_os_app;
GRANT SELECT ON TABLE public.order_timeline
    TO mecanica_os_app;

GRANT UPDATE (status, attempt_count, next_attempt_at, published_at, last_error, payload)
    ON TABLE public.order_outbox TO mecanica_os_app;

GRANT SELECT, INSERT ON TABLE public.order_processed_messages TO mecanica_os_app;
