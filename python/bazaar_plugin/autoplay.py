"""Play The Bazaar through the plugin with a simple randomized policy, to collect real runs.

    python3 autoplay.py --steps 200 --seed 1      # play until 200 decisions or the run ends
    python3 autoplay.py --runs 3                  # finish the current run, then start new ones
    python3 autoplay.py --runs 8 --heroes all     # new runs rotate through every owned hero
    python3 autoplay.py --runs 4 --capture --sell-prob 0.6   # also sell a board item at some merchants

The policy only has to keep the run moving and see many kinds of choices; it is not trying to
win. With --explore (default 0.7) it prefers the encounter or event branch seen least often in
all recordings so far, so rare events come up instead of the same few again. Every decision goes to decisions.jsonl next to the plugin's state files, with the state
sequence it was made from, so the recording can be lined up with states.jsonl and messages.jsonl.
"""
import argparse
import collections
import glob
import json
import os
import random
import sys
import time

sys.path.insert(0, os.path.dirname(os.path.abspath(__file__)))
import bazaar_ctl  # noqa: E402

FIGHTS = ("Combat", "PVPCombat")
OFFER_PAGES = ("Encounter", "Loot", "LevelUp", "Pedestal")
ENCOUNTER_TYPES = ("EventEncounter", "EncounterStep", "PvpEncounter", "CombatEncounter", "PedestalEncounter")
# Menu buttons the bot may press. Anything that could spend real money is simply not in here.
MENU_BUTTONS = ["Resume", "Continue", "Play", "Ready", "Normal", "Skip", "Ok", "OK", "Done", "Collect", "Next"]


RECORDINGS = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "..", ".cache", "bazaar_plugin", "recordings")


class Bot:
    def __init__(self, seed: int, explore: float = 0.7, linger: float = 0, sell_prob: float = 0):
        self.br = bazaar_ctl.Bridge()
        # With --sell-prob: on a merchant's page, once per visit, sell one random board item with this chance
        # (labelled sales for the video teacher; off by default, the bot otherwise only buys).
        self.sell_prob = sell_prob
        self._sold_at = None
        self.linger = linger  # with --capture: seconds to stay on each new page, so it gets photographed
        self._lingered = None
        self.rng = random.Random(seed)
        self.explore = explore
        self.log_path = os.path.join(self.br.dir, "decisions.jsonl")
        # How often each encounter and event branch has been offered, over every recording.
        self.seen = collections.Counter()
        for path in glob.glob(os.path.join(RECORDINGS, "*", "decisions.jsonl")) + [self.log_path]:
            if os.path.exists(path):
                with open(path, encoding="utf-8") as f:
                    for line in f:
                        row = json.loads(line)
                        self.seen.update(row.get("of") or ([row["name"]] if row.get("action") == "take_step" else []))

    def rarest(self, options: list[dict]) -> dict:
        """Usually the option offered least often so far; otherwise any."""
        if self.rng.random() >= self.explore:
            return self.rng.choice(options)
        low = min(self.seen[o.get("name")] for o in options)
        return self.rng.choice([o for o in options if self.seen[o.get("name")] == low])

    def log(self, state: dict, action: str, **detail):
        row = {"t": time.time(), "seq": state.get("seq"), "day": (state.get("run") or {}).get("day"),
               "hour": (state.get("run") or {}).get("hour"), "page": (state.get("state") or {}).get("name"),
               "action": action, **detail}
        with open(self.log_path, "a", encoding="utf-8") as f:
            f.write(json.dumps(row, ensure_ascii=False) + "\n")
        print(f"[{row['day']}/{row['hour']} {row['page']}] {action} {detail}")

    # --- one decision --------------------------------------------------------------------
    def step(self) -> bool:
        """Make one move. False when the run is over or nothing could be done."""
        s = self.br.state()
        page = (s.get("state") or {}).get("name")
        if page in ("EndRunVictory", "EndRunDefeat"):
            self.log(s, "run_over")
            return False
        if page in FIGHTS:
            return self.leave_fight(s)
        key = (page, (s.get("run") or {}).get("day"), (s.get("run") or {}).get("hour"), len(self.br.offers(s)))
        if self.linger and key != self._lingered:
            self._lingered = key
            time.sleep(self.linger)
            s = self.br.state()
            page = (s.get("state") or {}).get("name")
        offers = self.br.offers(s)
        for _ in range(10):  # a page's options spawn a moment after the page itself
            if offers or page not in ("Choice",) + OFFER_PAGES:
                break
            time.sleep(0.5)
            s = self.br.state()
            page, offers = (s.get("state") or {}).get("name"), self.br.offers(s)
        if page == "Choice" and not offers:
            self.log(s, "no_options")
            return False
        if page == "Choice":
            self.seen.update(o.get("name") for o in offers)
            pick = offers.index(self.rarest(offers))
            fights = [i for i, o in enumerate(offers) if o["type"] == "CombatEncounter"]
            if fights:
                # The weakest monster (lowest tier) is the one the bot can beat, which is the
                # only way loot ever gets recorded.
                order = ["Bronze", "Silver", "Gold", "Diamond", "Legendary"]
                pick = min(fights, key=lambda i: order.index(offers[i].get("tier")) if offers[i].get("tier") in order else 9)
            self.log(s, "choose", option=pick + 1, of=[o.get("name") for o in offers])
            return self.moved(s, lambda: self.br.pick(pick + 1))
        if page in OFFER_PAGES:
            return self.handle_offers(s, page, offers)
        self.log(s, "unknown_page", app_state=s.get("app_state"))
        return False

    def handle_offers(self, s: dict, page: str, offers: list[dict]) -> bool:
        gold = ((s.get("player") or {}).get("attributes") or {}).get("Gold") or 0
        steps = [o for o in offers if o["type"] in ENCOUNTER_TYPES]
        if steps:  # an event's branches or a level-up's rewards
            self.seen.update(o.get("name") for o in steps)
            # A branch can cost gold (Gumball Machine: 1 a gumball); with none affordable, or when the
            # pick did nothing, leave the event (live: picking the unaffordable one again did nothing).
            affordable = [o for o in steps if ((o.get("attributes") or {}).get("BuyPrice") or 0) <= gold]
            if affordable:
                pick = self.rarest(affordable)
                self.log(s, "take_step", name=pick.get("name"), of=[o.get("name") for o in steps])
                if self.moved(s, lambda: self.br.send("select_encounter", id=pick["id"])):
                    return True
            self.log(s, "leave")
            return self.moved(s, lambda: self.br.send("exit"))
        if page == "Pedestal":
            board = [c for c in s["cards"] if c.get("owner") == "player" and c.get("section") == "Hand"]
            if board:
                pick = self.rng.choice(board)
                self.log(s, "pedestal", name=pick.get("name"))
                if self.moved(s, lambda: self.br.send("pedestal", id=pick["id"])):
                    return True
        if page == "Encounter" and self.sell(s):
            return True
        affordable = [o for o in offers if ((o.get("attributes") or {}).get("BuyPrice") or 0) <= gold]
        self.rng.shuffle(affordable)
        for offer in affordable:
            if offer["type"] == "Skill":
                self.log(s, "take_skill", name=offer.get("name"), price=(offer.get("attributes") or {}).get("BuyPrice"))
                if self.moved(s, lambda: self.br.send("select_skill", id=offer["id"])):
                    return True
            elif offer["type"] == "Item" and bazaar_ctl.free_slot(s, offer):
                where, sockets = bazaar_ctl.free_slot(s, offer)
                price = (offer.get("attributes") or {}).get("BuyPrice") or 0
                if where == "Stash" and price > 0 and gold < 15:
                    continue  # items in the stash do not fight; only spare gold goes there
                self.log(s, "take_item", name=offer.get("name"), price=(offer.get("attributes") or {}).get("BuyPrice"),
                         section=where, sockets=sockets)
                if self.moved(s, lambda: self.br.send("select_item", id=offer["id"], section=where, sockets=sockets)):
                    return True
        reroll = (s.get("state") or {}).get("reroll_cost")
        remaining = (s.get("state") or {}).get("rerolls_remaining")
        if reroll is not None and reroll <= gold - 4 and remaining != 0 and self.rng.random() < 0.3:
            self.log(s, "reroll", cost=reroll)
            if self.moved(s, lambda: self.br.send("reroll")):
                return True
        self.log(s, "leave")
        return self.moved(s, lambda: self.br.send("exit"))

    def sell(self, s: dict) -> bool:
        """With --sell-prob, sell one board item (not the stash: a sale there is not on screen) once per merchant visit,
        keeping at least one item on the board. True when the sale went through."""
        visit = ((s.get("run") or {}).get("day"), (s.get("run") or {}).get("hour"), (s.get("state") or {}).get("encounter_id"))
        if not self.sell_prob or visit == self._sold_at:
            return False
        self._sold_at = visit
        board = [c for c in s.get("cards") or [] if c.get("owner") == "player" and c.get("section") == "Hand" and c.get("type") == "Item"]
        if len(board) < 2 or self.rng.random() >= self.sell_prob:
            return False
        pick = self.rng.choice(board)
        self.log(s, "sell", name=pick.get("name"), id=pick["id"], section="Hand", socket=pick.get("socket"),
                 price=(pick.get("attributes") or {}).get("SellPrice"),
                 gold=((s.get("player") or {}).get("attributes") or {}).get("Gold"))
        if not self.moved(s, lambda: self.br.send("sell", id=pick["id"])):
            return False
        time.sleep(self.linger)  # with --capture: let the board settle and be photographed before the next move
        return True

    def leave_fight(self, s: dict) -> bool:
        """Let the fight play out; once the client shows the post-fight screen (ReplayState),
        press its Continue, which plays the post-fight update locally."""
        self.log(s, "wait_fight")
        deadline = time.time() + 300
        while time.time() < deadline:
            now = self.br.state()
            if (now.get("state") or {}).get("name") not in FIGHTS:
                return True
            if now.get("app_state") == "ReplayState":
                # Once, then give the client time to play the post-fight update: resending at
                # once is what drew "attempted an action before combat has finished" (HTTP 429).
                time.sleep(2)
                try:
                    self.br.send("exit", timeout=15)
                except (RuntimeError, TimeoutError):
                    pass
                time.sleep(3)
                continue
            time.sleep(3)
        self.log(s, "fight_stuck", app_state=self.br.state().get("app_state"))
        return False

    def moved(self, s: dict, action) -> bool:
        """Run a command; True if the state afterwards differs from before."""
        try:
            after = action()
        except (RuntimeError, TimeoutError) as error:
            self.log(s, "command_failed", error=str(error))
            return False
        changed = _essence(after) != _essence(s)
        # Some commands take the server seconds (choosing the PvP opponent: 2 s), while the
        # client keeps writing small snapshots, so "settled" can come before the answer. Judged
        # too soon, the move was repeated, and the repeat landed after the fight had begun: HTTP
        # 429, which the client shows as "attempted an action before combat has finished".
        deadline = time.time() + 10
        while not changed and time.time() < deadline:
            time.sleep(0.5)
            after = self.br.state()
            changed = _essence(after) != _essence(s)
        if not changed:
            self.log(s, "no_effect")
        return changed

    # --- menus ---------------------------------------------------------------------------
    def press_menu(self) -> bool:
        try:
            labels = [r["text"] for r in self.br.ui() if r["clickable"]]
        except (RuntimeError, TimeoutError, OSError, ValueError) as exc:
            print(f"[menu] ui_list failed (retryable): {exc}", flush=True)
            time.sleep(2)
            return False
        for wanted in MENU_BUTTONS:
            if wanted in labels:
                print(f"[menu] {wanted}", flush=True)
                try:
                    self.br.click(wanted, settle=False)
                except (RuntimeError, TimeoutError, OSError, ValueError) as exc:
                    print(f"[menu] click {wanted} missed during transition: {exc}", flush=True)
                    time.sleep(2)
                    return False
                time.sleep(4)
                return True
        return False


def _essence(state: dict) -> str:
    """What counts as progress: page, hour, gold, offers and where the player's cards are."""
    player_cards = sorted((c["id"], c.get("section"), c.get("socket")) for c in state.get("cards") or []
                          if c.get("owner") == "player")
    return json.dumps([state.get("state"), (state.get("run") or {}).get("hour"),
                       ((state.get("player") or {}).get("attributes") or {}).get("Gold"), player_cards])


def run_init_info(state_dir: str) -> dict:
    """Latest NetMessageRunInitialized payload from messages.jsonl ({RunId, PlayMode, BuildId, ...}) or {}."""
    msg_path = os.path.join(state_dir, "messages.jsonl")
    found = {}
    if os.path.exists(msg_path):
        try:
            with open(msg_path, encoding="utf-8", errors="ignore") as f:
                for line in f:
                    if "NetMessageRunInitialized" in line:
                        m = json.loads(line)
                        if m.get("type") == "NetMessageRunInitialized" and isinstance(m.get("data"), dict):
                            found = m["data"]
        except (OSError, ValueError):
            pass
    return found


def play_mode(state_dir: str, state: dict) -> str | None:
    """Authoritative PlayMode: the latest NetMessageRunInitialized in messages.jsonl (NetMessageGameStateSync omits
    PlayMode, leaving Data.Run.PlayMode at enum default 0 = Unranked even on Ranked runs), else state['run']."""
    return run_init_info(state_dir).get("PlayMode") or (state.get("run") or {}).get("play_mode")


def new_run(bot: Bot, hero: str | None = None, mode: str = "Unranked") -> bool:
    """From the end-of-run screens back to the menu, then start a `mode` ('Unranked' or 'Ranked') run as `hero`."""
    if mode not in ("Unranked", "Ranked"):
        raise ValueError(f"unsupported mode: {mode}")
    mode_button = "Normal" if mode == "Unranked" else "Ranked"
    if not wait_for_menu(bot, mode_button=mode_button):
        print(f"never reached the play menu (looking for Ready + {mode_button})", flush=True)
        return False
    import game  # noqa: PLC0415 - only needed between runs
    game.save_recording()
    if hero:
        chosen = None
        for attempt in range(3):
            try:
                chosen = bot.br.select_hero(hero)
                break
            except (RuntimeError, TimeoutError, OSError, ValueError) as exc:
                print(f"select_hero({hero}) retry {attempt + 1}: {exc}", flush=True)
                time.sleep(2)
        if (chosen or "").lower() != hero.lower():
            print(f"could not choose {hero} (selected: {chosen})", flush=True)
            return False
        print(f"hero: {chosen}", flush=True)
    for attempt in range(3):
        try:
            before_labels = {r["text"] for r in bot.br.ui() if r["clickable"]}
            bot.br.click(mode_button, settle=False)
            time.sleep(2)
            after_labels = [r["text"] for r in bot.br.ui() if r["clickable"]]
            break
        except (RuntimeError, TimeoutError, OSError, ValueError) as exc:
            print(f"click({mode_button}) retry {attempt + 1}: {exc}", flush=True)
            if attempt == 2:
                return False
            time.sleep(2)
    if "Ready" not in after_labels:
        print(f"refusing: Ready not visible after clicking {mode_button} (labels={after_labels})", flush=True)
        return False
    new_labels = [lbl for lbl in after_labels if lbl not in before_labels]
    paid_words = ("purchase", "buy", "unlock", "spend", "gems")
    if any(any(w in lbl.lower() for w in paid_words) for lbl in new_labels):
        print(f"refusing: possible purchase prompt after clicking {mode_button} (new_labels={new_labels})", flush=True)
        return False
    for attempt in range(3):
        try:
            bot.br.click("Ready", settle=False)
            break
        except (RuntimeError, TimeoutError, OSError, ValueError) as exc:
            print(f"click(Ready) retry {attempt + 1}: {exc}", flush=True)
            if attempt == 2:
                return False
            time.sleep(2)
    for _ in range(90):
        if os.path.exists(os.path.join(bot.br.dir, "state.json")):
            time.sleep(4)
            try:
                state = bot.br.state()
            except (FileNotFoundError, json.JSONDecodeError, OSError):
                continue
            if (state.get("state") or {}).get("name") in ("EndRunVictory", "EndRunDefeat"):
                continue  # the last run's end screen, written again before the new run started
            run = state.get("run") or {}
            actual_mode = play_mode(bot.br.dir, state)
            if actual_mode != mode:
                print(f"refusing to play a {actual_mode} run (expected {mode})", flush=True)
                return False
            print(f"new run: {run} (authoritative play_mode={actual_mode})", flush=True)
            return True
        time.sleep(1)
    print("new run never started", flush=True)
    return False


def in_run(bot: Bot) -> bool:
    """A run is going on (not over, not the main menu)."""
    try:
        page = (bot.br.state().get("state") or {}).get("name")
    except (FileNotFoundError, json.JSONDecodeError):
        return False
    return page not in (None, "EndRunVictory", "EndRunDefeat")


def wait_for_menu(bot: Bot, mode_button: str | None = None) -> bool:
    """Click through the end-of-run screens (incl. Ranked rank/chest screens) until the hero select menu shows.
    Tolerates transient click_text/ui_list failures when a button fades out mid-transition."""
    end_buttons = ("Continue", "Collect", "Next", "Skip", "Done", "OK", "Ok", "Play")
    for _ in range(45):
        try:
            labels = [r["text"] for r in bot.br.ui() if r["clickable"]]
        except (RuntimeError, TimeoutError, OSError, ValueError) as exc:
            print(f"[end-menu] ui_list retry: {exc}", flush=True)
            time.sleep(2)
            continue
        menu_ok = "Ready" in labels and ((mode_button in labels) if mode_button else ("Normal" in labels or "Ranked" in labels))
        if menu_ok:
            return True
        clicked = next((b for b in end_buttons if b in labels), None)
        if clicked:
            print(f"[end-menu] {clicked}", flush=True)
            try:
                bot.br.click(clicked, settle=False)
            except (RuntimeError, TimeoutError, OSError, ValueError) as exc:
                # Button disappeared between ui_list and click_text (animation/screen transition): re-poll instead of crashing.
                print(f"[end-menu] {clicked} vanished mid-transition (retrying): {exc}", flush=True)
                time.sleep(2)
                continue
            time.sleep(4)
        else:
            time.sleep(3)
    return False


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--steps", type=int, default=50, help="decisions per run at most")
    parser.add_argument("--runs", type=int, default=1, help="runs to play; after the first, new Normal runs")
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument("--explore", type=float, default=0.7, help="chance of taking the least-seen option")
    parser.add_argument("--heroes", help="new runs rotate through these (comma list), or 'all' owned heroes")
    parser.add_argument("--sell-prob", type=float, default=0,
                        help="on a merchant's page, chance of selling one board item first (default 0: never sell)")
    parser.add_argument("--capture", action="store_true",
                        help="also save labelled screenshots (shots/: each card's box and template id)")
    args = parser.parse_args()
    bot = Bot(args.seed, args.explore, linger=6 if args.capture else 0, sell_prob=args.sell_prob)
    heroes = [h for h in (args.heroes or "").split(",") if h]
    flag = os.path.join(bot.br.dir, "autoplay.flag")
    open(flag, "w").close()  # tells the plugin nobody is at the screen: no hover pauses
    capture = os.path.join(bot.br.dir, "capture.flag")
    if args.capture:
        open(capture, "w").close()
    try:
        # Count finished runs, not attempts: a run that gets stuck is retried, and three stuck
        # attempts in a row end the batch instead of using up the remaining runs on the same screen.
        done = stuck = 0
        while done < args.runs:
            if not in_run(bot):
                if heroes == ["all"]:
                    wait_for_menu(bot)
                    heroes = bot.br.heroes().get("owned") or []
                    print(f"owned heroes: {heroes}")
                if not new_run(bot, heroes[done % len(heroes)] if heroes else None):
                    break
            if play(bot, args.steps):
                done, stuck = done + 1, 0
            else:
                stuck += 1
                if stuck >= 3:
                    print(f"stuck {stuck} times in a row on the same run; stopping after {done} runs")
                    break
    finally:
        for path in (flag, capture):
            if os.path.exists(path):
                os.remove(path)


def play(bot: Bot, steps: int) -> bool:
    """Plays the current run on. True when it ended (or used up its steps), False when stuck."""
    failures = 0
    for _ in range(steps):
        if bot.step():
            failures = 0
            continue
        page = ((bot.br.state().get("state") or {}).get("name"))
        if page in ("EndRunVictory", "EndRunDefeat"):
            return True
        failures += 1
        if failures >= 3 and not bot.press_menu():
            print("stuck: no move and no known menu button")
            return False
    return True


if __name__ == "__main__":
    main()
