-- Re-encryption of objects after a tenant data-key rotation, and destruction of retired data keys (threat model "crypto-shredding",
-- privacy R-3 inside an active office, runbook §5.2).
--
-- After app.rotate_tenant_key the previous key is DECRYPT_ONLY and objects written under it still point at it. The worker:
--   1. lists objects whose key is DECRYPT_ONLY (app.objects_to_reencrypt; erased export objects have no blob and are skipped),
--   2. decrypts the blob, checks the recorded SHA-256 and size, encrypts it under the tenant's ACTIVE key into a NEW blob
--      (blobs are write-once), decrypts that blob again and checks the hash once more,
--   3. swaps storage_key and key_id with app.record_object_reencryption (compare-and-swap on the old pair and on the new key still
--      being ACTIVE), then deletes the old blob. A crash before the swap leaves only an orphan new blob; after it, only an orphan
--      old blob encrypted under the retired key, which becomes unreadable when that key is destroyed.
-- The plaintext, its hash, the object id (and so the encryption binding) and every other column stay unchanged: the immutability
-- trigger allows exactly these two columns to change, only to the owner role inside app.record_object_reencryption.
--
-- Key destruction (app.destroy_tenant_key) is disabled until Platform:TenantKeyDestructionGraceDays is configured (no default: how
-- long a retired key must stay usable, for example for restores from backups that still reference it, is an operator decision).
-- A DECRYPT_ONLY key retired for at least that many days and referenced by no object that still has a blob becomes DESTROYED and
-- its wrapped key bytes are cleared. Irreversible by design: database backups taken earlier still hold the wrapped key until they
-- expire.

CREATE FUNCTION app.reencrypting_object(p_tenant uuid, p_company uuid, p_id uuid) RETURNS boolean LANGUAGE sql STABLE
AS $$ SELECT current_user = 'invoiceos_owner' AND p_id IS NOT NULL
             AND coalesce(current_setting('app.reencrypting_object', true), '') = p_tenant::text || '|' || p_company::text || '|' || p_id::text $$;

CREATE OR REPLACE FUNCTION app.objects_immutable() RETURNS trigger LANGUAGE plpgsql
AS $$
BEGIN
  IF TG_OP = 'DELETE' THEN
    IF app.erasing_tenant(OLD.tenant_id) THEN RETURN OLD; END IF;
    RAISE EXCEPTION 'objects are immutable; deletion only via retention procedure' USING ERRCODE = 'insufficient_privilege';
  END IF;
  IF app.reencrypting_object(OLD.tenant_id, OLD.company_id, OLD.id) THEN
    IF (to_jsonb(NEW) - 'storage_key' - 'key_id') IS DISTINCT FROM (to_jsonb(OLD) - 'storage_key' - 'key_id') THEN
      RAISE EXCEPTION 'object re-encryption may change only storage_key and key_id' USING ERRCODE = 'insufficient_privilege';
    END IF;
    RETURN NEW;
  END IF;
  IF (to_jsonb(NEW) - 'legal_hold' - 'retention_until') IS DISTINCT FROM (to_jsonb(OLD) - 'legal_hold' - 'retention_until') THEN
    RAISE EXCEPTION 'objects are immutable' USING ERRCODE = 'insufficient_privilege';
  END IF;
  RETURN NEW;
END $$;

CREATE POLICY objects_reencrypt ON app.objects FOR UPDATE TO invoiceos_owner
  USING (app.reencrypting_object(tenant_id, company_id, id)) WITH CHECK (app.reencrypting_object(tenant_id, company_id, id));

-- Objects still under a retired key, oldest key first (p_only_tenant: one office, NULL: all). Offices with an approved erasure are skipped (they are about to be deleted).
CREATE FUNCTION app.objects_to_reencrypt(p_only_tenant uuid, p_limit integer)
RETURNS TABLE (tenant_id uuid, company_id uuid, id uuid, storage_key text, key_id uuid)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT o.tenant_id, o.company_id, o.id, o.storage_key, o.key_id
  FROM app.objects o
  JOIN app.tenant_keys k ON k.tenant_id = o.tenant_id AND k.key_id = o.key_id
  WHERE k.status = 'DECRYPT_ONLY' AND (p_only_tenant IS NULL OR o.tenant_id = p_only_tenant)
    AND NOT EXISTS (SELECT 1 FROM app.object_erasures x WHERE x.tenant_id = o.tenant_id AND x.company_id = o.company_id AND x.object_id = o.id)
    AND NOT EXISTS (SELECT 1 FROM app.tenant_erasures e WHERE e.tenant_id = o.tenant_id AND e.status IN ('APPROVED', 'BLOCKED_LEGAL_HOLD'))
  ORDER BY k.rotated_at, o.tenant_id, o.company_id, o.id
  LIMIT least(greatest(p_limit, 1), 1000)
$$;

-- Swaps the object onto its re-encrypted blob. Returns false (and changes nothing) when the object moved meanwhile or the target key
-- is no longer the tenant's ACTIVE key; the caller then deletes the blob it wrote.
CREATE FUNCTION app.record_object_reencryption(p_tenant uuid, p_company uuid, p_id uuid, p_old_storage_key text, p_old_key uuid,
  p_new_storage_key text, p_new_key uuid)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE n integer;
BEGIN
  IF p_new_storage_key IS NULL OR p_new_storage_key = p_old_storage_key
     OR left(p_new_storage_key, length(format('t/%s/c/%s/', replace(p_tenant::text, '-', ''), replace(p_company::text, '-', ''))))
        <> format('t/%s/c/%s/', replace(p_tenant::text, '-', ''), replace(p_company::text, '-', '')) THEN
    RAISE EXCEPTION 'new storage key must be a different key under the object''s tenant and company prefix' USING ERRCODE = '22023';
  END IF;
  IF NOT EXISTS (SELECT 1 FROM app.tenant_keys k WHERE k.tenant_id = p_tenant AND k.key_id = p_new_key AND k.status = 'ACTIVE')
     OR NOT EXISTS (SELECT 1 FROM app.tenant_keys k WHERE k.tenant_id = p_tenant AND k.key_id = p_old_key AND k.status = 'DECRYPT_ONLY') THEN
    RETURN false;
  END IF;
  PERFORM set_config('app.reencrypting_object', p_tenant::text || '|' || p_company::text || '|' || p_id::text, true);
  UPDATE app.objects SET storage_key = p_new_storage_key, key_id = p_new_key
   WHERE tenant_id = p_tenant AND company_id = p_company AND id = p_id AND storage_key = p_old_storage_key AND key_id = p_old_key;
  GET DIAGNOSTICS n = ROW_COUNT;
  PERFORM set_config('app.reencrypting_object', '', true);
  RETURN n = 1;
END $$;

-- Retired keys eligible for destruction: DECRYPT_ONLY for at least the grace period and referenced by no object that still has a blob.
CREATE FUNCTION app.tenant_keys_to_destroy(p_only_tenant uuid, p_grace_days integer, p_limit integer)
RETURNS TABLE (tenant_id uuid, key_id uuid)
LANGUAGE plpgsql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
BEGIN
  IF p_grace_days IS NULL OR p_grace_days < 1 THEN RAISE EXCEPTION 'key destruction grace period must be at least one day' USING ERRCODE = '22023'; END IF;
  RETURN QUERY
  SELECT k.tenant_id, k.key_id FROM app.tenant_keys k
  WHERE k.status = 'DECRYPT_ONLY' AND (p_only_tenant IS NULL OR k.tenant_id = p_only_tenant) AND k.rotated_at < now() - make_interval(days => p_grace_days)
    AND NOT EXISTS (
      SELECT 1 FROM app.objects o
      WHERE o.tenant_id = k.tenant_id AND o.key_id = k.key_id
        AND NOT EXISTS (SELECT 1 FROM app.object_erasures x WHERE x.tenant_id = o.tenant_id AND x.company_id = o.company_id AND x.object_id = o.id))
  ORDER BY k.rotated_at
  LIMIT least(greatest(p_limit, 1), 1000);
END $$;

-- Destroys one retired key of the caller's tenant context (the worker runs it in a system context for that tenant, in the same
-- transaction as the audit entry). Re-checks every condition under a row lock.
CREATE FUNCTION app.destroy_tenant_key(p_key uuid, p_grace_days integer)
RETURNS boolean LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
DECLARE v_tenant uuid := app.tenant_id(); n integer;
BEGIN
  IF v_tenant IS NULL THEN RAISE EXCEPTION 'tenant context required' USING ERRCODE = 'insufficient_privilege'; END IF;
  IF p_grace_days IS NULL OR p_grace_days < 1 THEN RAISE EXCEPTION 'key destruction grace period must be at least one day' USING ERRCODE = '22023'; END IF;
  PERFORM 1 FROM app.tenant_keys k WHERE k.tenant_id = v_tenant AND k.key_id = p_key FOR UPDATE;
  IF EXISTS (
      SELECT 1 FROM app.objects o
      WHERE o.tenant_id = v_tenant AND o.key_id = p_key
        AND NOT EXISTS (SELECT 1 FROM app.object_erasures x WHERE x.tenant_id = o.tenant_id AND x.company_id = o.company_id AND x.object_id = o.id)) THEN
    RETURN false;
  END IF;
  UPDATE app.tenant_keys SET status = 'DESTROYED', wrapped_key = '\x'::bytea
   WHERE tenant_id = v_tenant AND key_id = p_key AND status = 'DECRYPT_ONLY' AND rotated_at < now() - make_interval(days => p_grace_days);
  GET DIAGNOSTICS n = ROW_COUNT;
  RETURN n = 1;
END $$;

-- Remaining work, for the operator view and the runbook (counts only).
CREATE FUNCTION app.key_retirement_status()
RETURNS TABLE (decrypt_only_keys bigint, objects_pending bigint, destroyed_keys bigint)
LANGUAGE sql STABLE SECURITY DEFINER SET search_path = pg_catalog, app
AS $$
  SELECT (SELECT count(*) FROM app.tenant_keys WHERE status = 'DECRYPT_ONLY'),
         (SELECT count(*) FROM app.objects o JOIN app.tenant_keys k ON k.tenant_id = o.tenant_id AND k.key_id = o.key_id
           WHERE k.status = 'DECRYPT_ONLY'
             AND NOT EXISTS (SELECT 1 FROM app.object_erasures x WHERE x.tenant_id = o.tenant_id AND x.company_id = o.company_id AND x.object_id = o.id)),
         (SELECT count(*) FROM app.tenant_keys WHERE status = 'DESTROYED')
$$;

REVOKE ALL ON FUNCTION app.objects_to_reencrypt(uuid, integer), app.record_object_reencryption(uuid, uuid, uuid, text, uuid, text, uuid),
  app.tenant_keys_to_destroy(uuid, integer, integer), app.destroy_tenant_key(uuid, integer), app.key_retirement_status() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION app.objects_to_reencrypt(uuid, integer), app.record_object_reencryption(uuid, uuid, uuid, text, uuid, text, uuid),
  app.tenant_keys_to_destroy(uuid, integer, integer), app.destroy_tenant_key(uuid, integer), app.key_retirement_status() TO invoiceos_worker;
