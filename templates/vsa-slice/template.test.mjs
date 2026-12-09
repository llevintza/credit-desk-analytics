// Template check for the levisoft-slice item template (ADR-0036 §2 and §6, review R704-1).
//
//   node --test templates/vsa-slice/template.test.mjs
//
// Installs the template into a throwaway --debug:custom-hive (the user's own `dotnet new` list is never touched),
// generates one query slice and one command slice into a temp directory and asserts the ADR-0021 scoping rules on the
// generated code. The SharedKernel/Infrastructure types the slice names arrive with #694, so this checks the generated
// text. #694's SliceTemplateTests then builds the generated slices and runs the architecture rules over them in CI.
import { test, before, after } from "node:test";
import assert from "node:assert/strict";
import { execFileSync } from "node:child_process";
import { mkdtempSync, readFileSync, readdirSync, rmSync, statSync } from "node:fs";
import { tmpdir } from "node:os";
import { join, dirname } from "node:path";
import { fileURLToPath } from "node:url";

const templateDir = dirname(fileURLToPath(import.meta.url));
let work;

const dotnetNew = (args) =>
  execFileSync("dotnet", ["new", ...args, "--debug:custom-hive", join(work, "hive")], {
    cwd: work,
    encoding: "utf8",
    stdio: ["ignore", "pipe", "pipe"],
  });

function files(dir) {
  const out = {};
  const walk = (d) => {
    for (const e of readdirSync(d)) {
      const p = join(d, e);
      if (statSync(p).isDirectory()) walk(p);
      else out[p.slice(dir.length + 1)] = readFileSync(p, "utf8");
    }
  };
  walk(dir);
  return out;
}

const slice = (kind, name, context) => {
  const out = join(work, kind);
  dotnetNew(["levisoft-slice", "-n", name, "--context", context, "--kind", kind, "--route", `/api/${kind}`, "-o", out]);
  return files(out);
};

let query, command;

before(() => {
  work = mkdtempSync(join(tmpdir(), "levisoft-slice-"));
  dotnetNew(["install", templateDir]);
  query = slice("query", "GetThings", "Positions");
  command = slice("command", "AdjustThing", "Positions");
});

after(() => rmSync(work, { recursive: true, force: true }));

const get = (set, suffix) => {
  const key = Object.keys(set).find((k) => k.endsWith(suffix));
  assert.ok(key, `generated file ending in ${suffix}; got ${Object.keys(set).join(", ")}`);
  return set[key];
};

test("each kind generates exactly its five slice files plus the mirrored test, and nothing else", () => {
  const names = (set) => Object.keys(set).map((k) => k.replaceAll("\\", "/")).sort();
  assert.deepEqual(names(query), [
    "src/Levisoft.CreditDesk.Features/Positions/GetThings/GetThings.Endpoint.cs",
    "src/Levisoft.CreditDesk.Features/Positions/GetThings/GetThings.Handler.cs",
    "src/Levisoft.CreditDesk.Features/Positions/GetThings/GetThings.Query.cs",
    "src/Levisoft.CreditDesk.Features/Positions/GetThings/GetThings.Response.cs",
    "src/Levisoft.CreditDesk.Features/Positions/GetThings/GetThings.Validator.cs",
    "tests/Levisoft.CreditDesk.Features.Tests/Positions/GetThings/GetThingsTests.cs",
  ]);
  assert.deepEqual(names(command), [
    "src/Levisoft.CreditDesk.Features/Positions/AdjustThing/AdjustThing.Command.cs",
    "src/Levisoft.CreditDesk.Features/Positions/AdjustThing/AdjustThing.Endpoint.cs",
    "src/Levisoft.CreditDesk.Features/Positions/AdjustThing/AdjustThing.Handler.cs",
    "src/Levisoft.CreditDesk.Features/Positions/AdjustThing/AdjustThing.Response.cs",
    "src/Levisoft.CreditDesk.Features/Positions/AdjustThing/AdjustThing.Validator.cs",
    "tests/Levisoft.CreditDesk.Features.Tests/Positions/AdjustThing/AdjustThingTests.cs",
  ]);
});

test("R704-1: the command never takes a PortfolioId from the client", () => {
  const code = get(command, ".Command.cs").replace(/\/\/.*$/gm, ""); // the doc comment explains the absence
  assert.match(code, /public sealed record AdjustThingCommand\(long Id, decimal Amount\);/);
  assert.doesNotMatch(code, /\bPortfolioId\b/, "the command record has no PortfolioId member");
  for (const [path, text] of Object.entries(command)) {
    assert.doesNotMatch(text, /command\.PortfolioId/, `${path} reads command.PortfolioId`);
  }
});

test("R704-1: the command handler applies the scope inside the aggregate load and answers NotFound out of scope", () => {
  const handler = get(command, ".Handler.cs");
  const code = handler.replace(/\/\/.*$/gm, "");
  // A-704-10: the load goes through the scoped accessor, which applies scope.Ids.Contains(x.PortfolioId)
  // (WHERE id = @id AND portfolio_id = ANY(@portfolios)); rule A10 forbids db.Set<T>() for an IPortfolioOwned T.
  assert.match(
    code,
    /db\.Owned<PositionsAggregate>\(scope\)\s*\.SingleOrDefaultAsync\(x => x\.Id == command\.Id, ct\)/,
    "the aggregate load goes through db.Owned<T>(scope)",
  );
  // No raw Set<T> / DbSet load that skips the scope, and no separate scope check satisfiable by client input.
  assert.doesNotMatch(code, /\.Set<|DbSet</, "no raw Set<T>() for a portfolio-owned aggregate (A10)");
  assert.doesNotMatch(code, /scope\.Contains\(command\./);
  assert.doesNotMatch(code, /Error\.Forbidden/, "out of scope is NotFound, not a 403 that confirms the row exists");
  assert.match(code, /if \(aggregate is null\) return Error\.NotFound\(/);
  // The save comes after the scoped load.
  assert.ok(code.indexOf("db.Owned<") < code.indexOf("SaveChangesAsync"));
});

test("R704-1: the generated command test file carries the out-of-scope NotFound test", () => {
  const tests = get(command, "AdjustThingTests.cs");
  assert.match(tests, /public void Handler_returns_NotFound_and_changes_nothing_for_an_aggregate_outside_the_scope\(\)/);
  assert.match(tests, /entitled to 7, row in 9 returns NotFound and changes nothing/, "names the cross-portfolio case");
  assert.doesNotMatch(tests, /Skip\s*=/, "no skipped test (review gate clause 1)");
});

test("the query handler applies the scope in SQL from the scope, never from the request", () => {
  const handler = get(query, ".Handler.cs");
  assert.match(handler, /portfolio_id = ANY\(@portfolios\)/);
  assert.match(handler, /portfolios = scope\.Ids/);
  assert.doesNotMatch(get(query, ".Query.cs"), /PortfolioId/);
  assert.doesNotMatch(get(query, "GetThingsTests.cs"), /Skip\s*=/);
});

test("both kinds: handlers never see HttpContext, endpoints carry OpenAPI metadata, no template directives remain", () => {
  for (const set of [query, command]) {
    const handler = get(set, ".Handler.cs");
    const code = handler.replace(/\/\/.*$/gm, ""); // the handler's comment names HttpContext to forbid it
    assert.doesNotMatch(code, /HttpContext|HttpRequest|ClaimsPrincipal|IHttpContextAccessor/);
    assert.match(handler, /PortfolioScope scope, CancellationToken ct\)/);
    const endpoint = get(set, ".Endpoint.cs");
    for (const m of [".WithName(", ".WithSummary(", ".WithTags(", ".Produces<"]) assert.ok(endpoint.includes(m), m);
    for (const [path, text] of Object.entries(set)) {
      assert.doesNotMatch(text, /^\s*#(if|else|endif)\b/m, `${path} still has a template directive`);
      assert.doesNotMatch(text, /SliceName|ContextName|ProductName/, `${path} still has a placeholder`);
    }
  }
});
