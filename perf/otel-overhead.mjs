#!/usr/bin/env node
// ADR-0037 (#696): what OpenTelemetry costs the API, measured on a local machine only.
//
//   node perf/otel-overhead.mjs startup --dll <publish>/Desk.Api.dll [--runs 7] [--otlp]
//     Starts the published API (Production, no database needed) --runs times and reports how long each start takes
//     until GET /health answers 200: min, median and max ms. With --otlp the API exports to a sink this script runs
//     on a free local port (OTEL_EXPORTER_OTLP_ENDPOINT/PROTOCOL), so telemetry is on; without it, telemetry is off.
//
//   node perf/otel-overhead.mjs sink [--port 4318]
//     An OTLP/HTTP sink: accepts every POST (the protobuf body is counted, never decoded or stored) and answers
//     GET /stats with { "/v1/traces": { requests, bytes }, ... }. Point a local API at it to measure what it would
//     export per request (bytes per signal) during a k6 run. SIGINT/SIGTERM print the totals and exit.
//
// Never point either mode at Render, Neon or a production endpoint (AGENTS.md): the sink is the only receiver.
import { spawn } from 'node:child_process';
import { createServer } from 'node:http';
import { pathToFileURL } from 'node:url';

/** min, median and max of a list of numbers (median of an even count is the mean of the middle two). */
export function summarize(samples) {
  if (samples.length === 0) throw new Error('no samples');
  const sorted = [...samples].sort((a, b) => a - b);
  const mid = Math.floor(sorted.length / 2);
  const median = sorted.length % 2 ? sorted[mid] : (sorted[mid - 1] + sorted[mid]) / 2;
  return { min: sorted[0], median, max: sorted[sorted.length - 1], n: sorted.length };
}

/** --name value pairs and bare --flags; anything else is an error. */
export function parseArgs(argv) {
  const [mode, ...rest] = argv;
  const args = { mode };
  for (let i = 0; i < rest.length; i++) {
    const key = rest[i];
    if (!key.startsWith('--')) throw new Error(`unexpected argument '${key}'`);
    const next = rest[i + 1];
    if (next === undefined || next.startsWith('--')) args[key.slice(2)] = true;
    else { args[key.slice(2)] = next; i++; }
  }
  return args;
}

/** A counting OTLP sink. Resolves once listening; `stats()` reads the totals, `close()` stops it. */
export function startSink(port = 0) {
  const totals = {};
  const server = createServer((req, res) => {
    if (req.method === 'GET' && req.url === '/stats') {
      res.writeHead(200, { 'content-type': 'application/json' });
      res.end(JSON.stringify(totals));
      return;
    }
    let bytes = 0;
    req.on('data', (chunk) => { bytes += chunk.length; });
    req.on('end', () => {
      const entry = (totals[req.url] ??= { requests: 0, bytes: 0 });
      entry.requests++;
      entry.bytes += bytes;
      // An empty protobuf Export*ServiceResponse is a valid "accepted everything".
      res.writeHead(200, { 'content-type': 'application/x-protobuf' });
      res.end();
    });
  });
  return new Promise((resolve) => server.listen(port, '0.0.0.0', () => resolve({
    port: server.address().port,
    stats: () => structuredClone(totals),
    close: () => new Promise((done) => server.close(done)),
  })));
}

async function freePort() {
  const probe = createServer();
  // Dual stack, as Kestrel binds [::]: a port free on IPv4 alone can be taken on IPv6.
  await new Promise((resolve) => probe.listen(0, '::', resolve));
  const { port } = probe.address();
  await new Promise((resolve) => probe.close(resolve));
  return port;
}

/** Starts the API once and returns the ms until /health answered 200. */
async function startOnce(dll, env, timeoutMs = 60_000) {
  const port = await freePort();
  const started = performance.now();
  const child = spawn('dotnet', [dll], {
    env: { ...process.env, ...env, ASPNETCORE_HTTP_PORTS: String(port), ASPNETCORE_ENVIRONMENT: 'Production' },
    stdio: ['ignore', 'ignore', 'pipe'],
  });
  let stderr = '';
  child.stderr.on('data', (chunk) => { stderr = (stderr + chunk).slice(-4000); });
  // Tracked from the start: an exit before the kill below must not be missed.
  const exited = new Promise((resolve) => child.once('exit', resolve));
  try {
    while (performance.now() - started < timeoutMs && child.exitCode === null) {
      try {
        const res = await fetch(`http://127.0.0.1:${port}/health`);
        if (res.status === 200) return performance.now() - started;
      } catch { /* not listening yet */ }
      await new Promise((resolve) => setTimeout(resolve, 10));
    }
    throw new Error(`/health did not answer (exit code ${child.exitCode}, ${timeoutMs} ms limit); the API's stderr ends:\n${stderr}`);
  } finally {
    child.kill('SIGTERM');
    // Graceful shutdown flushes the exporters; past 10 s the process is killed so the next run can start.
    const killer = setTimeout(() => child.kill('SIGKILL'), 10_000);
    await exited;
    clearTimeout(killer);
  }
}

async function main(argv) {
  const args = parseArgs(argv);
  if (args.mode === 'sink') {
    const sink = await startSink(Number(args.port ?? 4318));
    console.log(`OTLP sink listening on ${sink.port}; GET /stats for totals`);
    const stop = async () => { console.log(JSON.stringify(sink.stats())); await sink.close(); process.exit(0); };
    process.on('SIGINT', stop);
    process.on('SIGTERM', stop);
    return;
  }
  if (args.mode !== 'startup' || typeof args.dll !== 'string') {
    console.error('usage: otel-overhead.mjs startup --dll <Desk.Api.dll> [--runs 7] [--otlp] | sink [--port 4318]');
    process.exit(2);
  }
  const runs = Number(args.runs ?? 7);
  const sink = args.otlp ? await startSink() : null;
  const env = sink
    ? { OTEL_EXPORTER_OTLP_ENDPOINT: `http://127.0.0.1:${sink.port}`, OTEL_EXPORTER_OTLP_PROTOCOL: 'http/protobuf' }
    : { OTEL_EXPORTER_OTLP_ENDPOINT: '' };
  const samples = [];
  await startOnce(args.dll, env); // warm the disk cache; not counted
  for (let i = 0; i < runs; i++) samples.push(await startOnce(args.dll, env));
  const s = summarize(samples);
  console.log(`telemetry ${sink ? 'on' : 'off'}: start to /health 200 over ${s.n} runs: min ${s.min.toFixed(0)} ms, median ${s.median.toFixed(0)} ms, max ${s.max.toFixed(0)} ms`);
  if (sink) {
    console.log(`exported during the runs: ${JSON.stringify(sink.stats())}`);
    await sink.close();
  }
}

if (import.meta.url === pathToFileURL(process.argv[1]).href) await main(process.argv.slice(2));
