(() => {
  const byId = id => document.getElementById(id);
  const data = JSON.parse(byId("project-graph-data").textContent);
  const model = createReportModel(data);
  const originals = new Map(data.batches.map(batch => [batch.id, batch]));
  const claims = new Map(data.evidence.map(claim => [claim.id, claim]));
  const causes = new Map(data.causes.map(cause => [cause.id, cause]));
  const suites = data.projects.filter(project => project.role === "test");
  const roleNames = { boundary: "Boundary Hub", island: "Build Island", batch: "Batch", leaf: "Leaf" };
  const copyPlan = () => JSON.parse(JSON.stringify(data.plan));
  let plan = copyPlan();
  let state = model.analyze(plan);
  const initialWaits = state.waitCount;
  let view = "board", selectedBatch = null, spotlight = null, drawer = null;
  let editBatch = state.order[0] ?? null, editMember = null;

  function element(tag, text, css) {
    const node = document.createElement(tag);
    if (text != null) node.textContent = text;
    if (css) node.className = css;
    return node;
  }
  function button(text, action, label) {
    const node = element("button", text);
    node.type = "button";
    if (label) node.setAttribute("aria-label", label);
    node.addEventListener("click", action);
    return node;
  }
  const projectName = id => model.projects.get(id)?.name || id;
  const labelForBatch = batch => batch.id + (batch.members.length ? " · " + projectName(batch.members[0]) : "");
  const batchRisks = batch => [...new Set(batch.members.flatMap(id => model.projects.get(id)?.risks || []))].sort(ordinal);
  const batchDepth = () => !plan.batches.length || state.cyclic ? 0 : Math.max(...state.waves) + 1;
  const sameMembers = (left, right) => left && left.length === right.length && left.every((id, i) => id === right[i]);

  function metrics() {
    const kinds = plan.batches.map(batchKind);
    const hubs = kinds.filter(kind => kind === "boundary").length;
    const islands = kinds.filter(kind => kind === "island").length;
    const leaves = kinds.filter(kind => kind === "leaf").length;
    const rows = [
      ["Scheduled / in scope", state.assignment.size + " / " + model.inScope.length],
      ["Batches", plan.batches.length, hubs + " hubs · " + islands + " islands · " + leaves + " leaves"],
      ["Batch waves", state.cyclic ? "Cycle" : batchDepth()],
      ["Review items", model.reviews.size],
      ["Phase & cap", data.summary.phase + " · " + data.summary.cap],
      ["Strategy", data.summary.strategy]
    ];
    byId("kpis").replaceChildren(...rows.map(([label, value, sublabel]) => {
      const row = element("div", null, "metric");
      row.append(element("dt", label), element("dd", value));
      if (sublabel) row.append(element("small", sublabel));
      return row;
    }));
    const error = byId("global-error");
    error.hidden = !state.errors.length || view === "editor";
    error.textContent = state.errors.length ? "Plan has " + state.errors.length + " validation issue(s). " + state.errors[0] : "";
  }

  function showView(next) {
    view = next;
    for (const tab of document.querySelectorAll("[data-view]")) {
      const active = tab.dataset.view === next;
      tab.setAttribute("aria-pressed", active);
      byId(tab.dataset.view + "-view").hidden = !active;
    }
    render();
  }

  const cards = new Map();
  let connectorFrame = 0;
  function renderBoard() {
    const search = byId("search").value.toLowerCase().trim();
    const riskFilter = byId("risk").value;
    const roleFilter = byId("role").value;
    const critical = byId("critical").checked;
    const matches = project => [project.id, project.name, project.module || ""].some(text => text.toLowerCase().includes(search));
    const waves = new Map();
    for (const index of state.order) {
      const batch = plan.batches[index];
      const kind = batchKind(batch);
      const projects = batch.members.map(id => model.projects.get(id)).filter(Boolean);
      const risks = batchRisks(batch);
      if (riskFilter === "review" || (riskFilter === "clean" && risks.length) || (riskFilter === "risky" && !risks.length)) continue;
      if (roleFilter !== "all" && (roleFilter === "multi" ? projects.length < 2 : kind !== roleFilter)) continue;
      if (critical && !projects.some(project => project.slack === 0)) continue;
      if (search && !batch.id.toLowerCase().includes(search) && !projects.some(matches)) continue;
      const wave = state.waves[index];
      if (!waves.has(wave)) waves.set(wave, []);
      waves.get(wave).push({ index, kind, projects, risks });
    }
    cards.clear();
    byId("waves").replaceChildren(...[...waves].sort(([a], [b]) => a - b).map(([wave, entries]) => {
      const section = element("section", null, "wave");
      const heading = element("h2", "Wave " + wave);
      heading.append(element("span", entries.length + (entries.length === 1 ? " batch" : " batches")));
      section.append(heading);
      const cardsElement = element("div", null, "cards");
      for (const entry of entries) cardsElement.append(batchCard(entry));
      section.append(cardsElement);
      return section;
    }));
    byId("board-scroll").hidden = !cards.size;
    byId("no-batches").hidden = cards.size > 0 || riskFilter === "review";
    byId("no-batches").textContent = plan.batches.length ? "No batches match the current filters." : "No batches are scheduled.";
    const review = byId("review-list");
    const visibleReviews = data.review.filter(row => !search || matches(model.projects.get(row.project)));
    review.hidden = !visibleReviews.length || (riskFilter !== "all" && riskFilter !== "review") || roleFilter !== "all" || critical;
    if (!review.hidden) {
      review.replaceChildren(element("h2", visibleReviews.length + " review " + (visibleReviews.length === 1 ? "item" : "items")),
        ...visibleReviews.map(row => button(projectName(row.project), () => {
          drawer = { kind: "review", row };
          renderDrawer();
        })));
    } else if (riskFilter === "review") {
      byId("no-batches").hidden = false;
      byId("no-batches").textContent = "No review items match the current filters.";
    }
    paintSelection();
  }

  function batchCard({ index, kind, projects, risks }) {
    const batch = plan.batches[index];
    const card = button(null, () => selectBatch(index), "Inspect batch " + batch.id);
    card.className = "batch-card";
    card.dataset.batchId = batch.id;
    card.dataset.kind = kind;
    if (risks.length) card.classList.add(data.summary.phase === "runtime" ? "is-blocked" : "has-risk");
    const heading = element("span", null, "card-heading");
    heading.append(element("strong", batch.id, "mono"), element("span", roleNames[kind], "badge"),
      element("span", projects.length + " proj", "badge"));
    if (risks.length) heading.append(element("span", risks.length + (risks.length === 1 ? " risk" : " risks"), "badge risk"));
    const members = element("span", null, "card-members");
    for (const project of projects) members.append(element("span", (project.role === "test" ? "◉ " : "") + project.name));
    const footer = element("span", null, "card-metrics");
    const original = originals.get(batch.id);
    const tests = testSuites(batch, original);
    footer.append(element("span", state.impact[index].consumers.size + " downstream"),
      element("span", tests.length ? "Tests: " + tests.length : "Coverage unknown"));
    const waits = state.impact[index].waits.length;
    if (waits) footer.append(element("span", "+" + waits + (waits === 1 ? " wait" : " waits"), "badge wait"));
    card.append(heading, members, footer);
    cards.set(index, card);
    return card;
  }

  function testSuites(batch, original) {
    if (sameMembers(original?.members, batch.members)) return original.validationSuites;
    return suites.filter(suite => batch.members.includes(suite.id) ||
      suite.productionReferences.some(id => batch.members.includes(id))).map(suite => suite.id);
  }

  function coneForSelection() {
    if (spotlight) return spotlight.batches;
    return selectedBatch === null ? new Set() : state.upstream[selectedBatch] || new Set();
  }
  function blastForSelection() {
    return spotlight || selectedBatch === null ? new Set() : state.downstream[selectedBatch] || new Set();
  }
  function paintSelection() {
    const cone = coneForSelection();
    const blast = blastForSelection();
    const active = selectedBatch !== null || spotlight !== null;
    for (const [index, card] of cards) {
      card.classList.toggle("selected", index === selectedBatch);
      card.classList.toggle("cone", cone.has(index) && index !== selectedBatch);
      card.classList.toggle("blast", blast.has(index) && index !== selectedBatch);
      card.classList.toggle("dim", active && index !== selectedBatch && !cone.has(index) && !blast.has(index));
      card.setAttribute("aria-pressed", index === selectedBatch);
    }
    queueConnectors();
  }
  function selectBatch(index) {
    selectedBatch = index;
    editBatch = index;
    editMember = null;
    spotlight = null;
    byId("spotlight-result").textContent = "";
    drawer = { kind: "batch", index };
    renderDrawer();
    paintSelection();
  }

  function activateSpotlight() {
    const query = byId("target").value.trim().toLowerCase();
    if (!query) return;
    const candidates = [...model.projects.values()].filter(p => p.id.toLowerCase() === query || p.name.toLowerCase() === query);
    const matched = candidates.find(p => p.id.toLowerCase() === query) || (candidates.length === 1 ? candidates[0] : null);
    if (!matched) {
      byId("spotlight-result").textContent = candidates.length ? "Several projects share that name. Select a path." : "Choose a project from the suggestions.";
      return;
    }
    updateSpotlight(matched.id);
    if (selectedBatch !== null) editBatch = selectedBatch;
    drawer = selectedBatch === null ? null : { kind: "batch", index: selectedBatch };
    renderDrawer();
    paintSelection();
  }

  function updateSpotlight(id) {
    const { batches, projects, unavailable } = model.targetCone(id, plan, state);
    spotlight = { id, batches };
    selectedBatch = state.assignment.get(id)?.index ?? null;
    byId("spotlight-result").textContent = batches.size + " batches / " + projects.size + " projects required to unblock " +
      projectName(id) + (unavailable ? " · " + unavailable + " outside the schedule" : "");
  }

  function queueConnectors() {
    if (view !== "board" || connectorFrame) return;
    connectorFrame = requestAnimationFrame(() => {
      connectorFrame = 0;
      if (view === "board") drawConnectors();
    });
  }
  function drawConnectors() {
    const svg = byId("connections");
    const mode = byId("edges").value;
    const stage = byId("board-stage").getBoundingClientRect();
    const positions = new Map([...cards].map(([index, card]) => [index, card.getBoundingClientRect()]));
    const cone = coneForSelection();
    const blast = blastForSelection();
    const active = selectedBatch !== null || spotlight !== null;
    const edges = mode === "all" ? state.dependencies : state.essential;
    const waits = new Map();
    if (active) {
      for (const [index, impact] of state.impact.entries()) {
        for (const wait of impact.waits) {
          const other = state.assignment.get(wait.consumer)?.index;
          if (other === undefined || (index !== selectedBatch && other !== selectedBatch)) continue;
          if (!waits.has(index)) waits.set(index, new Set());
          waits.get(index).add(other);
        }
      }
    }
    const contents = document.createDocumentFragment();
    const arrow = document.createElementNS(svg.namespaceURI, "marker");
    arrow.id = "arrow";
    arrow.setAttribute("viewBox", "0 0 8 8");
    arrow.setAttribute("refX", "7");
    arrow.setAttribute("refY", "4");
    arrow.setAttribute("orient", "auto");
    arrow.setAttribute("markerWidth", "5");
    arrow.setAttribute("markerHeight", "5");
    const tip = document.createElementNS(svg.namespaceURI, "path");
    tip.setAttribute("d", "M 0 0 L 8 4 L 0 8 z");
    tip.setAttribute("fill", "context-stroke");
    arrow.append(tip);
    const defs = document.createElementNS(svg.namespaceURI, "defs");
    defs.append(arrow);
    contents.append(defs);
    function add(from, to, css) {
      const source = positions.get(from), target = positions.get(to);
      if (!source || !target || from === to) return;
      const x = source.right - stage.left, y = source.top + source.height / 2 - stage.top;
      const endX = target.left - stage.left, endY = target.top + target.height / 2 - stage.top;
      const bend = Math.max(16, (endX - x) * .45);
      const path = document.createElementNS(svg.namespaceURI, "path");
      path.setAttribute("class", "connector" + (css ? " " + css : ""));
      path.setAttribute("d", "M " + x + " " + y + " C " + (x + bend) + " " + y + ", " +
        (endX - bend) + " " + endY + ", " + endX + " " + endY);
      path.setAttribute("marker-end", "url(#arrow)");
      contents.append(path);
    }
    for (const { from, to } of edges) {
      if (waits.get(from)?.has(to)) continue;
      const css = cone.has(from) && cone.has(to) ? "cone" : blast.has(from) && blast.has(to) ? "blast" : "";
      if (mode !== "selected" || css) add(from, to, css);
    }
    for (const [from, targets] of waits) for (const to of targets) add(from, to, "wait");
    svg.replaceChildren(contents);
  }

  const canvas = byId("matrix");
  let matrix = null, matrixFrame = 0, matrixHover = null, matrixFocus = null;
  function prepareMatrix() {
    const order = [];
    const blocks = [];
    for (const index of state.order) {
      const start = order.length;
      for (const [position, id] of plan.batches[index].members.entries()) {
        const assignment = state.assignment.get(id);
        if (assignment?.index === index && assignment.position === position) order.push(id);
      }
      blocks.push({ index, start, count: order.length - start });
    }
    for (const id of model.inScope) if (!state.assignment.has(id)) order.push(id);
    const indexById = new Map(order.map((id, index) => [id, index]));
    const cells = new Map();
    for (const edge of data.edges) {
      const row = indexById.get(edge.to);
      const col = indexById.get(edge.from);
      if (row === undefined || col === undefined) continue;
      const key = row * order.length + col;
      if (!cells.has(key)) cells.set(key, { row, col, edges: [], upper: row < col &&
        state.assignment.has(edge.from) && state.assignment.has(edge.to) });
      cells.get(key).edges.push(edge);
    }
    const kind = edge => edge.kind === "currentOutput" ? "binary" : edge.kind.startsWith("solution") ? "solution" : "upstream";
    let upper = 0;
    for (const cell of cells.values()) {
      if (cell.upper) upper++;
      const review = model.reviews.has(order[cell.row]) || model.reviews.has(order[cell.col]);
      cell.colors = cell.upper ? ["violation"] : review ? ["review"] : [...new Set(cell.edges.map(kind))];
      cell.shortcut = !cell.upper && cell.edges.every(edge => !edge.isTr);
    }
    canvas.dataset.projectCount = order.length;
    canvas.dataset.upperCells = upper;
    byId("matrix-status").textContent = order.length + " projects · " + cells.size + " dependency cells" +
      (upper ? " · " + upper + " upper-triangle violation(s)" : "");
    if (matrixFocus) {
      const row = indexById.get(matrixFocus.to), col = indexById.get(matrixFocus.from);
      matrixHover = row === undefined || col === undefined ? null : { row, col };
    } else matrixHover = null;
    matrix = { order, blocks, indexById, cells, padding: 23, step: 0 };
    queueMatrix();
  }

  function queueMatrix() {
    if (view !== "dsm" || matrixFrame) return;
    matrixFrame = requestAnimationFrame(() => {
      matrixFrame = 0;
      if (view === "dsm" && matrix) drawMatrix();
    });
  }
  function drawMatrix() {
    const { order, blocks, cells, padding } = matrix;
    const width = Math.min(610, Math.max(265, byId("dsm-view").clientWidth - 2), Math.max(300, window.innerHeight * .66));
    const size = Math.round(width * Number(byId("matrix-zoom").value));
    const ratio = window.devicePixelRatio || 1;
    const pixels = Math.round(size * ratio);
    if (canvas.width !== pixels || canvas.height !== pixels) {
      canvas.width = canvas.height = pixels;
      canvas.style.width = canvas.style.height = size + "px";
    }
    const ctx = canvas.getContext("2d");
    const css = getComputedStyle(document.documentElement);
    const color = name => css.getPropertyValue("--" + name).trim();
    ctx.setTransform(ratio, 0, 0, ratio, 0, 0);
    ctx.clearRect(0, 0, size, size);
    const span = size - padding - 6;
    const step = span / Math.max(1, order.length);
    matrix.step = step;
    ctx.fillStyle = color("muted");
    ctx.font = "10px sans-serif";
    if (!order.length) {
      ctx.fillText("No in-scope projects.", 12, 20);
      return;
    }
    const interval = order.length > 60 ? 10 : order.length > 20 ? 5 : 1;
    for (let i = 0; i < order.length; i += interval) {
      ctx.fillText(i + 1, padding + i * step, padding - 7);
      ctx.fillText(i + 1, 3, padding + i * step + Math.min(step, 9));
    }
    ctx.strokeStyle = color("line");
    ctx.strokeRect(padding, padding, span, span);
    ctx.beginPath();
    ctx.moveTo(padding, padding);
    ctx.lineTo(padding + span, padding + span);
    ctx.stroke();
    for (const block of blocks) {
      if (block.count < 2 && selectedBatch !== block.index) continue;
      const at = padding + block.start * step;
      ctx.fillStyle = selectedBatch === block.index ? color("blue-soft") : color("raised");
      ctx.strokeStyle = selectedBatch === block.index ? color("focus") : color("neutral-edge");
      ctx.fillRect(at, at, block.count * step, block.count * step);
      ctx.strokeRect(at, at, block.count * step, block.count * step);
    }
    const dim = byId("matrix-essential").checked;
    const palette = { upstream: color("upstream"), binary: color("binary"), solution: color("solution"),
      violation: color("violation"), review: color("neutral-edge") };
    for (const { row, col, colors, shortcut } of cells.values()) {
      ctx.globalAlpha = dim && shortcut ? .22 : 1;
      const extent = Math.max(1, step - .45);
      const stripe = extent / colors.length;
      for (const [part, colorName] of colors.entries()) {
        ctx.fillStyle = palette[colorName];
        ctx.fillRect(padding + col * step + part * stripe, padding + row * step, stripe, extent);
      }
    }
    ctx.globalAlpha = 1;
    if (!matrixHover) return;
    const x = padding + matrixHover.col * step, y = padding + matrixHover.row * step;
    ctx.globalAlpha = .6;
    ctx.strokeStyle = color("focus");
    ctx.beginPath();
    ctx.moveTo(x + step / 2, padding);
    ctx.lineTo(x + step / 2, padding + span);
    ctx.moveTo(padding, y + step / 2);
    ctx.lineTo(padding + span, y + step / 2);
    ctx.stroke();
    ctx.globalAlpha = 1;
    ctx.strokeRect(x, y, step, step);
  }

  function matrixPosition(event) {
    if (!matrix?.step) return null;
    const bounds = canvas.getBoundingClientRect();
    const row = Math.floor((event.clientY - bounds.top - matrix.padding) / matrix.step);
    const col = Math.floor((event.clientX - bounds.left - matrix.padding) / matrix.step);
    return row >= 0 && row < matrix.order.length && col >= 0 && col < matrix.order.length ? { row, col } : null;
  }
  function highlightCell(position) {
    if (matrixHover?.row === position?.row && matrixHover?.col === position?.col) return;
    matrixHover = position;
    const label = byId("matrix-label");
    label.textContent = position ? projectName(matrix.order[position.col]) + " → " + projectName(matrix.order[position.row]) :
      "Select a cell to see its dependency evidence.";
    queueMatrix();
  }
  function openCell(position) {
    if (!position) return;
    const { row, col } = position;
    const from = matrix.order[col], to = matrix.order[row];
    const cell = matrix.cells.get(row * matrix.order.length + col);
    matrixFocus = { from, to };
    const batch = state.assignment.get(to)?.index;
    selectedBatch = batch ?? null;
    if (batch !== undefined) editBatch = batch;
    editMember = null;
    spotlight = null;
    byId("spotlight-result").textContent = "";
    drawer = { kind: "evidence", from, to, edges: cell?.edges || [], upper: cell?.upper || false };
    highlightCell(position);
    renderDrawer();
    queueMatrix();
  }

  function renderDrawer() {
    const inspector = byId("inspector");
    inspector.hidden = drawer === null;
    if (!drawer) return;
    const title = byId("inspector-title");
    const content = byId("inspector-content");
    content.replaceChildren();
    const rows = (heading, values, ordered = false) => {
      content.append(element("h3", heading));
      if (!values.length) {
        content.append(element("p", "None recorded.", "muted"));
        return;
      }
      const list = element(ordered ? "ol" : "ul");
      list.append(...values.map(value => element("li", value)));
      content.append(list);
    };
    if (drawer.kind === "batch") {
      const batch = plan.batches[drawer.index];
      if (!batch) { inspector.hidden = true; return; }
      const original = originals.get(batch.id);
      const same = sameMembers(original?.members, batch.members);
      title.textContent = batch.id + " · " + roleNames[batchKind(batch)];
      rows("Ordered members", batch.members.map(projectName), true);
      const reasons = same ? original.grouping.map(group => projectName(group.project) + " · " + group.reason) : [];
      if (same && original.closingReason) reasons.push(original.closingReason);
      rows("Grouping decisions", reasons);
      rows("Phase risks", batchRisks(batch));
      rows("Tests to run", testSuites(batch, original).map(projectName));
      rows("Added waits", state.impact[drawer.index].waits.map(wait => projectName(wait.consumer) + " waits for " +
        wait.projects.map(projectName).join(", ") + (model.projects.get(wait.consumer).inScope ? "" : " (outside scope)")));
      if (same && original.slnf) {
        const filter = element("a", original.slnf, "mono");
        filter.href = "slnf/" + encodeURIComponent(original.slnf);
        content.append(element("h3", "Solution filter"), filter);
      }
      if (same) appendSplitSolutions(content, original.splitSolutions);
    } else if (drawer.kind === "evidence") {
      title.textContent = "Dependency evidence";
      content.append(element("p", projectName(drawer.from) + " → " + projectName(drawer.to), "mono"));
      if (drawer.upper) content.append(element("p", "This order places a consumer before its prerequisite.", "notice error"));
      if (!drawer.edges.length) content.append(element("p", "No confirmed dependency in this cell.", "muted"));
      for (const edge of drawer.edges) {
        content.append(element("h3", edge.kind || "Build dependency"));
        if (!edge.evidenceIds.length) content.append(element("p", "No evidence record is attached.", "muted"));
        for (const id of edge.evidenceIds) {
          const claim = claims.get(id);
          if (!claim) { content.append(element("p", id, "mono")); continue; }
          const detail = element("dl", null, "claim");
          const fields = [["Evidence", id], ["Kind", claim.kind], ["Selection", claim.selection], ["Locator", claim.locator],
            ["Resolved path", claim.path], ["Original item", claim.originalItem], ["Resolved from", claim.resolvedFrom],
            ["Copies", (claim.copies || []).join(" → ")]];
          for (const [label, value] of fields)
            if (value) detail.append(element("dt", label), element("dd", value, "mono"));
          content.append(detail);
        }
      }
    } else {
      const row = drawer.row;
      title.textContent = projectName(row.project);
      const ids = [...new Set([...(row.directCauseIds || []), ...(row.inheritedCauseIds || [])])];
      rows("Review causes", ids.map(id => {
        const cause = causes.get(id);
        return !cause ? id : cause.kind + " · " + cause.detail + " · " + cause.downstreamCount + " downstream";
      }));
      rows("Witness paths", (row.witnesses || []).map(witness => witness.path.map(projectName).join(" → ")));
      const evidenceIds = new Set(ids.flatMap(id => causes.get(id)?.evidenceIds || []));
      if (evidenceIds.size) rows("Evidence", [...evidenceIds].map(id => {
        const claim = claims.get(id);
        return claim?.locator ? id + " · " + claim.locator : id;
      }));
    }
    queueMatrix();
    queueConnectors();
  }

  function renderEditor() {
    const noSelection = editBatch === null || !plan.batches[editBatch];
    if (noSelection) editBatch = state.order[0] ?? null;
    const batch = editBatch === null ? null : plan.batches[editBatch];
    const current = byId("edit-batch");
    const destination = byId("edit-destination");
    const priorDestination = destination.value;
    const option = index => {
      const choice = element("option", labelForBatch(plan.batches[index]));
      choice.value = index;
      return choice;
    };
    current.replaceChildren(...state.order.map(option));
    if (batch) current.value = editBatch;
    current.disabled = !batch;
    destination.replaceChildren(...state.order.filter(index => index !== editBatch).map(option));
    if ([...destination.options].some(choice => choice.value === priorDestination)) destination.value = priorDestination;
    destination.disabled = destination.options.length === 0;
    const name = byId("batch-name");
    name.value = batch?.id ?? "";
    name.disabled = !batch;
    const members = byId("edit-members");
    members.replaceChildren(...(batch?.members || []).map((id, position) => {
      const row = element("li");
      const actions = element("div", null, "member-actions");
      const project = button(projectName(id), () => {
        editMember = position;
        renderEditor();
        byId("edit-members").children[position].querySelector("button").focus();
      }, "Select " + projectName(id));
      project.setAttribute("aria-pressed", editMember === position);
      const up = button("↑", () => reorderMember(position, -1), "Move " + projectName(id) + " up");
      const down = button("↓", () => reorderMember(position, 1), "Move " + projectName(id) + " down");
      up.disabled = position === 0;
      down.disabled = position === batch.members.length - 1;
      actions.append(project, up, down);
      row.append(actions);
      return row;
    }));
    byId("rename-batch").disabled = !batch;
    byId("split-batch").disabled = !batch || batch.members.length < 2;
    byId("delete-batch").disabled = !batch || batch.members.length > 0;
    byId("move-member").disabled = !batch || editMember === null || editMember >= batch.members.length || destination.disabled;
    byId("merge-batch").disabled = !batch || destination.disabled;
    const valid = state.errors.length === 0;
    byId("download-plan").disabled = !valid;
    const status = byId("edit-status");
    status.className = "notice " + (valid ? "good" : "error");
    status.textContent = (valid ? (model.reviews.size ? "Valid with review items" : "Valid plan") : "Export disabled until validation passes") +
      " · " + plan.batches.length + " batches · " + (state.cyclic ? "batch cycle" : batchDepth() + " waves") +
      " · Added waits " + initialWaits + " → " + (valid ? state.waitCount : "—");
    const errors = byId("edit-errors");
    errors.hidden = valid;
    errors.replaceChildren(...state.errors.map(message => element("li", message)));
  }

  function changed() {
    state = model.analyze(plan);
    selectedBatch = editBatch;
    matrixFocus = null;
    if (spotlight) updateSpotlight(spotlight.id);
    if (drawer?.kind === "batch" && selectedBatch !== null) drawer = { kind: "batch", index: selectedBatch };
    else if (drawer?.kind !== "review") drawer = null;
    render();
  }
  function reorderMember(position, delta) {
    const batch = plan.batches[editBatch];
    const next = position + delta;
    [batch.members[next], batch.members[position]] = [batch.members[position], batch.members[next]];
    delete batch.kind;
    editMember = next;
    changed();
    byId("edit-members").children[next].querySelector("button").focus();
  }
  function uniqueId(preferred) {
    const used = new Set(plan.batches.map(batch => batch.id));
    let id = preferred;
    for (let suffix = 2; used.has(id); suffix++) id = preferred + "-" + suffix;
    return id;
  }
  function selectedDestination() {
    return Number(byId("edit-destination").value);
  }
  function render() {
    metrics();
    renderDrawer();
    if (view === "board") renderBoard();
    else if (view === "dsm") prepareMatrix();
    else renderEditor();
  }

  for (const tab of document.querySelectorAll("[data-view]"))
    tab.addEventListener("click", () => showView(tab.dataset.view));
  const source = data.summary.entryPoint;
  function appendSplitSolutions(container, solutions) {
    if (!solutions?.length) return;
    const items = element("ul");
    for (const solution of solutions) {
      if (solution.format !== "sln" && solution.format !== "slnx") continue;
      const link = element("a", solution.filename, "mono");
      link.href = (solution.format === "sln" ? "sln/" : "slnx/") + encodeURIComponent(solution.filename);
      const item = element("li");
      item.append(link, document.createTextNode(" · "), element("code", solution.command));
      items.append(item);
    }
    if (!items.childElementCount) return;
    container.append(element("h3", "Split solutions"), items);
    container.hidden = false;
  }
  appendSplitSolutions(byId("split-solutions"), data.summary.splitSolutions);
  byId("entry-label").textContent = [source, data.summary.targets.map(projectName).join(", ")].filter(Boolean).join(" · ");
  byId("kpis").title = Object.entries(data.summary.coverage).map(([key, count]) => key + " " + count).join(" · ");
  byId("theme").addEventListener("click", () => {
    const root = document.documentElement;
    const dark = root.dataset.theme !== "dark";
    root.dataset.theme = dark ? "dark" : "light";
    byId("theme").setAttribute("aria-pressed", dark);
    byId("theme").textContent = dark ? "Light mode" : "Dark mode";
    queueMatrix();
  });
  byId("project-names").replaceChildren(...data.projects.map(project => {
    const option = element("option");
    option.value = project.id;
    option.label = project.name;
    return option;
  }));
  for (const id of ["risk", "role", "critical"]) byId(id).addEventListener("change", renderBoard);
  byId("search").addEventListener("input", renderBoard);
  byId("edges").addEventListener("change", queueConnectors);
  byId("find-target").addEventListener("click", activateSpotlight);
  byId("target").addEventListener("keydown", event => { if (event.key === "Enter") activateSpotlight(); });
  byId("clear-selection").addEventListener("click", () => {
    selectedBatch = spotlight = drawer = matrixFocus = null;
    byId("target").value = "";
    byId("spotlight-result").textContent = "";
    renderDrawer();
    paintSelection();
  });
  byId("close-inspector").addEventListener("click", () => {
    drawer = null;
    renderDrawer();
    queueMatrix();
    queueConnectors();
  });
  window.addEventListener("resize", () => { queueConnectors(); queueMatrix(); });
  if (window.ResizeObserver) new ResizeObserver(() => { queueConnectors(); queueMatrix(); }).observe(byId("board-stage"));

  byId("matrix-zoom").addEventListener("input", queueMatrix);
  byId("matrix-essential").addEventListener("change", queueMatrix);
  canvas.addEventListener("pointermove", event => highlightCell(matrixPosition(event)));
  canvas.addEventListener("pointerleave", () => highlightCell(null));
  canvas.addEventListener("click", event => openCell(matrixPosition(event)));
  canvas.addEventListener("keydown", event => {
    const position = matrixHover || { row: 0, col: 0 };
    if (!matrix?.order.length) return;
    if (event.key === "Enter" || event.key === " ") {
      openCell(position);
      event.preventDefault();
      return;
    }
    const directions = { ArrowUp: [-1, 0], ArrowDown: [1, 0], ArrowLeft: [0, -1], ArrowRight: [0, 1] };
    const direction = directions[event.key];
    if (!Array.isArray(direction)) return;
    const limit = n => Math.max(0, Math.min(matrix.order.length - 1, n));
    highlightCell({ row: limit(position.row + direction[0]), col: limit(position.col + direction[1]) });
    event.preventDefault();
  });

  byId("edit-batch").addEventListener("change", () => {
    editBatch = Number(byId("edit-batch").value);
    editMember = null;
    if (!spotlight) {
      selectedBatch = editBatch;
      if (drawer?.kind === "batch") {
        drawer = { kind: "batch", index: editBatch };
        renderDrawer();
      }
    }
    renderEditor();
  });
  byId("rename-batch").addEventListener("click", () => {
    plan.batches[editBatch].id = byId("batch-name").value;
    changed();
  });
  byId("create-batch").addEventListener("click", () => {
    const input = byId("new-batch-name");
    const id = input.value.trim() ? input.value : uniqueId("New batch");
    plan.batches.push({ id, members: [] });
    input.value = "";
    editBatch = plan.batches.length - 1;
    editMember = null;
    changed();
  });
  byId("delete-batch").addEventListener("click", () => {
    plan.batches.splice(editBatch, 1);
    editBatch = editMember = null;
    changed();
  });
  byId("split-batch").addEventListener("click", () => {
    const batch = plan.batches[editBatch];
    const split = batch.members.slice(1);
    batch.members = [batch.members[0]];
    delete batch.kind;
    for (const [index, project] of split.entries())
      plan.batches.push({ id: uniqueId(batch.id + "-" + (index + 2)), members: [project] });
    editMember = null;
    changed();
  });
  byId("move-member").addEventListener("click", () => {
    const source = plan.batches[editBatch];
    const target = plan.batches[selectedDestination()];
    target.members.push(...source.members.splice(editMember, 1));
    delete source.kind;
    delete target.kind;
    editMember = null;
    changed();
  });
  byId("merge-batch").addEventListener("click", () => {
    const destination = selectedDestination();
    const target = plan.batches[destination];
    target.members.push(...plan.batches[editBatch].members);
    delete target.kind;
    plan.batches.splice(editBatch, 1);
    editBatch = destination > editBatch ? destination - 1 : destination;
    editMember = null;
    changed();
  });
  byId("reset-plan").addEventListener("click", () => {
    plan = copyPlan();
    editBatch = plan.batches.length ? 0 : null;
    editMember = null;
    changed();
  });
  byId("download-plan").addEventListener("click", () => {
    if (state.errors.length) return;
    const url = URL.createObjectURL(new Blob([JSON.stringify(plan, null, 2) + "\n"], { type: "application/json" }));
    const link = document.createElement("a");
    link.href = url;
    link.download = "edited-plan.json";
    document.body.append(link);
    link.click();
    link.remove();
    setTimeout(() => URL.revokeObjectURL(url), 1000);
  });
  render();
})();
