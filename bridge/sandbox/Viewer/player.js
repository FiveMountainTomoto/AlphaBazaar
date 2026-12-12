/* Replay player. Shared by the static export (inlined) and the lab (served).
   Call BazaarReplay.mount(hostElement, fight) with the JSON the sandbox emits. */
window.BazaarReplay = (function () {
  "use strict";

  const CHIP = { shield: 1, burn: 2, poison: 3, regen: 4 };
  const CHIP_LABEL = { shield: "盾 ", burn: "烧 ", poison: "毒 ", regen: "生 " };

  function el(tag, cls, text) {
    const node = document.createElement(tag);
    if (cls) node.className = cls;
    if (text != null) node.textContent = text;
    return node;
  }

  function sideMarkup(index) {
    const side = el("div", "side side-" + index);
    side.innerHTML =
      '<div class="plate">' +
        '<div class="portrait"></div>' +
        '<div class="who"><div class="nm"></div><div class="hero"></div></div>' +
        '<div class="hpnum"><div><b>0</b> <span></span></div><div class="chips">' +
          '<span class="chip shield">0</span><span class="chip burn">0</span>' +
          '<span class="chip poison">0</span><span class="chip regen">0</span>' +
        '</div></div>' +
      '</div>' +
      '<div class="bar"><div class="fill"></div><div class="shieldbar"></div></div>' +
      '<div class="board"></div>';
    return side;
  }

  function mount(host, fight, lang) {
    host.innerHTML = "";
    // Card labels follow the page language; the tooltip always carries both.
    const label_ = c => (lang === "zh" && c.zh) ? c.zh : c.name;
    const endMs = fight.result.ms;

    const arena = el("div", "arena");
    const floats = el("div", "floats");
    const top = sideMarkup(1);
    const bottom = sideMarkup(0);
    const storm = el("div", "storm");
    const verdict = el("div", "verdict");
    verdict.innerHTML = '<div><div class="big"></div><div class="why"></div></div>';

    // The opponent reads top-down, the player bottom-up, so the player's board
    // sits between the two health rails the way it does on a real table.
    bottom.insertBefore(bottom.querySelector(".board"), bottom.firstChild);
    arena.append(floats, top, el("div", "divider"), bottom, storm, verdict);

    const transport = el("div", "transport");
    const play = el("button", null, "▶ 播放");
    const restart = el("button", null, "↺ 重来");
    const scrub = el("input");
    scrub.type = "range";
    scrub.min = 0;
    scrub.max = endMs;
    scrub.step = 50;
    scrub.value = 0;
    const clock = el("span", "clock", "0.00s");
    const speeds = el("span");
    transport.append(play, restart, scrub, clock, speeds);

    const ledger = el("div", "ledger");
    host.append(arena, transport, ledger);

    const sides = [bottom, top];
    const parts = sides.map(node => ({
      root: node,
      portrait: node.querySelector(".portrait"),
      name: node.querySelector(".nm"),
      hero: node.querySelector(".hero"),
      hp: node.querySelector(".hpnum b"),
      max: node.querySelector(".hpnum span"),
      fill: node.querySelector(".fill"),
      shield: node.querySelector(".shieldbar"),
      board: node.querySelector(".board"),
      chips: {
        shield: node.querySelector(".chip.shield"),
        burn: node.querySelector(".chip.burn"),
        poison: node.querySelector(".chip.poison"),
        regen: node.querySelector(".chip.regen"),
      },
    }));

    fight.sides.forEach((side, s) => {
      const p = parts[s];
      p.name.textContent = side.label;
      p.hero.textContent = side.hero || "";
      p.max.textContent = "/ " + side.maxHp;
      if (side.heroArt) p.portrait.style.backgroundImage = "url(" + side.heroArt + ")";

      if (!side.cards.length) {
        p.board.append(el("div", "empty", "空场"));
      } else {
        for (const c of side.cards) {
          const card = el("div", "card t-" + c.tier + (c.art ? "" : " noart") + (c.cd ? "" : " passive"));
          card.style.width = (52 + 40 * (c.size - 1)) + "px";
          card.dataset.slot = c.slot;
          if (c.art) card.style.backgroundImage = "url(" + c.art + ")";
          card.title = c.name + (c.zh ? " · " + c.zh : "") + " · " + c.tier +
                       (c.ench ? " · " + c.ench : "") +
                       (c.cd ? " · " + (c.cd / 1000) + "s" : "");
          const label = el("div", "label", label_(c));
          if (c.ench) label.append(el("span", "ench", c.ench));
          card.append(label, el("div", "cd"));
          p.board.append(card);
        }
      }

      const section = el("section");
      section.append(el("h2", null, side.label + " 账本"));
      const table = el("table");
      const rows = Object.entries(side.ledger).sort((a, b) => b[1] - a[1]);
      table.innerHTML = rows.length
        ? rows.map(([k, v]) => "<tr><td>" + k + "</td><td>" + v + "</td></tr>").join("")
        : "<tr><td>—</td><td>0</td></tr>";
      section.append(table);
      ledger.append(section);
    });

    // ---- lookups ----
    const frames = fight.frames;
    function poolsAt(ms) {
      let lo = 0, hi = frames.length - 1, best = 0;
      while (lo <= hi) {
        const mid = (lo + hi) >> 1;
        if (frames[mid][0] <= ms) { best = mid; lo = mid + 1; } else hi = mid - 1;
      }
      return frames[best];
    }

    const uses = [[], []];
    for (const e of fight.events) if (e[1] === "use") uses[e[2]].push([e[0], e[3]]);
    function lastUse(side, slot, ms) {
      let t = -1;
      for (const pair of uses[side]) { if (pair[0] > ms) break; if (pair[1] === slot) t = pair[0]; }
      return t;
    }

    function spawn(e) {
      const kind = e[1], side = e[2], slot = e[3], amount = e[4], detail = e[5];
      if (kind === "use" || kind === "crit") {
        const card = parts[side].board.querySelector('.card[data-slot="' + slot + '"]');
        if (card) { card.classList.remove("fire"); void card.offsetWidth; card.classList.add("fire"); }
        return;
      }
      if (!amount) return;
      let cls, text;
      if (kind === "damage" || kind === "unblockable") {
        cls = detail === "burn" ? "burn" : detail === "poison" ? "unblockable"
            : detail === "sandstorm" ? "storm" : "damage";
        text = "-" + amount;
      } else if (kind === "heal" || kind === "shield") { cls = kind; text = "+" + amount; }
      else return;

      const node = el("div", "f " + cls, text);
      const box = parts[side].root.getBoundingClientRect();
      const host = arena.getBoundingClientRect();
      node.style.left = (20 + Math.random() * Math.max(40, box.width - 110)) + "px";
      node.style.top = (box.top - host.top + 24 + Math.random() * 26) + "px";
      floats.append(node);
      setTimeout(() => node.remove(), 1150);
    }

    // ---- render ----
    let t = 0, playing = false, speed = 1, cursor = 0, raf = 0, last = 0;

    function paint(ms) {
      const pools = poolsAt(ms);
      fight.sides.forEach((side, s) => {
        const p = parts[s], base = 1 + s * 5;
        const hp = Math.max(0, pools[base]), sh = pools[base + 1];
        p.hp.textContent = hp;
        p.fill.style.width = Math.min(100, hp / side.maxHp * 100) + "%";
        p.shield.style.width = Math.min(100, sh / side.maxHp * 100) + "%";
        for (const key in CHIP) {
          const v = pools[base + CHIP[key]];
          p.chips[key].textContent = CHIP_LABEL[key] + v;
          p.chips[key].classList.toggle("on", v > 0);
        }
        for (const card of p.board.children) {
          if (!card.dataset.slot) continue;
          const spec = side.cards.find(c => c.slot === +card.dataset.slot);
          if (!spec || !spec.cd) continue;
          const u = lastUse(s, spec.slot, ms);
          const since = u < 0 ? ms : ms - u;
          // Height, not width: the curtain lifts off the bottom of the card.
          card.querySelector(".cd").style.height =
            Math.max(0, 100 - Math.min(100, since / spec.cd * 100)) + "%";
        }
      });

      const warned = ms >= fight.sandstorm.warnMs, started = ms >= fight.sandstorm.startMs;
      storm.className = "storm" + (warned ? " on" : "") + (started ? " hot" : "");
      storm.textContent = started ? "⚡  天  劫  ⚡" : (warned ? "天劫将至" : "");

      const done = ms >= endMs;
      verdict.className = "verdict" + (done ? " on" : "");
      if (done) {
        const w = fight.result.winner;
        const big = verdict.querySelector(".big");
        big.textContent = w === "draw" ? "平 局" : w + "  胜";
        big.style.color = w === "draw" ? "var(--storm)"
          : (w === fight.sides[0].label ? "var(--hp)" : "var(--legendary)");
        verdict.querySelector(".why").textContent =
          fight.result.reason + " · " + (endMs / 1000).toFixed(2) + "s";
      }

      clock.textContent = (ms / 1000).toFixed(2) + "s";
      scrub.value = ms;
    }

    function seek(ms) {
      t = Math.max(0, Math.min(endMs, ms));
      floats.innerHTML = "";
      cursor = 0;
      while (cursor < fight.events.length && fight.events[cursor][0] <= t) cursor++;
      paint(t);
    }

    function step(now) {
      if (!playing) return;
      t = Math.min(endMs, t + Math.min(200, now - last) * speed);
      last = now;
      while (cursor < fight.events.length && fight.events[cursor][0] <= t) spawn(fight.events[cursor++]);
      paint(t);
      if (t >= endMs) { setPlaying(false); return; }
      raf = requestAnimationFrame(step);
    }

    function setPlaying(on) {
      playing = on;
      play.textContent = on ? "⏸ 暂停" : "▶ 播放";
      if (on) { last = performance.now(); raf = requestAnimationFrame(step); }
      else cancelAnimationFrame(raf);
    }

    play.onclick = () => { if (t >= endMs) seek(0); setPlaying(!playing); };
    restart.onclick = () => { seek(0); setPlaying(true); };
    scrub.oninput = ev => { setPlaying(false); seek(+ev.target.value); };

    for (const v of [0.5, 1, 2, 4, 8]) {
      const b = el("button", v === 1 ? "sel" : null, v + "×");
      b.onclick = () => {
        speed = v;
        for (const other of speeds.children) other.className = "";
        b.className = "sel";
      };
      speeds.append(b);
    }

    seek(0);
    return { seek, play: () => setPlaying(true), pause: () => setPlaying(false) };
  }

  return { mount };
})();
