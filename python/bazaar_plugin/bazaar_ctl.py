"""Drive The Bazaar through the state plugin's command folder.

    python3 bazaar_ctl.py state               # the current state as text
    python3 bazaar_ctl.py pick 2              # take option 2 of the current offer (encounter, item, skill)
    python3 bazaar_ctl.py sell <card id>
    python3 bazaar_ctl.py reroll | exit
    python3 bazaar_ctl.py move <card id> Hand 4    # put a card at socket 4 of the board (or Stash)

Every command waits for the plugin to take it and for the state to settle, then prints the new state.
"""
import json
import os
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import state_text  # noqa: E402

STATE_DIR = os.path.dirname(state_text.STATE)
SIZE_CELLS = {"Small": 1, "Medium": 2, "Large": 3}
# Longest the plugin keeps a move waiting for the board to come to rest (Commands.MaxHold), plus slack.
PLUGIN_HOLD = 20


class Bridge:
    def __init__(self, state_dir: str = STATE_DIR):
        self.dir = state_dir
        self.cmd_dir = os.path.join(state_dir, "cmd")
        # send() returns once no new snapshot has come for this long (Pacer makes it shorter: it waits for the
        # screen itself, and a move's local part shows in the next 0.5 s poll).
        self.quiet = 1.5

    # --- reading -------------------------------------------------------------------------
    def state(self) -> dict:
        for attempt in range(10):
            try:
                with open(os.path.join(self.dir, "state.json"), encoding="utf-8") as f:
                    return json.load(f)
            except (FileNotFoundError, PermissionError, json.JSONDecodeError, OSError):
                # Windows: the plugin replaces state.json atomically (File.Replace), so a reader can hit
                # a transient "Permission denied" while the replacement is in flight. Retry, don't crash.
                if attempt == 9:
                    raise
                time.sleep(0.1)

    def seq(self) -> int:
        try:
            return self.state().get("seq", 0)
        except (FileNotFoundError, json.JSONDecodeError):
            return 0

    def wait_settled(self, after_seq: int, timeout: float = 20, quiet: float = 1.5) -> dict:
        """Wait for a snapshot newer than after_seq, then until none arrives for `quiet` seconds."""
        deadline = time.time() + timeout
        last, last_change = self.seq(), time.time()
        while time.time() < deadline:
            time.sleep(0.2)
            current = self.seq()
            if current != last:
                last, last_change = current, time.time()
            elif current > after_seq and time.time() - last_change >= quiet:
                break
        return self.state()

    # --- commands ------------------------------------------------------------------------
    # Commands are spaced out like a player's: never closer than this. (The "attempted an action before combat has
    # finished" popup, HTTP 429, came from a repeated move: see autoplay.Bot.moved.)
    MIN_GAP = 1.0
    _last_sent = 0.0

    def send(self, op: str, timeout: float = 20, **fields) -> dict:
        """Queue one command, wait for the plugin's verdict, then for the state to settle."""
        wait = Bridge._last_sent + Bridge.MIN_GAP - time.time()
        if wait > 0:
            time.sleep(wait)
        Bridge._last_sent = time.time()
        os.makedirs(self.cmd_dir, exist_ok=True)
        before = self.seq()
        command_id = f"{time.time_ns()}"
        tmp = os.path.join(self.cmd_dir, command_id + ".tmp")
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump({"op": op, **fields}, f)
        os.replace(tmp, os.path.join(self.cmd_dir, command_id + ".json"))
        # The plugin holds a move until the board is at rest (cards dealt, flipped and flown), up to 15 s.
        result = self._result(command_id, timeout + PLUGIN_HOLD)
        if result.get("status") != "sent":
            raise RuntimeError(f"{op} failed: {result}")
        return self.wait_settled(before, timeout, self.quiet)

    def click(self, text: str, index: int = 0, settle: bool = True) -> dict:
        """Click a visible UI label (menus the server does not know about: Resume, Continue...)."""
        if settle:
            return self.send("click_text", text=text, index=index)
        self._queue("click_text", text=text, index=index)
        return {}

    def ui(self) -> list[dict]:
        """Every visible label and whether a click reaches a button."""
        self._queue("ui_list")
        time.sleep(0.5)
        with open(os.path.join(self.dir, "ui.json"), encoding="utf-8") as f:
            return json.load(f)

    def heroes(self) -> dict:
        """Heroes for the next run: {selected, random, owned: [hero ids]}."""
        self._queue("hero_list")
        with open(os.path.join(self.dir, "heroes.json"), encoding="utf-8") as f:
            return json.load(f)

    def select_hero(self, hero: str) -> str:
        """Choose an owned hero for the next run; returns the hero now selected.
        The plugin refuses a hero the account does not own rather than open its unlock (purchase) screen."""
        self._queue("select_hero", hero=hero)
        time.sleep(1)
        return self.heroes().get("selected")

    def _queue(self, op: str, **fields) -> dict:
        os.makedirs(self.cmd_dir, exist_ok=True)
        command_id = f"{time.time_ns()}"
        tmp = os.path.join(self.cmd_dir, command_id + ".tmp")
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump({"op": op, **fields}, f)
        os.replace(tmp, os.path.join(self.cmd_dir, command_id + ".json"))
        result = self._result(command_id, 20)
        if result.get("status") != "sent":
            raise RuntimeError(f"{op} failed: {result}")
        return result

    def _result(self, command_id: str, timeout: float) -> dict:
        path = os.path.join(self.dir, "results.jsonl")
        deadline = time.time() + timeout
        while time.time() < deadline:
            if os.path.exists(path):
                with open(path, encoding="utf-8") as f:
                    for line in f:
                        try:
                            row = json.loads(line)
                        except ValueError:
                            continue
                        if row.get("id") == command_id:
                            return row
            time.sleep(0.1)
        raise TimeoutError(f"plugin never took command {command_id} (game closed, or Cmd busy)")

    # --- conveniences --------------------------------------------------------------------
    def offers(self, state: dict | None = None) -> list[dict]:
        state = state or self.state()
        cards = {c["id"]: c for c in state.get("cards") or []}
        return [cards[i] for i in (state.get("state") or {}).get("selection") or [] if i in cards]

    def pick(self, index: int, section: str | None = None) -> dict:
        """Take offer number `index` (1-based) the way its kind needs."""
        state = self.state()
        card = self.offers(state)[index - 1]
        if card["type"] == "Item":
            placement = free_slot(state, card, section)
            if placement is None:
                raise RuntimeError(f"no room for {card.get('name')} ({card['size']})")
            where, sockets = placement
            return self.send("select_item", id=card["id"], section=where, sockets=sockets)
        if card["type"] == "Skill":
            return self.send("select_skill", id=card["id"])
        return self.send("select_encounter", id=card["id"])


class Pacer:
    """Human pacing for a bot's moves. The plugin already holds each move until the board is at rest; on top of
    that a person looks at a new page before acting and takes a moment between the moves of one plan.

    pace "human" (the default for drive.py): decide only once the screen is still (wait_still: settled.json from the
    plugin), and before a decision's first move wait for it again, then "think" 1-3 s (median about 1.5 s), drawn from a
    right-skewed gamma that grows with the number of offers and is longer on shops, events, loot and level-ups (up to
    4 s); between moves of one batch (a layout, sell-then-buy) 0.8-1.5 s; act no sooner than 1-1.5 s (random) after a
    page change. Commands are never closer than Bridge.MIN_GAP (1 s). pace "fast": none of this (the plugin's hold and
    MIN_GAP still apply). 10-26 the user found 2-9 s thinking too slow to watch.
    before() returns the waits it made, for the run log."""

    MANY = ("Encounter", "LevelUp", "Loot", "Pedestal")

    def __init__(self, bridge: Bridge, pace: str = "human", seed: int | None = None):
        import random
        self.br = bridge
        self.pace = pace
        self.rng = random.Random(seed)
        if pace == "human":
            self.br.quiet = 0.6  # the gaps are the pacer's; 1.5 s of state quiet on top made batch moves ~3.5 s apart

    def visual(self) -> dict:
        try:
            with open(os.path.join(self.br.dir, "settled.json"), encoding="utf-8") as f:
                return json.load(f)
        except (FileNotFoundError, json.JSONDecodeError):
            return {}

    def wait_still(self, hold: float = 0.3, timeout: float = 15) -> float:
        """Until the plugin reports the board at rest for `hold` seconds (or `timeout`); returns the time waited."""
        start = time.time()
        while time.time() - start < timeout:
            v = self.visual()
            if not v:
                break  # an old plugin without settled.json: its own hold still applies
            if v.get("settled") and time.time() * 1000 - (v.get("since") or 0) >= hold * 1000:
                break
            time.sleep(0.1)
        return time.time() - start

    def think_time(self, state: dict) -> float:
        page = (state.get("state") or {}).get("name")
        offers = len((state.get("state") or {}).get("selection") or [])
        many = page in self.MANY
        scale = (0.22 + 0.03 * offers) * (1.45 if many else 1.0)
        return min(4.0 if many else 3.0, 0.9 + self.rng.gammavariate(2.0, scale))

    def gap_time(self) -> float:
        return 0.8 + 0.7 * self.rng.betavariate(2.0, 2.5)

    def before(self, first: bool) -> dict:
        """Wait before one command: `first` is the first move of a decision, otherwise one more move of the same batch."""
        if self.pace != "human":
            return {}
        waits = {"settle_s": round(self.wait_still(), 2)}
        if first:
            delay = self.think_time(self.br.state())
            waits["think_s"] = round(delay, 2)
        else:
            delay = self.gap_time()
            waits["gap_s"] = round(delay, 2)
        time.sleep(delay)
        page_since = self.visual().get("page_since")
        if page_since:
            late = self.rng.uniform(1.0, 1.5) - (time.time() - page_since / 1000)
            if late > 0:
                time.sleep(late)
                waits["page_wait_s"] = round(late, 2)
        return waits


def board_sockets(state: dict) -> list[int]:
    """Unlocked board sockets: 2 + 2 per level, centred in the ten-socket row."""
    level = ((state.get("player") or {}).get("attributes") or {}).get("Level") or 1
    cells = min(10, 2 + 2 * level)
    start = (10 - cells) // 2
    return list(range(start, start + cells))


def occupied(state: dict, section: str) -> set[int]:
    taken = set()
    for card in state.get("cards") or []:
        if card.get("owner") != "player" or card.get("section") != section or not card.get("socket"):
            continue
        # SocketEffect cards are bonuses printed on a board cell: items sit on top of them and they never move
        if card.get("type") not in (None, "Item"):
            continue
        first = int(card["socket"].split("_")[-1])
        taken.update(range(first, first + SIZE_CELLS.get(card.get("size"), 1)))
    return taken


def free_slot(state: dict, card: dict, section: str | None = None) -> tuple[str, list[int]] | None:
    """First place the card fits: the board, then the stash (unless a section is forced)."""
    cells = SIZE_CELLS.get(card.get("size"), 1)
    for where in ([section] if section else ["Hand", "Stash"]):
        allowed = board_sockets(state) if where == "Hand" else list(range(10))
        taken = occupied(state, where)
        for first in allowed:
            span = list(range(first, first + cells))
            if all(s in allowed and s not in taken for s in span):
                return where, span
    return None


def main():
    bridge = Bridge()
    args = sys.argv[1:] or ["state"]
    verb = args[0]
    if verb == "state":
        new = bridge.state()
    elif verb == "pick":
        new = bridge.pick(int(args[1]), args[2] if len(args) > 2 else None)
    elif verb in ("reroll", "exit"):
        new = bridge.send(verb)
    elif verb == "ui":
        for row in bridge.ui():
            print(("[按钮] " if row["clickable"] else "       ") + row["text"].replace("\n", " ")[:80])
        return
    elif verb == "click":
        bridge.click(" ".join(args[1:]), settle=False)
        time.sleep(3)
        new = bridge.state()
    elif verb == "sell":
        new = bridge.send("sell", id=args[1])
    elif verb == "move":
        state = bridge.state()
        card = next(c for c in state["cards"] if c["id"] == args[1])
        first = int(args[3])
        span = list(range(first, first + SIZE_CELLS.get(card["size"], 1)))
        new = bridge.send("move", id=args[1], section=args[2], sockets=span)
    else:
        sys.exit(__doc__)
    templates = state_text.Templates(state_text.latest_gamedata())
    print(state_text.to_text(state_text.enrich(new, templates)))


if __name__ == "__main__":
    main()
