import { test } from "node:test";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { existsSync, readdirSync, readFileSync } from "node:fs";

// #255, ADR-0032: every container image is pinned by digest exactly once, in the FROM line of a Dockerfile that
// Dependabot's `docker` ecosystem bumps (deploy/Dockerfile or deploy/ci-images/<name>/Dockerfile). Workflows,
// docker-compose.yml, the Testcontainers fixtures and the perf scripts read those FROM lines; none of them holds
// its own copy. So a Dependabot PR is complete by construction, and a hand-made second copy fails gate-tests.
const root = new URL("../../", import.meta.url);
const read = (p) => readFileSync(new URL(p, root), "utf8");

const DIGEST = /@sha256:[0-9a-f]{64}/;
// This file's fixtures name postgres images on purpose.
const SELF = ".github/scripts/ci-image-pins.test.mjs";
// <name>[:<tag>]@sha256:<digest>, name with an optional registry host.
const REF = /^((?:[a-z0-9.-]+(?::\d+)?\/)?[a-z0-9._-]+(?:\/[a-z0-9._-]+)*)(?::([\w.-]+))?(@sha256:[0-9a-f]{64})?$/;

/** The registry-independent name: mirror.gcr.io and docker.io serve Docker Hub's names (ADR-0025). */
export function canonical(name) {
  let n = name.replace(/^(mirror\.gcr\.io|docker\.io|registry-1\.docker\.io|index\.docker\.io)\//, "");
  n = n.replace(/^library\//, "");
  return n;
}

export function parseRef(ref) {
  const m = REF.exec(ref);
  if (!m) return null;
  return { ref, name: m[1], canonical: canonical(m[1]), tag: m[2] ?? null, digest: m[3]?.slice(1) ?? null };
}

// docker run flags that take a separate value; everything else before the image is a bare flag.
const VALUE_FLAGS = new Set(["-v", "--volume", "-e", "--env", "-w", "--workdir", "-u", "--user", "--network", "--net",
  "--add-host", "--name", "--entrypoint", "-p", "--publish", "--mount", "--env-file", "-l", "--label", "--platform",
  "--cpus", "-m", "--memory", "--tmpfs", "--cap-add", "--cap-drop", "--security-opt", "--ulimit", "-h", "--hostname"]);

/** Shell-ish words of a command, with `\` continuations and folded (`>`) blocks joined. */
const words = (cmd) => cmd.replace(/\\\n/g, " ").split(/\s+/).filter(Boolean);

/** The image of each `docker run` in a workflow (the first positional after the options). */
export function dockerRunImages(yml) {
  const out = [];
  // A `docker run` and its continuation lines: deeper-indented lines of the same run block (folded `>`, `|` or `\`).
  for (const m of yml.matchAll(/docker run((?:[^\n]|\n(?! {0,8}\S| *- ))*)/g)) {
    const ws = words(m[1]);
    for (let i = 0; i < ws.length; i++) {
      const w = ws[i];
      if (w.startsWith("-")) {
        if (VALUE_FLAGS.has(w)) i++;
        continue;
      }
      out.push(w.replace(/^["']|["']$/g, ""));
      break;
    }
  }
  return out;
}

/** `image:` keys (services, container) and `uses: docker://` refs. */
export function keyedImages(yml) {
  const out = [];
  for (const m of yml.matchAll(/^\s*(?:image|-?\s*uses):\s*["']?(?:docker:\/\/)?([^\s"'#]+)["']?/gm)) {
    if (/^\s*-?\s*uses:/.test(m[0]) && !m[0].includes("docker://")) continue;
    out.push(m[1]);
  }
  return out;
}

/** Workflow refs: `docker run` images plus `image:` / `docker://` refs (the latter can't read a pin file). */
export function workflowImages(files) {
  const refs = [];
  for (const [file, yml] of files) {
    for (const ref of dockerRunImages(yml)) refs.push({ file, ref, keyed: false });
    for (const ref of keyedImages(yml)) refs.push({ file, ref, keyed: true });
  }
  return refs;
}

// `<var>=$(awk '/^FROM /{print $2; exit}' [.review-base/]deploy/ci-images/<dir>/Dockerfile)`
const PIN_READ = /\b([a-z0-9_]+)=\$\(awk '\/\^FROM \/\{print \$2; exit\}' (?:\.review-base\/)?deploy\/ci-images\/([a-z0-9._-]+)\/Dockerfile\)/g;

/** Variables a workflow assigns from a ci-images pin file: name -> pin directory. */
export function pinReads(yml) {
  return new Map([...yml.matchAll(PIN_READ)].map((m) => [m[1], m[2]]));
}

/** The FROM refs of the pin Dockerfiles. `FROM <stage>` naming an earlier `AS <stage>` of the same file is a stage, not an image (#658). */
export function pinRefs(dockerfiles) {
  const pins = [];
  for (const [file, text] of dockerfiles) {
    const stages = new Set();
    for (const m of text.matchAll(/^FROM\s+(\S+)(?:\s+AS\s+(\S+))?/gim)) {
      if (!stages.has(m[1].toLowerCase())) pins.push({ file, ...(parseRef(m[1]) ?? { ref: m[1], digest: null }) });
      if (m[2]) stages.add(m[2].toLowerCase());
    }
  }
  return pins;
}

/** Every problem with the pins, as readable strings (empty means one copy of each, read from its pin file). */
export function pinProblems({ workflows, pinFiles, ciImageDirs, dependabotDirs, files, compose }) {
  const problems = [];
  for (const p of pinRefs(pinFiles)) if (!p.digest) problems.push(`${p.file}: ${p.ref} is not pinned by digest`);
  for (const dir of ciImageDirs)
    if (!dependabotDirs.includes(`/deploy/ci-images/${dir}`)) problems.push(`deploy/ci-images/${dir}/Dockerfile has no Dependabot docker directories: entry`);
  // No second copy of any digest outside the pin files: docs, skills, scripts, tests and workflows read the pin.
  const pinPaths = new Set(pinFiles.map(([f]) => f));
  for (const [file, text] of files)
    if (!pinPaths.has(file) && DIGEST.test(text)) problems.push(`${file}: holds an image digest; read it from its pin Dockerfile (ADR-0032)`);
  // Undigested postgres image literals in code would dodge the digest rule and drift from the pin.
  for (const [file, text] of files)
    if (file !== SELF && /\.(cs|sh|mjs|ts|ya?ml)$/.test(file) && /["'=\s]postgres:\d/.test(text)) problems.push(`${file}: names a postgres image; read deploy/ci-images/postgres/Dockerfile`);
  for (const m of compose.matchAll(/^\s*image:\s*(\S+)/gm)) problems.push(`docker-compose.yml: image ${m[1]} is pinned outside deploy/ci-images; build from its pin directory`);
  for (const [file, yml] of workflows) {
    const reads = pinReads(yml);
    for (const { ref, keyed } of workflowImages([[file, yml]])) {
      const v = /^\$\{?([a-z0-9_]+)\}?$/.exec(ref)?.[1];
      if (v && !keyed && reads.has(v)) continue;
      if (v) problems.push(`${file}: ${ref} is not read from a deploy/ci-images pin file`);
      else problems.push(`${file}: image ${ref} is a literal; read it from its deploy/ci-images pin file (ADR-0032)`);
    }
  }
  return problems;
}

/** Which pin directories a workflow runs an image from. */
export function consumedPins(workflows) {
  const out = new Set();
  for (const [file, yml] of workflows) {
    const reads = pinReads(yml);
    for (const { ref } of workflowImages([[file, yml]])) {
      const v = /^\$\{?([a-z0-9_]+)\}?$/.exec(ref)?.[1];
      if (v && reads.has(v)) out.add(reads.get(v));
    }
  }
  return out;
}

// --- the repo as it is ---

const wfDir = ".github/workflows/";
const WORKFLOWS = readdirSync(new URL(wfDir, root))
  .filter((f) => f.endsWith(".yml"))
  .map((f) => [`${wfDir}${f}`, read(`${wfDir}${f}`)]);
const CI_IMAGE_DIRS = readdirSync(new URL("deploy/ci-images/", root)).filter((d) => existsSync(new URL(`deploy/ci-images/${d}/Dockerfile`, root)));
const PIN_FILES = [["deploy/Dockerfile", read("deploy/Dockerfile")], ...CI_IMAGE_DIRS.map((d) => [`deploy/ci-images/${d}/Dockerfile`, read(`deploy/ci-images/${d}/Dockerfile`)])];
const COMPOSE = read("docker-compose.yml");
const DEPENDABOT = read(".github/dependabot.yml");
const dockerBlock = /- package-ecosystem: docker\n([\s\S]*?)(?=\n {2}- package-ecosystem:|$)/.exec(DEPENDABOT)?.[1] ?? "";
const DEPENDABOT_DIRS = [...dockerBlock.matchAll(/^ {6}- (\/\S*)$/gm)].map((m) => m[1]);
// Every tracked text file, never .env* (AGENTS.md) or lock files' integrity hashes (sha512/base64, not @sha256).
const TRACKED = execFileSync("git", ["ls-files", "-z"], { cwd: new URL(".", root), encoding: "utf8" })
  .split("\0")
  .filter((f) => f && !/(^|\/)\.env/.test(f) && !/\.(png|jpe?g|gif|ico|webp|woff2?|ttf|pdf|zip)$/i.test(f))
  .filter((f) => existsSync(new URL(f, root)));
const FILES = TRACKED.map((f) => [f, read(f)]);
const REPO = { workflows: WORKFLOWS, pinFiles: PIN_FILES, ciImageDirs: CI_IMAGE_DIRS, dependabotDirs: DEPENDABOT_DIRS, files: FILES, compose: COMPOSE };

test("the repo: each image digest exists once, in its pin Dockerfile, and everything else reads it", () => {
  assert.deepEqual(pinProblems(REPO), []);
  // The images this is meant to cover are all found (a parser regression must not pass vacuously).
  assert.deepEqual([...consumedPins(WORKFLOWS)].sort(), ["actionlint", "gitleaks", "k6", "postgres", "shellcheck"]);
  assert.deepEqual([...CI_IMAGE_DIRS].sort(), ["actionlint", "gitleaks", "k6", "postgres", "shellcheck"]);
  assert.ok(FILES.length > 100, `scanned ${FILES.length} tracked files`);
});

test("the repo: compose, Testcontainers and the perf scripts read deploy/ci-images/postgres", () => {
  assert.match(COMPOSE, /^ {2}postgres:\n(?: {4}#.*\n)* {4}build: deploy\/ci-images\/postgres$/m);
  assert.match(read("tests/Shared/PostgresImage.cs"), /"deploy\/ci-images\/postgres\/Dockerfile"/);
  assert.match(read("tests/Directory.Build.props"), /<Compile Include="\$\(MSBuildThisFileDirectory\)Shared\/PostgresImage\.cs"/);
  for (const f of ["tests/Desk.Api.Tests/PostgresApiFactory.cs", "tests/Desk.Data.Tests/NanCheckConstraintTests.cs", "tests/Desk.Seeder.Tests/SeedAppTests.cs", "tests/Desk.Seeder.Tests/SeedIntegrationTests.cs"])
    assert.match(read(f), /new PostgreSqlBuilder\(Desk\.TestSupport\.PostgresImage\.Ref\)/, f);
  for (const f of ["perf/admin-usage.sh", "perf/audit-retention.sh", "perf/snapshot-retention.sh"])
    assert.match(read(f), /^IMAGE=\$\(awk '\/\^FROM \/\{print \$2; exit\}' "\$\(dirname "\$0"\)\/\.\.\/deploy\/ci-images\/postgres\/Dockerfile"\)$/m, f);
});

test("the repo: Dependabot bumps every image in one grouped docker PR, with no compose ecosystem", () => {
  assert.deepEqual([...DEPENDABOT_DIRS].sort(), ["/deploy", ...CI_IMAGE_DIRS.map((d) => `/deploy/ci-images/${d}`)].sort());
  assert.match(dockerBlock, /\n {4}groups:\n(?: {6}#.*\n)* {6}container-images:\n {8}patterns:\n {10}- "\*"\n/);
  assert.equal((dockerBlock.match(/^ {6}[a-z0-9-]+:\n {8}patterns:/gm) ?? []).length, 1, "exactly one docker group");
  assert.doesNotMatch(DEPENDABOT, /package-ecosystem: docker-compose/);
  for (const dep of ["node", "postgres"])
    assert.match(dockerBlock, new RegExp(`- dependency-name: ${dep}\\n {8}update-types: \\["version-update:semver-major"\\]`), dep);
});

// --- fixtures: each drift fails ---

const OTHER = "0".repeat(64);
const ci = () => WORKFLOWS.find(([f]) => f.endsWith("ci.yml"))[1];
const withCi = (text) => WORKFLOWS.map(([f, t]) => [f, f.endsWith("ci.yml") ? text : t]);

test("a digest copied into any other file fails", () => {
  for (const file of ["tests/Desk.Api.Tests/X.cs", "perf/x.sh", "docs/agents/guidelines/x.md", ".claude/skills/x/SKILL.md"]) {
    const p = pinProblems({ ...REPO, files: [...FILES, [file, `x postgres@sha256:${OTHER}\n`]] });
    assert.ok(p.includes(`${file}: holds an image digest; read it from its pin Dockerfile (ADR-0032)`), p.join("\n"));
  }
});

test("an undigested postgres literal in code fails", () => {
  for (const [file, text] of [["tests/Desk.Data.Tests/X.cs", 'new PostgreSqlBuilder("postgres:17-alpine")'], ["perf/x.sh", "IMAGE=postgres:17-alpine"]]) {
    const p = pinProblems({ ...REPO, files: [...FILES, [file, text]] });
    assert.ok(p.includes(`${file}: names a postgres image; read deploy/ci-images/postgres/Dockerfile`), p.join("\n"));
  }
});

test("a compose image: line fails (compose builds from the pin directory)", () => {
  const compose = COMPOSE.replace("build: deploy/ci-images/postgres", `image: postgres:17-alpine@sha256:${OTHER}`);
  const p = pinProblems({ ...REPO, compose });
  assert.ok(p.some((s) => /^docker-compose\.yml: image postgres:17-alpine@sha256:0+ is pinned outside deploy\/ci-images/.test(s)), p.join("\n"));
});

test("a workflow image literal fails, digest or not, in docker run, services and docker://", () => {
  const steps = (s) => ci().replace("jobs:\n", `jobs:\n  x:\n    runs-on: ubuntu-24.04\n${s}`);
  const cases = [
    ["    steps:\n      - run: docker run --rm ghcr.io/grafana/k6:2.3.0@sha256:" + OTHER + " version\n", "ghcr.io/grafana/k6:2.3.0@sha256:" + OTHER],
    ["    services:\n      pg:\n        image: mirror.gcr.io/library/postgres:17-alpine@sha256:" + OTHER + "\n    steps:\n      - run: true\n", "mirror.gcr.io/library/postgres:17-alpine@sha256:" + OTHER],
    ["    steps:\n      - uses: docker://alpine:3.20\n", "alpine:3.20"],
  ];
  for (const [s, ref] of cases) {
    const p = pinProblems({ ...REPO, workflows: withCi(steps(s)) });
    assert.ok(p.includes(`.github/workflows/ci.yml: image ${ref} is a literal; read it from its deploy/ci-images pin file (ADR-0032)`), p.join("\n"));
  }
});

test("a docker run variable not read from a pin file fails", () => {
  const text = ci().replace("k6_image=$(awk '/^FROM /{print $2; exit}' deploy/ci-images/k6/Dockerfile)", "k6_image=grafana/k6:latest");
  assert.notEqual(text, ci(), "fixture anchor");
  const p = pinProblems({ ...REPO, workflows: withCi(text) });
  assert.ok(p.includes(".github/workflows/ci.yml: $k6_image is not read from a deploy/ci-images pin file"), p.join("\n"));
});

test("FROM an earlier stage is not an image; FROM a later or unknown name is still checked (#658)", () => {
  const pinned = "node:22-alpine@sha256:" + OTHER;
  const ok = `FROM ${pinned} AS node-base\nFROM node-base AS web\nfrom Node-Base as geoip\n`;
  assert.deepEqual(pinRefs([["deploy/Dockerfile", ok]]).map((p) => p.ref), [pinned]);
  const early = `FROM later AS first\nFROM ${pinned} AS later\nFROM elsewhere\n`;
  const p = pinProblems({ ...REPO, pinFiles: [["deploy/Dockerfile", early], ...PIN_FILES.slice(1)] });
  assert.ok(p.includes("deploy/Dockerfile: later is not pinned by digest"), p.join("\n"));
  assert.ok(p.includes("deploy/Dockerfile: elsewhere is not pinned by digest"), p.join("\n"));
});

test("a pin Dockerfile without a digest, or a ci-images dir without a Dependabot entry, fails", () => {
  const p = pinProblems({ ...REPO, pinFiles: [...PIN_FILES, ["deploy/ci-images/new/Dockerfile", "FROM alpine:3.20\n"]], ciImageDirs: [...CI_IMAGE_DIRS, "new"] });
  assert.ok(p.includes("deploy/ci-images/new/Dockerfile has no Dependabot docker directories: entry"), p.join("\n"));
  assert.ok(p.includes("deploy/ci-images/new/Dockerfile: alpine:3.20 is not pinned by digest"), p.join("\n"));
});

test("pinReads accepts the base-checkout path and the workflow reads it", () => {
  const yml = "      - run: |\n          gitleaks_image=$(awk '/^FROM /{print $2; exit}' .review-base/deploy/ci-images/gitleaks/Dockerfile)\n          docker run --rm -v \"$PWD\":/r:ro \"$gitleaks_image\" dir /r\n";
  assert.deepEqual([...pinReads(yml)], [["gitleaks_image", "gitleaks"]]);
  assert.deepEqual([...consumedPins([["y.yml", yml]])], ["gitleaks"]);
  assert.deepEqual(pinProblems({ ...REPO, workflows: [["y.yml", yml]] }), []);
});

test("container:, services image: and uses: docker:// refs are found", () => {
  const yml = "jobs:\n  a:\n    container:\n      image: node:22\n    services:\n      db:\n        image: redis:7@sha256:" + OTHER + "\n    steps:\n      - uses: docker://alpine:3.20\n      - uses: actions/checkout@3d3c42e5aac5ba805825da76410c181273ba90b1\n";
  const refs = workflowImages([["y.yml", yml]]).map((r) => r.ref);
  assert.deepEqual(refs.sort(), ["alpine:3.20", "node:22", `redis:7@sha256:${OTHER}`]);
});

test("canonical and parseRef", () => {
  assert.equal(canonical("mirror.gcr.io/library/postgres"), "postgres");
  assert.equal(canonical("docker.io/rhysd/actionlint"), "rhysd/actionlint");
  assert.equal(canonical("ghcr.io/grafana/k6"), "ghcr.io/grafana/k6");
  assert.deepEqual(parseRef("localhost:5000/a/b:1@sha256:" + OTHER), {
    ref: "localhost:5000/a/b:1@sha256:" + OTHER, name: "localhost:5000/a/b", canonical: "localhost:5000/a/b", tag: "1", digest: "sha256:" + OTHER,
  });
  assert.equal(parseRef("Not An Image"), null);
  assert.ok(DIGEST.test("x@sha256:" + OTHER));
});
