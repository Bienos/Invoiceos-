-- 0033: activation telemetry (DROP-ONE §7 "track conversion, activation, recurring usage and support cost via minimal aggregate telemetry").
--
-- app.telemetry_daily stays aggregate-only: day + metric + count, no tenant, user, NIP, amount or free text. Until now only
-- office_created and subscription_activated were counted. Activation is now derived from the per-office milestones already stored in
-- app.onboarding_steps (a step is inserted once per office: primary key + ON CONFLICT DO NOTHING), so each office counts at most once
-- per milestone. Two milestones that are not checklist items are added: first_sync (first persisted KSeF synchronisation) and
-- first_invoice (first invoice accepted by KSeF). The onboarding checklist shows only its own steps, so the extra rows stay invisible.
-- DEMO offices are counted like any other (the counters carry no office attribute to separate them).
-- weekly_active_office is a gauge (offices with a member who signed in during the last 7 days), refreshed by the worker.

ALTER TABLE app.telemetry_daily DROP CONSTRAINT telemetry_daily_metric_check;
ALTER TABLE app.telemetry_daily ADD CONSTRAINT telemetry_daily_metric_check CHECK (metric IN (
  'office_created','trial_started','first_company','first_connection','first_import','first_sync','first_recon','first_rule_set',
  'first_invoice','subscription_activated','weekly_active_office','support_request'));

ALTER TABLE app.onboarding_steps DROP CONSTRAINT onboarding_steps_step_check;
ALTER TABLE app.onboarding_steps ADD CONSTRAINT onboarding_steps_step_check CHECK (step IN (
  'office','invite_team','company','connection','first_import','first_recon','rules','billing_series','plan','first_sync','first_invoice'));

CREATE FUNCTION app.count_telemetry(p_metric text) RETURNS void LANGUAGE sql SECURITY DEFINER SET search_path = pg_catalog, app AS $$
  INSERT INTO app.telemetry_daily (day, metric, count) VALUES (current_date, p_metric, 1)
  ON CONFLICT (day, metric) DO UPDATE SET count = app.telemetry_daily.count + 1;
$$;
REVOKE ALL ON FUNCTION app.count_telemetry(text) FROM PUBLIC;

-- Fires only for rows actually inserted, i.e. the first time an office reaches the step.
CREATE FUNCTION app.onboarding_step_telemetry() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app AS $$
DECLARE v_metric text := CASE NEW.step
    WHEN 'company' THEN 'first_company' WHEN 'connection' THEN 'first_connection' WHEN 'first_import' THEN 'first_import'
    WHEN 'first_sync' THEN 'first_sync' WHEN 'first_recon' THEN 'first_recon' WHEN 'rules' THEN 'first_rule_set'
    WHEN 'first_invoice' THEN 'first_invoice' ELSE NULL END;
BEGIN
  IF v_metric IS NOT NULL THEN PERFORM app.count_telemetry(v_metric); END IF;
  RETURN NULL;
END $$;
REVOKE ALL ON FUNCTION app.onboarding_step_telemetry() FROM PUBLIC;
CREATE TRIGGER onboarding_steps_telemetry AFTER INSERT ON app.onboarding_steps FOR EACH ROW EXECUTE FUNCTION app.onboarding_step_telemetry();

CREATE FUNCTION app.subscription_trial_telemetry() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app AS $$
BEGIN
  IF NEW.status = 'Trialing' THEN PERFORM app.count_telemetry('trial_started'); END IF;
  RETURN NULL;
END $$;
REVOKE ALL ON FUNCTION app.subscription_trial_telemetry() FROM PUBLIC;
CREATE TRIGGER subscriptions_trial_telemetry AFTER INSERT ON app.subscriptions FOR EACH ROW EXECUTE FUNCTION app.subscription_trial_telemetry();

-- Gauge: offices with at least one active member whose session started in the last 7 days. Idempotent per day.
CREATE FUNCTION app.record_weekly_active_offices() RETURNS bigint LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app AS $$
DECLARE v bigint;
BEGIN
  SELECT count(DISTINCT m.tenant_id) INTO v
  FROM app.user_sessions us
  JOIN app.memberships m ON m.user_id = us.user_id AND m.status = 'ACTIVE'
  WHERE us.created_at > now() - interval '7 days';
  INSERT INTO app.telemetry_daily (day, metric, count) VALUES (current_date, 'weekly_active_office', v)
  ON CONFLICT (day, metric) DO UPDATE SET count = excluded.count;
  RETURN v;
END $$;
REVOKE ALL ON FUNCTION app.record_weekly_active_offices() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.record_weekly_active_offices() TO invoiceos_worker;
