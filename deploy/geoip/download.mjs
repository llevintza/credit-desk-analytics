// Build-time only: the geoip stage of deploy/Dockerfile runs this to download the pinned DB-IP "IP to Country Lite"
// file (ADR-0034 §7, #658). The app never fetches it.
//
// Availability is fail-soft: a 404 (DB-IP serves only the current and the previous month), another non-2xx status, a
// network error or a timeout prints the reason, writes nothing and exits 0. The Dockerfile then builds the image
// without the file and the app records null countries. Integrity is fail-closed, but it isn't checked here: the
// Dockerfile's `sha256sum -c` against deploy/geoip/dbip-country-lite.sha256 fails the build on a mismatch.
//
// Usage: node download.mjs <url> <out-file>
import { rm, writeFile } from 'node:fs/promises';
import { pathToFileURL } from 'node:url';

export const TIMEOUT_MS = 120_000;

/**
 * Downloads `url` to `out`. Resolves true when the file was written, false when it wasn't available (reason passed
 * to `log`). Never rejects for an availability problem.
 */
export async function download(url, out, { fetchImpl = fetch, timeoutMs = TIMEOUT_MS, log = console.error } = {}) {
  let bytes;
  try {
    const res = await fetchImpl(url, { signal: AbortSignal.timeout(timeoutMs), redirect: 'follow' });
    if (!res.ok) {
      log(`GeoIP: ${url} returned HTTP ${res.status}.`);
      return false;
    }
    bytes = new Uint8Array(await res.arrayBuffer());
  } catch (err) {
    log(`GeoIP: ${url} could not be downloaded (${err?.name ?? 'Error'}: ${err?.message ?? err}).`);
    return false;
  }
  if (bytes.length === 0) {
    log(`GeoIP: ${url} returned an empty body.`);
    return false;
  }
  try {
    await writeFile(out, bytes);
  } catch (err) {
    await rm(out, { force: true });
    throw err; // a local write failure is a build problem, not DB-IP's availability
  }
  return true;
}

export async function main(argv, deps = {}) {
  const [url, out] = argv;
  if (!url || !out) {
    (deps.log ?? console.error)('usage: node download.mjs <url> <out-file>');
    return 64;
  }
  await download(url, out, deps);
  return 0;
}

if (import.meta.url === pathToFileURL(process.argv[1] ?? '').href) {
  process.exitCode = await main(process.argv.slice(2));
}
