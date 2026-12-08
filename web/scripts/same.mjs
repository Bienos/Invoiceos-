// Fails when the committed generated API types differ from a fresh generation (contract drift).
import { readFileSync, rmSync } from "node:fs";
const [committed, fresh] = process.argv.slice(2);
const a = readFileSync(committed, "utf8");
const b = readFileSync(fresh, "utf8");
rmSync(fresh);
if (a !== b) {
  process.stderr.write(`${committed} is out of date with contracts/openapi.v1.json — run npm run gen:api\n`);
  process.exit(1);
}
