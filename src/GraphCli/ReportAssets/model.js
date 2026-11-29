"use strict";

function walk(roots, adjacent) {
  const reached = new Set(roots);
  const queue = [...reached];
  for (let i = 0; i < queue.length; i++) {
    for (const next of adjacent(queue[i])) {
      if (reached.has(next)) continue;
      reached.add(next);
      queue.push(next);
    }
  }
  return reached;
}

function ordinal(a, b) {
  return a < b ? -1 : a > b ? 1 : 0;
}

function batchKind(batch) {
  if (batch.members.length === 1) return batch.kind === "boundary" ? "boundary" : "leaf";
  return batch.kind === "island" && batch.members.length > 1 ? "island" : "batch";
}

function createReportModel(data) {
  const projects = new Map(data.projects.map(project => [project.id, project]));
  const inScope = data.projects.filter(project => project.inScope).map(project => project.id);
  const reviews = new Set(inScope.filter(id => projects.get(id).disposition === "review"));
  const eligible = new Set(inScope.filter(id => !reviews.has(id)));
  const original = new Map(data.projects.map(project => [project.id, new Set()]));
  const declared = new Map(data.projects.map(project => [project.id, new Set()]));
  for (const edge of data.edges) original.get(edge.to).add(edge.from);
  for (const edge of data.declaredConsumers) {
    if (declared.has(edge.to) && projects.has(edge.from)) declared.get(edge.to).add(edge.from);
  }
  const ancestors = new Map();
  const knownAncestors = new Map();
  for (const id of projects.keys()) {
    const prior = walk([id], project => original.get(project));
    prior.delete(id);
    ancestors.set(id, prior);
    if (data.declaredConsumers.length && !projects.get(id).inScope) {
      const known = walk([id], project => [...original.get(project), ...declared.get(project)]);
      known.delete(id);
      knownAncestors.set(id, known);
    }
  }

  function analyze(plan) {
    const errors = [];
    const assignment = new Map();
    const ids = new Set();
    const batches = plan.batches;
    const after = batches.map(() => new Map());
    const before = batches.map(() => new Set());
    const dependencies = [];
    const byId = (a, b) => ordinal(batches[a].id, batches[b].id) || a - b;
    for (const [index, batch] of batches.entries()) {
      if (!batch.id.trim()) errors.push("A batch ID is blank.");
      if (ids.has(batch.id)) errors.push("Repeated batch ID “" + batch.id + "”.");
      ids.add(batch.id);
      if (batch.members.length < 1 || batch.members.length > data.summary.cap)
        errors.push("Batch “" + batch.id + "” needs 1–" + data.summary.cap + " projects.");
      for (const [position, id] of batch.members.entries()) {
        if (!eligible.has(id)) errors.push("Project “" + id + "” is blocked or outside the schedule.");
        if (assignment.has(id)) errors.push("Project “" + id + "” is scheduled more than once.");
        else assignment.set(id, { index, position });
      }
    }
    for (const id of eligible)
      if (!assignment.has(id)) errors.push("Project “" + id + "” is missing from the plan.");
    for (const edge of data.edges) {
      const consumer = assignment.get(edge.to);
      if (consumer === undefined) continue;
      const prerequisite = assignment.get(edge.from);
      if (prerequisite === undefined) {
        errors.push("Project “" + edge.to + "” is scheduled before unresolved prerequisite “" + edge.from + "”.");
        continue;
      }
      const from = prerequisite.index;
      const to = consumer.index;
      if (from === to) {
        if (prerequisite.position >= consumer.position)
          errors.push("Batch “" + batches[from].id + "” must order “" + edge.from + "” before “" + edge.to + "”.");
      } else if (!after[from].has(to)) {
        const dependency = { from, to, edge };
        after[from].set(to, dependency);
        before[to].add(from);
        dependencies.push(dependency);
      }
    }

    const indegree = before.map(needs => needs.size);
    const waves = batches.map(() => 0);
    const queue = batches.map((_, index) => index).filter(index => indegree[index] === 0).sort(byId);
    for (let i = 0; i < queue.length; i++) {
      const from = queue[i];
      for (const to of after[from].keys()) {
        waves[to] = Math.max(waves[to], waves[from] + 1);
        if (--indegree[to] === 0) queue.push(to);
      }
    }
    const cyclic = queue.length !== batches.length;
    if (cyclic) {
      const cycle = cycleWitness(after, indegree, byId);
      const witness = cycle.map(({ from, to, edge }) =>
        batches[from].id + " → " + batches[to].id + " (" + edge.from + " → " + edge.to + ")");
      errors.push("Batch cycle: " + witness.join(" · "));
    }

    const order = batches.map((_, index) => index);
    if (!cyclic) order.sort((a, b) => waves[a] - waves[b] || byId(a, b));
    const upstream = batches.map((_, index) => walk([index], node => before[node]));
    const downstream = batches.map((_, index) => walk([index], node => after[node].keys()));
    const essential = dependencies.filter(({ from, to }) => cyclic ||
      ![...after[from].keys()].some(other => other !== to && downstream[other].has(to)));
    const impact = batches.map(() => ({ consumers: new Set(), waits: [] }));
    if (!errors.length) {
      for (const [id, prior] of ancestors) {
        const assigned = assignment.get(id)?.index;
        const immediate = new Set();
        for (const prerequisite of prior) {
          const index = assignment.get(prerequisite)?.index;
          if (index === undefined || index === assigned) continue;
          immediate.add(index);
          impact[index].consumers.add(id);
        }
        for (const prerequisite of knownAncestors.get(id) || []) {
          const index = assignment.get(prerequisite)?.index;
          if (index !== undefined) impact[index].consumers.add(id);
        }
        const waitFor = new Set(immediate);
        const routes = [...immediate].sort(byId);
        for (const route of assigned === undefined ? routes : [assigned])
          for (const index of upstream[route]) if (index !== assigned) waitFor.add(index);
        for (const index of waitFor) {
          const projectsToWaitFor = batches[index].members.filter(member => !prior.has(member));
          if (!projectsToWaitFor.length) continue;
          const through = immediate.has(index) ? index : routes.find(route => upstream[route].has(index));
          impact[index].waits.push({ consumer: id, projects: projectsToWaitFor, through });
        }
      }
    }
    return { errors: [...new Set(errors)], assignment, after, before, order, waves, cyclic, upstream, downstream,
      dependencies, essential, impact, waitCount: impact.reduce((sum, batch) => sum + batch.waits.length, 0) };
  }

  function cycleWitness(after, indegree, byId) {
    const visited = new Set();
    const path = [];
    const active = new Map();
    function visit(from) {
      visited.add(from);
      active.set(from, path.length);
      for (const to of [...after[from].keys()].sort(byId)) {
        if (indegree[to] === 0) continue;
        const edge = after[from].get(to);
        if (active.has(to)) return path.slice(active.get(to)).concat(edge);
        if (visited.has(to)) continue;
        path.push(edge);
        const cycle = visit(to);
        if (cycle) return cycle;
        path.pop();
      }
      active.delete(from);
      return null;
    }
    for (const from of after.map((_, index) => index).filter(index => indegree[index] > 0).sort(byId)) {
      if (visited.has(from)) continue;
      const cycle = visit(from);
      if (cycle) return cycle;
    }
    return [];
  }

  function targetCone(id, plan, analysis) {
    const projects = new Set([id, ...ancestors.get(id)]);
    const batches = new Set();
    let unavailable = 0;
    for (const project of projects) {
      const index = analysis.assignment.get(project)?.index;
      if (index === undefined) unavailable++;
      else for (const upstream of analysis.upstream[index]) batches.add(upstream);
    }
    for (const index of batches)
      for (const member of plan.batches[index].members) projects.add(member);
    return { batches, projects, unavailable };
  }

  return { projects, inScope, reviews, eligible, analyze, targetCone };
}
