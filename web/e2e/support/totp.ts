import { createHmac } from "node:crypto";

/**
 * RFC 6238 TOTP as configured in the local Keycloak realm: HMAC-SHA1, 6 digits, 30 s period.
 * Keycloak uses the stored secret's raw UTF-8 bytes as the HMAC key (not Base32-decoded).
 */
export const TOTP_PERIOD_S = 30;

export function totpAt(secret: string, unixSeconds: number): string {
  const counter = Math.floor(unixSeconds / TOTP_PERIOD_S);
  const msg = Buffer.alloc(8);
  msg.writeBigUInt64BE(BigInt(counter));
  const digest = createHmac("sha1", Buffer.from(secret, "utf8")).update(msg).digest();
  const offset = digest[digest.length - 1]! & 0x0f;
  const code = (digest.readUInt32BE(offset) & 0x7fffffff) % 1_000_000;
  return code.toString().padStart(6, "0");
}

/**
 * Keycloak rejects a code that was already used in the same window, and its brute-force protection locks the user after rapid
 * failures. A previous run (or another login) may have used the current window, so wait for the start of a fresh one.
 * Returns the code to submit; it is valid for at least ~25 s after this resolves.
 */
export async function freshTotp(secret: string): Promise<string> {
  const now = Date.now() / 1000;
  const waitS = TOTP_PERIOD_S - (now % TOTP_PERIOD_S) + 1;
  await new Promise((r) => setTimeout(r, waitS * 1000));
  return totpAt(secret, Date.now() / 1000);
}
