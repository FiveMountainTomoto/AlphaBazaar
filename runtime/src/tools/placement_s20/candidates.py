"""Deterministic layout candidates aimed at the 2026-12-06 bad-case audit (no torch: imported by improve.py, serve.py,
benchmark.py and badcase_audit.py alike).

  * fill_hole_variants: put stashed items into empty unlocked runs (leading, interior or trailing), uncovered socket
    effects first, then tier + run gain, then the largest footprint;
  * socket_snap_variants: change which item sits on a Stove / Cooler / Music-Note socket (an empty effect socket
    first: a stashed item onto it, or a fielded item anchored on it with the rest repacked; then swaps of the
    covering item with a fielded or stashed item of another kind);
  * augment_layouts: beam layouts first (unchanged order), then up to max_extra of the above, distinct by layout_key.

Nothing here forbids a hole or an empty socket: these are extra candidates, and the simulator (improve.py) or the
critic (serve.py) decides. Every function is pure and deterministic (fixed tie-breaks by socket, piece index, start).
"""
from data import GAP, END, TIERS, layout_key, piece_kind


def valid(s, starts):
    """Every fielded item inside [low, high], none overlapping (a stash is -1)."""
    if starts is None or len(starts) != len(s["pieces"]):
        return False
    taken = set()
    for k, at in enumerate(starts):
        if at < 0:
            continue
        cells = range(at, at + s["pieces"][k]["cells"])
        if at < s["low"] or cells[-1] > s["high"] or taken & set(cells):
            return False
        taken |= set(cells)
    return True


def from_actions(s, actions):
    """Starts from an action list (items, GAP), or None if it does not fit."""
    starts, at = [-1] * len(s["pieces"]), s["low"]
    for a in actions:
        if a == END:
            break
        if a == GAP:
            at += 1
            continue
        if at + s["pieces"][a]["cells"] - 1 > s["high"]:
            return None
        starts[a] = at
        at += s["pieces"][a]["cells"]
    return starts if at - 1 <= s["high"] else None


def tier_of(p):
    return TIERS.index(p["tier"]) if p.get("tier") in TIERS else 0


def gain_of(p):
    return max((abs(x) for x in (p.get("run") or [0])), default=0.0)


def value_of(p):
    """Tier index + run-gain magnitude (how much an item is worth a good socket / a free cell)."""
    return tier_of(p) + gain_of(p)


def occupied(s, starts):
    """{cell: piece index} of the fielded items."""
    out = {}
    for k, at in enumerate(starts):
        if at >= 0:
            for c in range(at, at + s["pieces"][k]["cells"]):
                out[c] = k
    return out


def holes(s, starts):
    """[(run_start, run_len)] of the contiguous empty unlocked runs, left to right."""
    taken = occupied(s, starts)
    runs, start = [], None
    for c in range(s["low"], s["high"] + 2):
        empty = c <= s["high"] and c not in taken
        if empty and start is None:
            start = c
        elif not empty and start is not None:
            runs.append((start, c - start))
            start = None
    return runs


def effect_sockets(s):
    """Sorted distinct sockets of the socket effects inside the unlocked range."""
    return sorted({e["socket"] for e in s.get("effects") or [] if s["low"] <= e["socket"] <= s["high"]})


def canonical_stash(s, starts):
    """Stashed piece indices, one per piece_kind (the lowest index)."""
    out, kinds = [], set()
    for k, at in enumerate(starts):
        if at < 0:
            kind = piece_kind(s["pieces"][k])
            if kind not in kinds:
                kinds.add(kind)
                out.append(k)
    return out


def _distinct(s, starts, layouts, limit, seen=None):
    """Up to limit valid layouts, distinct from starts, from seen and from each other by layout_key (in order)."""
    seen = set(seen or ()) | {layout_key(s, starts)}
    out = []
    for lay in layouts:
        if len(out) >= limit:
            break
        if lay is None or not valid(s, lay):
            continue
        key = layout_key(s, lay)
        if key not in seen:
            seen.add(key)
            out.append(lay)
    return out


# ---------------------------------------------------------------- holes
def _fill_options(s, lay, socks, run, force_kind=None, skip_kind=None):
    """Ranked (key, k, pos) of the canonical stashed pieces that fit into one empty run."""
    run_start, run_len = run
    taken = occupied(s, lay)
    open_socks = [x for x in socks if x not in taken]
    out = []
    for k in canonical_stash(s, lay):
        p = s["pieces"][k]
        kind = piece_kind(p)
        if (force_kind is not None and kind != force_kind) or (skip_kind is not None and kind == skip_kind):
            continue
        c = p["cells"]
        for pos in range(run_start, run_start + run_len - c + 1):
            covers = sum(pos <= x < pos + c for x in open_socks)
            out.append(((-covers, -value_of(p), -c, k, pos), k, pos))
    out.sort()
    return out


def _run_order(s, lay, socks):
    """Empty runs holding an uncovered effect socket first, then the widest, then left to right."""
    return sorted(holes(s, lay), key=lambda r: (-any(r[0] <= x < r[0] + r[1] for x in socks), -r[1], r[0]))


def _greedy_fill(s, starts, socks, first=None):
    """Fill empty runs with stashed pieces until none fits. first: (k, pos) forced as the first placement."""
    lay = list(starts)
    placed = []
    if first is not None:
        lay[first[0]] = first[1]
        placed.append(first)
    while True:
        step = None
        for run in _run_order(s, lay, socks):
            opts = _fill_options(s, lay, socks, run)
            if opts:
                step = opts[0][1:]
                break
        if step is None:
            return lay, placed
        lay[step[0]] = step[1]
        placed.append(step)


def fill_hole_variants(s, starts, max_variants=2):
    """Up to max_variants layouts that put stashed items into empty unlocked runs. Variant 1: greedy full fill.
    Variant 2: the best alternative item (another kind) in the first hole, then greedy; else the single best fill."""
    if max_variants <= 0 or not valid(s, starts) or not canonical_stash(s, starts) or not holes(s, starts):
        return []
    socks = effect_sockets(s)
    full, placed = _greedy_fill(s, starts, socks)
    if not placed:
        return []
    proposals = [full]
    if max_variants > 1:
        k0, pos0 = placed[0]
        first_run = next(r for r in _run_order(s, starts, socks) if r[0] <= pos0 < r[0] + r[1])
        alt = _fill_options(s, starts, socks, first_run, skip_kind=piece_kind(s["pieces"][k0]))
        if alt:
            proposals.append(_greedy_fill(s, starts, socks, first=alt[0][1:])[0])
        if len(placed) > 1:
            single = list(starts)
            single[k0] = pos0
            proposals.append(single)
    return _distinct(s, starts, proposals, max_variants)


# ---------------------------------------------------------------- sockets
def _repack(s, starts, anchor, pos, order):
    """anchor at pos, the pieces of order (left to right) packed from low around it, the rest stashed; None if
    they do not fit in [low, high]."""
    lay = [-1] * len(starts)
    lay[anchor] = pos
    end = pos + s["pieces"][anchor]["cells"] - 1
    if pos < s["low"] or end > s["high"]:
        return None
    at = s["low"]
    for k in order:
        c = s["pieces"][k]["cells"]
        if at <= end and at + c - 1 >= pos:
            at = end + 1
        if at + c - 1 > s["high"]:
            return None
        lay[k] = at
        at += c
    return lay


def _covering(s, k, sock):
    """Starts at which piece k covers socket sock inside [low, high], nearest-left first."""
    c = s["pieces"][k]["cells"]
    return [pos for pos in range(sock, sock - c, -1) if s["low"] <= pos and pos + c - 1 <= s["high"]]


def socket_snap_variants(s, starts, max_variants=2):
    """Up to max_variants layouts that change which item covers a socket effect (only with socket effects)."""
    if max_variants <= 0 or not s.get("effects") or not valid(s, starts):
        return []
    socks = effect_sockets(s)
    if not socks:
        return []
    pieces = s["pieces"]
    taken = occupied(s, starts)
    fielded = sorted((at, k) for k, at in enumerate(starts) if at >= 0)
    field_order = [k for _, k in fielded]
    stash = canonical_stash(s, starts)
    moves = []  # (rank key, layout builder args)
    for sock in socks:
        cur = taken.get(sock)
        if cur is None:
            # Case A: the effect socket is empty.
            for k in stash:
                for pos in _covering(s, k, sock):
                    if all(c not in taken for c in range(pos, pos + pieces[k]["cells"])):
                        lay = list(starts)
                        lay[k] = pos
                        moves.append(((0, -value_of(pieces[k]), -pieces[k]["cells"], 0, sock, k, pos), lay))
            for k in field_order:
                rest = [j for j in field_order if j != k]
                for pos in _covering(s, k, sock):
                    moves.append(((0, -value_of(pieces[k]), -pieces[k]["cells"], 1, sock, k, pos),
                                  ("repack", k, pos, rest)))
            continue
        # Case B: sock is covered by cur; another kind takes it.
        kind_cur = piece_kind(pieces[cur])
        for j in field_order:
            if j == cur or piece_kind(pieces[j]) == kind_cur:
                continue
            gain = value_of(pieces[j]) - value_of(pieces[cur])
            if pieces[j]["cells"] == pieces[cur]["cells"]:
                lay = list(starts)
                lay[j], lay[cur] = starts[cur], starts[j]
                moves.append(((1, -gain, -value_of(pieces[j]), 0, sock, j, starts[cur]), lay))
                continue
            # j is anchored on sock; cur takes j's place in the left-to-right order of the others.
            order = [cur if x == j else x for x in field_order if x != cur]
            for pos in _covering(s, j, sock):
                moves.append(((1, -gain, -value_of(pieces[j]), 1, sock, j, pos), ("repack", j, pos, order)))
        for q in stash:
            if piece_kind(pieces[q]) == kind_cur:
                continue
            gain = value_of(pieces[q]) - value_of(pieces[cur])
            free = set(taken) - set(range(starts[cur], starts[cur] + pieces[cur]["cells"]))
            rest = [x for x in field_order if x != cur]
            for pos in _covering(s, q, sock):
                if all(c not in free for c in range(pos, pos + pieces[q]["cells"])):
                    lay = list(starts)
                    lay[cur], lay[q] = -1, pos
                    moves.append(((1, -gain, -value_of(pieces[q]), 0, sock, q, pos), lay))
                else:
                    moves.append(((1, -gain, -value_of(pieces[q]), 2, sock, q, pos), ("repack", q, pos, rest)))
    moves.sort(key=lambda m: m[0])

    def build(m):
        lay = m[1]
        if isinstance(lay, tuple):
            _, k, pos, order = lay
            return _repack(s, starts, k, pos, order)
        return lay
    return _distinct(s, starts, (build(m) for m in moves), max_variants)


def covered_sockets(s, starts):
    """{effect socket: kind of the covering piece or None}."""
    taken = occupied(s, starts)
    return {x: (piece_kind(s["pieces"][taken[x]]) if x in taken else None) for x in effect_sockets(s)}


# ---------------------------------------------------------------- inference
def augment_layouts(s, layouts, max_extra=4):
    """layouts (beam order, top-1 first, unchanged) + up to max_extra hole-fill / socket-snap variants of the top
    layouts, distinct by layout_key from them and from each other."""
    layouts = list(layouts)
    if not layouts or max_extra <= 0 or not s.get("pieces"):
        return layouts
    fills = fill_hole_variants(s, layouts[0], 2)
    if len(fills) < 2 and len(layouts) > 1:
        fills += fill_hole_variants(s, layouts[1], 2 - len(fills))
    snaps = socket_snap_variants(s, layouts[0], 2) if s.get("effects") else []
    seen = set()
    for lay in layouts:
        try:
            seen.add(layout_key(s, lay))
        except (IndexError, TypeError):
            continue
    return layouts + _distinct(s, layouts[0], fills + snaps, max_extra, seen)
