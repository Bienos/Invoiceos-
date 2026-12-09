-- The payment webhook inbox was readable and writable from every tenant session (policy USING (true), 0007).
-- Rows carry only provider/event ids, a payload hash and the resolved tenant, but one tenant must still not see
-- another tenant's billing events. Webhook claims run in the system context (no app.tenant_id); applying an event
-- runs in the event's own tenant context. Both remain allowed; any other tenant sees nothing.
DROP POLICY webhook_inbox ON app.payment_webhook_events;
CREATE POLICY webhook_inbox ON app.payment_webhook_events
  USING (app.tenant_id() IS NULL OR tenant_id = app.tenant_id())
  WITH CHECK (app.tenant_id() IS NULL OR tenant_id = app.tenant_id());
ALTER TABLE app.payment_webhook_events FORCE ROW LEVEL SECURITY;
