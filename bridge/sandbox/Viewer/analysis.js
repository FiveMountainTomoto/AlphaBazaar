(function () {
  "use strict";
  const d = ANALYSIS, meta = d.meta, summary = d.summary;
  const fmt = value => Number(value).toLocaleString("zh-CN", { maximumFractionDigits: 2 });
  const sec = ms => ms < 0 ? "—" : (ms / 1000).toFixed(2) + " 秒";
  const esc = value => String(value ?? "—").replace(/[&<>"']/g, c => ({"&":"&amp;","<":"&lt;",">":"&gt;",'"':"&quot;","'":"&#39;"}[c]));

  document.getElementById("title").textContent = meta.hero + " · 第 " + meta.rank + " 代表阵容";
  document.getElementById("source").textContent =
    "大巴扎插件终局窗口 " + meta.windowStart + "—" + meta.windowEnd +
    " · " + meta.samples + " 个公共种子 · " + meta.seconds + " 秒";
  const status = document.getElementById("status");
  status.className = "status warn";
  status.textContent = meta.coverageClean && !meta.missingCards
    ? "动作类型已识别；真实回放校准仍须单独过闸" : "存在已知执行缺口";

  const metrics = [
    [fmt(summary.score), "模拟综合分（未校准）"],
    [fmt(summary.offense), "累计输出"],
    [fmt(summary.defense), "累计防御"],
    [summary.variantCount, "实际重跑阵容变体"],
  ];
  document.getElementById("summary").innerHTML = metrics.map(x =>
    '<div class="metric"><b>' + esc(x[0]) + '</b><span>' + x[1] + '</span></div>').join("");

  document.getElementById("legend").innerHTML =
    '<span><i class="swatch" style="background:var(--cyan)"></i>累计输出</span>' +
    '<span><i class="swatch" style="background:var(--gold)"></i>累计防御</span>';

  let graphMode = "interaction";
  let selectedGraphNode = null;
  let graphNodes = [];
  let graphEdges = [];
  drawCurve();
  drawCards();
  drawGraph("interaction");
  drawMatrix("interaction-matrix", d.matrix.interaction, "interaction");
  drawMatrix("synergy-matrix", d.matrix.synergy, "synergy");
  drawEdges();

  document.getElementById("foot").textContent =
    "仅用于当前模拟器内的相对比较；真实战斗回放迁移闸门需单独通过。 · 当前游戏数据指纹：" +
    meta.gameDataSha256 + " · 动作覆盖：" + (meta.coverageClean ? "当前阵容未落入已知缺口" : "存在缺口");

  function drawCurve() {
    const svg = document.getElementById("curve"), rows = d.curve;
    const W = 1000, H = 310, m = {l: 66, r: 24, t: 24, b: 42};
    const maxX = Math.max(...rows.map(x => x.second), 1);
    const maxY = Math.max(...rows.flatMap(x => [x.damage, x.defense]), 1) * 1.06;
    const x = v => m.l + v / maxX * (W - m.l - m.r);
    const y = v => H - m.b - v / maxY * (H - m.t - m.b);
    const path = key => rows.map((row, i) => (i ? "L" : "M") + x(row.second).toFixed(1) + " " + y(row[key]).toFixed(1)).join(" ");
    let html = '<title>累计输出与累计防御曲线</title>';
    for (let i = 0; i <= 4; i++) {
      const value = maxY * i / 4, yy = y(value);
      html += '<line class="grid" x1="'+m.l+'" x2="'+(W-m.r)+'" y1="'+yy+'" y2="'+yy+'"/>';
      html += '<text class="axis" x="'+(m.l-10)+'" y="'+(yy+4)+'" text-anchor="end">'+esc(fmt(Math.round(value)))+'</text>';
    }
    for (let i = 0; i <= 5; i++) {
      const value = maxX * i / 5, xx = x(value);
      html += '<text class="axis" x="'+xx+'" y="'+(H-15)+'" text-anchor="middle">'+value.toFixed(0)+' 秒</text>';
    }
    html += '<path class="series" stroke="var(--cyan)" d="'+path("damage")+'"/>';
    html += '<path class="series" stroke="var(--gold)" d="'+path("defense")+'"/>';
    for (const row of rows.filter((_, i) => i % Math.max(1, Math.ceil(rows.length / 10)) === 0 || _ === rows.at(-1))) {
      html += '<circle class="point" fill="var(--cyan)" cx="'+x(row.second)+'" cy="'+y(row.damage)+'" r="3"><title>'+row.second+' 秒 输出 '+fmt(row.damage)+'</title></circle>';
      html += '<circle class="point" fill="var(--gold)" cx="'+x(row.second)+'" cy="'+y(row.defense)+'" r="3"><title>'+row.second+' 秒 防御 '+fmt(row.defense)+'</title></circle>';
    }
    svg.setAttribute("viewBox", "0 0 " + W + " " + H);
    svg.innerHTML = html;
  }

  function drawCards() {
    const table = document.getElementById("cards");
    table.innerHTML = '<thead><tr><th>槽位</th><th>卡牌</th><th>品质/附魔</th><th>边际贡献</th><th>占整盘</th><th>首次活动</th><th>使用</th><th>因果事件</th><th>观察效果量</th></tr></thead><tbody>' +
      d.cards.map(card => '<tr><td>'+card.slot+'</td><td><span class="card-label">'+(card.art?'<img class="card-thumb" src="'+esc(card.art)+'" alt="">':'')+'<span>'+esc(card.name)+'</span></span></td><td>'+esc(tierName(card.tier)+(card.enchantment?" · "+enchantmentName(card.enchantment):""))+'</td>'+
        '<td class="'+(card.marginal>=0?'positive':'negative')+'">'+fmt(card.marginal)+'</td><td>'+fmt(card.marginalPercent)+'%</td><td>'+sec(card.firstMs)+'</td>'+
        '<td>'+card.useCount+'</td><td>'+card.interactionCount+'</td><td>'+fmt(card.observedAmount)+'</td></tr>').join("") + '</tbody>';
  }

  document.querySelectorAll("[data-graph-mode]").forEach(button => button.addEventListener("click", () => {
    drawGraph(button.dataset.graphMode);
  }));

  function drawGraph(mode) {
    graphMode = mode;
    selectedGraphNode = null;
    document.querySelectorAll("[data-graph-mode]").forEach(button =>
      button.setAttribute("aria-pressed", String(button.dataset.graphMode === mode)));

    const cards = [...d.cards].sort((a, b) => a.slot - b.slot);
    const cardBySlot = new Map(cards.map(card => [Number(card.slot), card]));
    graphNodes = cards.map(card => ({
      id: "card:" + card.slot,
      kind: "card",
      label: card.name,
      card,
      x: 74 + Number(card.slot) * 85,
      y: 70,
      w: Math.max(70, Number(card.size || 1) * 85 - 10),
      h: 132,
    }));

    if (mode === "interaction") {
      const sinkNames = [...new Set(d.edges.filter(edge => Number(edge.targetSlot) < 0)
        .map(edge => edge.target))].sort((a, b) => String(a).localeCompare(String(b), "zh-CN"));
      const columns = Math.max(1, Math.min(5, sinkNames.length));
      const rows = Math.max(1, Math.ceil(sinkNames.length / columns));
      sinkNames.forEach((name, index) => {
        const row = Math.floor(index / columns), column = index % columns;
        const cell = 880 / columns;
        graphNodes.push({
          id: "sink:" + name,
          kind: "sink",
          label: sinkLabel(name),
          rawLabel: name,
          x: 60 + column * cell + Math.max(0, (cell - 142) / 2),
          y: 350 + row * 82,
          w: Math.min(142, cell - 10),
          h: 56,
        });
      });
      graphEdges = d.edges.filter(edge => cardBySlot.has(Number(edge.sourceSlot))).map((edge, index) => ({
        id: "edge:" + index,
        source: "card:" + edge.sourceSlot,
        target: Number(edge.targetSlot) >= 0 ? "card:" + edge.targetSlot : "sink:" + edge.target,
        count: Number(edge.count),
        amount: Number(edge.amount),
        label: edge.kinds,
        details: edge.details,
        firstMs: Number(edge.firstMs),
        sign: 1,
      })).filter(edge => graphNodes.some(node => node.id === edge.target));
      renderGraph(448 + (rows - 1) * 82);
      document.getElementById("graph-legend").innerHTML =
        '<span style="--legend-color:var(--cyan)">箭头：来源实际触发或修改目标</span>' +
        '<span style="--legend-color:var(--gold)">金色节点：玩家/敌方属性池</span>';
    } else {
      const labels = d.matrix.labels;
      graphEdges = [];
      d.matrix.synergy.forEach((row, r) => row.forEach((raw, c) => {
        if (c <= r || Number(raw) === 0) return;
        const from = Number(String(labels[r]).split(":", 1)[0]);
        const to = Number(String(labels[c]).split(":", 1)[0]);
        if (!cardBySlot.has(from) || !cardBySlot.has(to)) return;
        graphEdges.push({
          id: "synergy:" + r + ":" + c,
          source: "card:" + from,
          target: "card:" + to,
          count: 1,
          amount: Number(raw),
          label: "双卡联动",
          details: Number(raw) > 0 ? "超额收益" : "冲突或资源争夺",
          firstMs: -1,
          sign: Math.sign(Number(raw)),
        });
      }));
      renderGraph(255);
      document.getElementById("graph-legend").innerHTML =
        '<span style="--legend-color:var(--green)">绿色：正向超额收益</span>' +
        '<span style="--legend-color:var(--red)">红色：冲突或资源争夺</span>';
    }
    document.getElementById("graph-detail").textContent = "点击物品或效果节点可聚焦它的连接。";
  }

  function renderGraph(height) {
    const svg = document.getElementById("interaction-graph");
    const nodeById = new Map(graphNodes.map(node => [node.id, node]));
    const maxWeight = Math.max(...graphEdges.map(edge => graphMode === "interaction"
      ? Math.log1p(edge.count) : Math.abs(edge.amount)), 1);
    let html = '<title>物品与效果的阵容联动图</title><desc>物品按十格站位排列，可点击节点聚焦连接。</desc>' +
      '<defs><marker id="graph-arrow" viewBox="0 0 10 10" refX="9" refY="5" markerWidth="7" markerHeight="7" orient="auto-start-reverse"><path d="M 0 0 L 10 5 L 0 10 z" fill="var(--cyan)"/></marker></defs>';

    for (let slot = 0; slot < 10; slot++) {
      const x = 74 + slot * 85;
      html += '<rect class="graph-slot-track" x="'+x+'" y="42" width="75" height="165"/>' +
        '<text class="graph-slot-label" x="'+(x+37.5)+'" y="32">'+slot+'</text>';
    }

    graphEdges.forEach((edge, index) => {
      const source = nodeById.get(edge.source), target = nodeById.get(edge.target);
      if (!source || !target) return;
      const weight = graphMode === "interaction" ? Math.log1p(edge.count) : Math.abs(edge.amount);
      const width = 1.1 + 4.4 * weight / maxWeight;
      const path = graphPath(source, target, index);
      const cls = graphMode === "interaction" ? "" : edge.sign >= 0 ? " synergy-positive" : " synergy-negative";
      const arrow = graphMode === "interaction" && edge.source !== edge.target ? ' marker-end="url(#graph-arrow)"' : "";
      const title = graphMode === "interaction"
        ? edge.count + " 次 · 量 " + fmt(edge.amount) + " · 首次 " + sec(edge.firstMs) + " · " + edge.label + " · " + edge.details
        : (edge.amount > 0 ? "+" : "") + fmt(edge.amount) + " · " + edge.details;
      html += '<path class="graph-edge'+cls+'" data-edge-id="'+edge.id+'" data-source="'+edge.source+'" data-target="'+edge.target+'" d="'+path+'" style="stroke-width:'+width.toFixed(2)+'"'+arrow+'><title>'+esc(title)+'</title></path>';
    });

    graphNodes.forEach(node => {
      const label = shorten(node.label, node.w < 100 ? 11 : 18);
      const meta = node.kind === "card"
        ? "槽 " + node.card.slot + " · " + tierName(node.card.tier)
        : "效果/属性池";
      const clipId = "clip-" + node.id.replace(/[^a-z0-9]/gi, "-");
      html += '<g class="graph-node '+node.kind+'-node" data-node-id="'+esc(node.id)+'" transform="translate('+node.x+' '+node.y+')">' +
        '<rect width="'+node.w+'" height="'+node.h+'" rx="5"/>' +
        (node.kind === "card" && node.card.art ? '<clipPath id="'+clipId+'"><rect x="4" y="4" width="'+(node.w-8)+'" height="58" rx="3"/></clipPath><image href="'+esc(node.card.art)+'" x="4" y="4" width="'+(node.w-8)+'" height="58" preserveAspectRatio="xMidYMid slice" clip-path="url(#'+clipId+')"/>' : '') +
        '<text class="node-title" x="'+(node.w/2)+'" y="'+(node.kind === "card" ? 79 : 25)+'" text-anchor="middle">'+esc(label)+'</text>' +
        '<text class="node-meta" x="'+(node.w/2)+'" y="'+(node.kind === "card" ? 101 : 43)+'" text-anchor="middle">'+esc(meta)+'</text>' +
        (node.kind === "card" ? '<text class="node-value" x="'+(node.w/2)+'" y="120" text-anchor="middle">贡献 '+esc(fmt(node.card.marginal))+'</text>' : '') +
        '<title>'+esc((node.rawLabel || node.label) + " · " + meta)+'</title></g>';
    });

    svg.setAttribute("viewBox", "0 0 1000 " + height);
    svg.innerHTML = html;
    svg.querySelectorAll("[data-node-id]").forEach(node => node.addEventListener("click", () => {
      selectedGraphNode = selectedGraphNode === node.dataset.nodeId ? null : node.dataset.nodeId;
      updateGraphFocus();
    }));
  }

  function graphPath(source, target, index) {
    const sx = source.x + source.w / 2, sy = source.y + source.h;
    const tx = target.x + target.w / 2, ty = target.kind === "sink" ? target.y : target.y + target.h;
    if (source.id === target.id) {
      const right = source.x + source.w, midY = source.y + source.h / 2;
      return "M " + right + " " + midY + " C " + (right + 42) + " " + (midY - 46) + ", " + (right + 42) + " " + (midY + 46) + ", " + right + " " + (midY + 9);
    }
    if (target.kind === "sink") {
      const bend = Math.min(target.y - 34, 286 + (index % 5) * 8);
      return "M " + sx + " " + sy + " C " + sx + " " + bend + ", " + tx + " " + bend + ", " + tx + " " + ty;
    }
    const lift = 198 + (index % 6) * 10;
    return "M " + sx + " " + sy + " C " + sx + " " + lift + ", " + tx + " " + lift + ", " + tx + " " + ty;
  }

  function updateGraphFocus() {
    const svg = document.getElementById("interaction-graph");
    const related = new Set([selectedGraphNode]);
    graphEdges.forEach(edge => {
      if (edge.source === selectedGraphNode) related.add(edge.target);
      if (edge.target === selectedGraphNode) related.add(edge.source);
    });
    svg.querySelectorAll("[data-node-id]").forEach(node => {
      node.classList.toggle("is-selected", node.dataset.nodeId === selectedGraphNode);
      node.classList.toggle("is-muted", Boolean(selectedGraphNode) && !related.has(node.dataset.nodeId));
    });
    svg.querySelectorAll("[data-edge-id]").forEach(edge =>
      edge.classList.toggle("is-muted", Boolean(selectedGraphNode)
        && edge.dataset.source !== selectedGraphNode && edge.dataset.target !== selectedGraphNode));

    const detail = document.getElementById("graph-detail");
    if (!selectedGraphNode) {
      detail.textContent = "点击物品或效果节点可聚焦它的连接。";
      return;
    }
    const node = graphNodes.find(item => item.id === selectedGraphNode);
    const outgoing = graphEdges.filter(edge => edge.source === selectedGraphNode);
    const incoming = graphEdges.filter(edge => edge.target === selectedGraphNode);
    if (node.kind === "card") {
      detail.textContent = node.label + "：边际贡献 " + fmt(node.card.marginal) +
        "；发出 " + outgoing.length + " 条，接收 " + incoming.length + " 条连接。";
    } else {
      detail.textContent = node.label + "：接收 " + incoming.length + " 条连接，累计观察量 " +
        fmt(incoming.reduce((sum, edge) => sum + Math.abs(edge.amount), 0)) + "。";
    }
  }

  function shorten(value, limit) {
    const text = String(value ?? "—");
    return text.length > limit ? text.slice(0, Math.max(1, limit - 1)) + "…" : text;
  }

  function tierName(value) {
    return ({Bronze:"青铜", Silver:"白银", Gold:"黄金", Diamond:"钻石", Legendary:"传奇"})[value] || value;
  }

  function enchantmentName(value) {
    return ({Burning:"炽焰", Deadly:"致命", Fiery:"火焰", Frozen:"寒冰", Golden:"黄金", Heavy:"沉重", Icy:"冰霜", Obsidian:"黑曜", Radiant:"辉耀", Restorative:"复原", Shielded:"护盾", Shiny:"闪亮", Toxic:"剧毒", Turbo:"加速"})[value] || value;
  }

  function sinkLabel(value) {
    const labels = {
      shield: "护盾",
      Health: "生命",
      HealthMax: "生命上限",
      HealthRegen: "再生",
      Regen: "再生",
      Burn: "燃烧",
      Poison: "中毒",
      Slow: "减速",
      Freeze: "冻结",
      PercentDamageReduction: "百分比减伤",
      FlatDamageReduction: "固定减伤",
      Tempo: "节奏",
      Rage: "怒气",
    };
    return labels[value] || value;
  }

  function drawMatrix(id, values, kind) {
    const labels = d.matrix.labels;
    const all = values.flat().map(Number);
    const maxAbs = Math.max(...all.map(Math.abs), 1);
    let html = '<table class="matrix"><thead><tr><th>来源 ↓ / 目标 →</th>' + labels.map(x => '<th title="'+esc(x)+'">'+esc(x)+'</th>').join("") + '</tr></thead><tbody>';
    values.forEach((row, r) => {
      html += '<tr><td title="'+esc(labels[r])+'">'+esc(labels[r])+'</td>';
      row.forEach((raw, c) => {
        const value = Number(raw), intensity = Math.min(.72, Math.abs(value) / maxAbs * .72);
        let style = "";
        if (value !== 0) {
          const color = kind === "interaction" ? "93,217,210" : value > 0 ? "121,207,154" : "237,124,120";
          style = ' style="background:rgba('+color+','+intensity.toFixed(3)+')"';
        }
        const cls = kind === "synergy" ? (value > 0 ? " positive" : value < 0 ? " negative" : "") : "";
        html += '<td class="value'+cls+'"'+style+' title="'+esc(labels[r])+' → '+esc(labels[c])+': '+fmt(value)+'">'+(value ? fmt(value) : "·")+'</td>';
      });
      html += '</tr>';
    });
    document.getElementById(id).innerHTML = html + '</tbody></table>';
  }

  function drawEdges() {
    const table = document.getElementById("edges");
    table.innerHTML = '<thead><tr><th>来源</th><th>目标</th><th>事件类型</th><th>次数</th><th>效果量</th><th>首次</th><th>细节</th></tr></thead><tbody>' +
      d.edges.slice(0, 80).map(edge => '<tr><td>'+esc(edge.source)+'</td><td>'+esc(edge.target)+'</td><td>'+esc(edge.kinds)+'</td><td>'+edge.count+'</td><td>'+fmt(edge.amount)+'</td><td>'+sec(edge.firstMs)+'</td><td>'+esc(edge.details)+'</td></tr>').join("") + '</tbody>';
  }
})();
