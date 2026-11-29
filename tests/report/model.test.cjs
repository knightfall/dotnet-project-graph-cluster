const assert = require("node:assert/strict");
const fs = require("node:fs");
const path = require("node:path");
const test = require("node:test");
const vm = require("node:vm");

const source = fs.readFileSync(path.join(__dirname, "../../src/GraphCli/ReportAssets/model.js"), "utf8");
const createReportModel = vm.runInNewContext(source + "\ncreateReportModel");
const batch = (id, ...members) => ({ id, members });
const edge = (from, to) => ({ from, to });
const model = createReportModel({
  projects: ["a", "b", "c", "d", "blocked", "outside"].map(id => ({ id, inScope: id !== "outside",
    disposition: id === "blocked" ? "review" : "schedulable" })),
  edges: [edge("a", "b"), edge("b", "c"), edge("a", "c"), edge("a", "outside")],
  declaredConsumers: [],
  summary: { cap: 2 }
});

test("keeps exact project assignments and removes only implied batch edges", () => {
  const state = model.analyze({ batches: [batch("A", "a"), batch("B", "b"), batch("C", "c"), batch("D", "d")] });
  assert.equal(state.errors.length, 0);
  assert.deepEqual(Array.from(state.waves), [0, 1, 2, 0]);
  assert.equal(state.dependencies.length, 3);
  assert.equal(state.essential.length, 2);
  assert.equal(state.assignment.size, 4);
});

test("moving an unrelated project into a batch increases actual waits", () => {
  const grouped = model.analyze({ batches: [batch("A", "a", "d"), batch("B", "b"), batch("C", "c")] });
  assert.equal(grouped.errors.length, 0);
  assert.equal(grouped.waitCount, 3);
  assert.equal(grouped.impact[0].waits.some(wait => wait.consumer === "outside" && wait.projects.includes("d")), true);
});

test("target spotlight includes batch-induced prerequisites and recalculates after a split", () => {
  const spotlightModel = createReportModel({
    projects: ["a", "c", "d", "e", "outside"].map(id => ({ id, inScope: id !== "outside", disposition: "schedulable" })),
    edges: [edge("a", "c"), edge("e", "d"), edge("a", "outside")],
    declaredConsumers: [],
    summary: { cap: 2 }
  });
  const grouped = { batches: [batch("E", "e"), batch("A", "a", "d"), batch("C", "c")] };
  const groupedState = spotlightModel.analyze(grouped);
  assert.equal(groupedState.errors.length, 0);
  const target = spotlightModel.targetCone("c", grouped, groupedState);
  assert.deepEqual([...target.batches].sort(), [0, 1, 2]);
  assert.deepEqual([...target.projects].sort(), ["a", "c", "d", "e"]);
  assert.equal(target.unavailable, 0);

  const outside = spotlightModel.targetCone("outside", grouped, groupedState);
  assert.deepEqual([...outside.batches].sort(), [0, 1]);
  assert.deepEqual([...outside.projects].sort(), ["a", "d", "e", "outside"]);
  assert.equal(outside.unavailable, 1);

  const split = { batches: [batch("E", "e"), batch("A", "a"), batch("C", "c"), batch("D", "d")] };
  const splitState = spotlightModel.analyze(split);
  assert.equal(splitState.errors.length, 0);
  const edited = spotlightModel.targetCone("c", split, splitState);
  assert.deepEqual([...edited.batches].sort(), [1, 2]);
  assert.deepEqual([...edited.projects].sort(), ["a", "c"]);
});

test("reports a quotient cycle with witnesses even when every project edge is acyclic", () => {
  const state = model.analyze({ batches: [batch("outer", "a", "c"), batch("middle", "b"), batch("D", "d")] });
  assert.equal(state.cyclic, true);
  const error = state.errors.find(message => message.startsWith("Batch cycle:"));
  assert.match(error, /outer → middle \(a → b\)/);
  assert.match(error, /middle → outer \(b → c\)/);
});

test("rejects duplicate, missing, blocked, over-cap and reversed assignments", () => {
  const state = model.analyze({ batches: [batch("same", "b", "a", "blocked"), batch("same", "a"), batch("empty")] });
  for (const expected of ["Repeated batch ID", "needs 1", "blocked or outside", "more than once", "missing from", "must order"])
    assert.equal(state.errors.some(message => message.includes(expected)), true, expected);
});
