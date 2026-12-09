-- 0018 payment webhook inbox claims. Executed as invoiceos_owner.
-- Before: the inbox row was inserted in its own transaction and the subscription was updated in another, so a failure in between left
-- an unprocessed row that made every provider retry look like a DUPLICATE: the event was never applied. Now a delivery claims the row
-- for a short time; an unprocessed row whose claim has expired is claimed again by the next delivery, and the subscription update and the
-- processed mark commit together.
ALTER TABLE app.payment_webhook_events ADD COLUMN claimed_until timestamptz;
UPDATE app.payment_webhook_events SET claimed_until = received_at WHERE processed_at IS NULL;
