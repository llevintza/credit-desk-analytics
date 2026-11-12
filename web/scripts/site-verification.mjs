// Google Search Console ownership file (#683, #650 §6.2). Usage:
//   node scripts/site-verification.mjs [publicDir] [outDir]     (defaults: public dist/web/browser)
//
// The input is the file Search Console offers, dropped into web/public/ as-is: google<token>.html, whose one line
// reads "google-site-verification: google<token>.html". Angular copies public/ to the site root, so Pages serves it
// at /credit-desk-analytics/google<token>.html and the Render image at /google<token>.html. The token is a
// per-property ownership token from Leo's Search Console, not a credential; it is public once served. No file in
// public/ means no verification file is published, and nothing else changes.
//
// `npm run build` runs this after `ng build` and fails when the build output doesn't match the input: a malformed
// verification file, one missing from the output or changed on the way, or one in the output that public/ doesn't
// have. Removing the file un-verifies the property, so docs/deployment-setup.md says it must stay.
import { existsSync, readFileSync, readdirSync } from "node:fs";
import { join } from "node:path";
import { pathToFileURL } from "node:url";

// Google's file name: "google" + the token (lowercase hex today; any letters and digits are accepted) + ".html".
export const VERIFICATION_NAME = /^google[0-9a-z]+\.html$/;

/** The verification files at the top level of dir (none when dir doesn't exist), sorted. */
export function verificationFiles(dir) {
  if (!existsSync(dir)) return [];
  return readdirSync(dir, { withFileTypes: true })
    .filter((e) => e.isFile() && VERIFICATION_NAME.test(e.name))
    .map((e) => e.name)
    .sort();
}

/** The one line Google expects in the file, for its name. */
export const expectedContent = (name) => `google-site-verification: ${name}`;

/** Findings (empty = pass) for the input in publicDir against the build output in outDir. */
export function checkVerification(publicDir, outDir) {
  const findings = [];
  const inputs = verificationFiles(publicDir);
  for (const name of inputs) {
    const content = readFileSync(join(publicDir, name), "utf8").trim();
    if (content !== expectedContent(name)) {
      findings.push(`${name}: expected the single line "${expectedContent(name)}" as Search Console offers it`);
    }
    const built = join(outDir, name);
    if (!existsSync(built)) findings.push(`${name}: in public/ but missing from the build output`);
    else if (readFileSync(built, "utf8") !== readFileSync(join(publicDir, name), "utf8")) {
      findings.push(`${name}: the build output differs from public/`);
    }
  }
  for (const name of verificationFiles(outDir)) {
    if (!inputs.includes(name)) findings.push(`${name}: in the build output but not in public/`);
  }
  return findings;
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? "").href) {
  const [publicDir = "public", outDir = "dist/web/browser"] = process.argv.slice(2);
  const findings = checkVerification(publicDir, outDir);
  if (findings.length > 0) {
    for (const f of findings) console.error(`site-verification: ${f}`);
    process.exit(1);
  }
  const names = verificationFiles(outDir);
  console.log(
    names.length === 0
      ? "site-verification: no Search Console file (none in public/), nothing published"
      : `site-verification: publishing ${names.join(", ")}`,
  );
}
