"""The champion policy plays The Bazaar live, through the state plugin and the live bridge.

    .cache/rl_venv/bin/python tools/live_rl/drive.py --runs 1             # play one new Normal (unranked) Vanessa run
    .cache/rl_venv/bin/python tools/live_rl/drive.py --dry-run            # only say what it would do, send nothing
    BAZAAR_GAME=".../common/The Bazaar Demo" .cache/rl_venv/bin/python tools/live_rl/drive.py --runs 3

At every page the bridge (bridge/*.cs, server main's simulator) turns the plugin's snapshot into the decision the
simulator would put to the policy and the record env-server would write; the policy (Policy(header, **policy_config),
the trial's weights) takes the most probable legal option, as the frozen evaluation does; the bridge says what that
takes live, with the simulator's automatic moves: where a new item goes and what is sold for room, Rebalance and
Arrange before every fight, Phi before every PvP. Pages the simulator never asks about (PvP, a lone fight, an empty
shop of an event) are done by the rule the simulator follows.

GameData: the simulator runs on the GameData the client plays with (copied from its cache into .cache/live_rl/data/),
so fights, Phi, layouts, card numbers and encounter pools follow the live patch; the vocabulary stays the trial's (ids
numbered from the 19.2 data it was trained on; an id that data lacks is 0). --sim-gamedata trained keeps 19.2.

Pacing (--pace human, the default): the plugin holds every move until the board is at rest; drive.py then thinks like a
person before each decision (1-3 s, skewed, median about 1.5 s; up to 4 s on shops, events, loot and level-ups) and
waits 0.8-1.5 s between the moves of one batch, acting no sooner than 1-1.5 s after a page change (bazaar_ctl.Pacer).

Refuses: a hero other than Vanessa, a run that is not Normal (play_mode Unranked), a run already going when it starts
(the person's; --take-over to play it on). Menus: only autoplay.MENU_BUTTONS. Writes .cache/live_rl/runs/<time>/:
decisions.jsonl (every decision: day, hour, kind, options, the choice, the top 3 probabilities, the commands sent with
the waits before each: settle_s, think_s or gap_s, page_wait_s),
memory.json, and summary_<n>.json at the end of each run (wins, losses, last day, victory, the GameData used, and the
recording folder game.save_recording() moved the session to). Every run is filmed: video.flag next to autoplay.flag.

    .cache/rl_venv/bin/python tools/live_rl/drive.py --replay .cache/bazaar_plugin/recordings/<time>/
walks a recorded session offline: at every decision point the champion's choice and the exact commands drive.py would
send (ids, sections, sockets), each checked against that snapshot (the card exists, the cells are free and unlocked).
"""
import argparse
import collections
import glob
import hashlib
import json
import os
import shutil
import subprocess
import sys
import threading
import time
import traceback

HERE = os.path.dirname(os.path.abspath(__file__))
sys.path.insert(0, HERE)
sys.path.insert(0, os.path.join(HERE, "..", "bazaar_plugin"))
import bridge as live  # noqa: E402
import autoplay  # noqa: E402  (bazaar_ctl, state_text: BAZAAR_GAME picks the install)
import zh as zh_display  # noqa: E402  (Chinese labels for the HUD window; display only)

RUNS = os.path.join(live.CACHE, "runs")
# Run memory (Phi, Fates, target board, skill order, the encounter being played) saved after every decision, one file
# per run, so a driver stopped mid-run resumes it with --take-over without losing what one snapshot cannot show.
MEMORY_STORE = os.path.join(RUNS, "memory")
# The only plugin commands drive.py sends (nothing that abandons or restarts a run; menus go through
# autoplay.MENU_BUTTONS).
ALLOWED_OPS = {"select_encounter", "select_item", "select_skill", "sell", "move", "reroll", "exit", "pedestal"}
END = ("EndRunVictory", "EndRunDefeat")
DECISIONS = {"encounter", "shop", "event_step", "event_offer", "levelup", "monster", "loot", "target"}
SIZE_CELLS = {"Small": 1, "Medium": 2, "Large": 3}
TRAINED_GAMEDATA = "9b8adf4366512ce6b1fcba1e17aaf64e"  # .cache/live_2026-10-13/GameData.db, the trial's (19.2)
CLIENT_CACHE_CANDIDATES = [
    os.environ.get("LIVE_RL_CLIENT_CACHE"),
    os.path.expanduser("~/Library/Application Support/com.TempoStorm.TheBazaar/prod/cache"),  # macOS
    os.path.join(os.environ.get("USERPROFILE") or os.path.expanduser("~"), "AppData", "LocalLow",
                 "Tempo Storm", "The Bazaar", "prod", "cache"),  # Windows (Unity persistentDataPath)
    os.path.expanduser("~/.config/unity3d/Tempo Storm/The Bazaar/prod/cache"),  # Linux
]
CLIENT_CACHE = next((p for p in CLIENT_CACHE_CANDIDATES if p and os.path.exists(os.path.join(p, "GameData.db"))),
                    CLIENT_CACHE_CANDIDATES[1])


def md5(path):
    h = hashlib.md5()
    with open(path, "rb") as f:
        for block in iter(lambda: f.read(1 << 20), b""):
            h.update(block)
    return h.hexdigest()


def client_gamedata():
    """The GameData the client plays with: its downloaded cache (the full game and the demo share the bundle id)."""
    path = os.path.join(CLIENT_CACHE, "GameData.db")
    return (path, md5(path)) if os.path.exists(path) else (None, None)


def trained_digests():
    """MD5 of the trial's rules GameData and vocabulary GameData."""
    rules = md5(live.DATA["--db"]) if os.path.exists(live.DATA["--db"]) else TRAINED_GAMEDATA
    vocab = md5(live.VOCAB_DB) if os.path.exists(live.VOCAB_DB) else rules
    return rules, vocab


def sim_gamedata(choice):
    """The GameData the bridge's simulator runs on: the client's (a copy, named by its md5) or the trial's own."""
    trained, _ = trained_digests()
    path, digest = client_gamedata()
    if choice == "trained" or digest in (None, trained):
        if digest not in (None, trained):
            print(f"warning: the client plays GameData {digest}; the simulator stays on the trained data ({trained})")
        return None, trained
    copy = os.path.join(live.CACHE, "data", f"client_{digest}.db")
    if not os.path.exists(copy):
        shutil.copyfile(path, copy)
    print(f"the client's GameData is {digest}, not the trained {trained}: the simulator runs on it ({copy}), "
          f"the vocabulary stays the trial's ({os.path.basename(live.VOCAB_DB)})")
    return copy, digest


def fingerprint(state):
    """What identifies a run in a snapshot: there is no run id, so hero, mode and game mode, the record so far (day,
    hour, wins, losses: never go back within a run) and the instance ids of the cards held (kept across the whole run,
    across game restarts too; a new run deals new ids)."""
    run = state.get("run") or {}
    held = sorted(c["id"] for c in state.get("cards") or [] if c.get("owner") == "player"
                  and c["id"] not in set((state.get("state") or {}).get("selection") or []))
    return {"hero": (state.get("player") or {}).get("hero"), "play_mode": run.get("play_mode"),
            "game_mode_id": run.get("game_mode_id"), "day": run.get("day") or 0, "hour": run.get("hour") or 0,
            "victories": run.get("victories") or 0, "losses": run.get("losses") or 0, "held": held}


def matches(saved, now):
    """Whether a saved fingerprint can be an earlier moment of the run now on screen."""
    if any(saved.get(k) != now.get(k) for k in ("hero", "play_mode", "game_mode_id")):
        return False
    if (saved["day"], saved["hour"]) > (now["day"], now["hour"]) or saved["victories"] > now["victories"] or saved["losses"] > now["losses"]:
        return False
    return not saved["held"] or not now["held"] or bool(set(saved["held"]) & set(now["held"]))


def restore(state):
    """The newest saved memory of the run on screen, or (None, None)."""
    now = fingerprint(state)
    best = None
    for name in os.listdir(MEMORY_STORE) if os.path.isdir(MEMORY_STORE) else []:
        try:
            with open(os.path.join(MEMORY_STORE, name)) as f:
                saved = json.load(f)
        except (OSError, json.JSONDecodeError):
            continue
        if matches(saved["fingerprint"], now) and (best is None or saved["saved"] > best["saved"]):
            best = saved
    return (best["memory"], best) if best else (None, None)


def _socket_index(card):
    sock = card.get("socket") or ""
    if sock.startswith("Socket_"):
        try:
            return int(sock[7:])
        except ValueError:
            pass
    return 99


def _progress_key(state):
    """Player/board progress fingerprint for loop detection: changes whenever day, hour, record, encounter,
    rerolls, player attributes, or held cards/attributes change."""
    run = state.get("run") or {}
    st = state.get("state") or {}
    sel = set(st.get("selection") or [])
    cards = state.get("cards") or []
    held = tuple(sorted(
        (c.get("id"), c.get("template"), c.get("tier"), c.get("enchant"),
         json.dumps(c.get("attributes") or {}, sort_keys=True))
        for c in cards if c.get("owner") == "player" and c.get("id") not in sel
    ))
    attrs = json.dumps((state.get("player") or {}).get("attributes") or {}, sort_keys=True)
    return (
        run.get("day"), run.get("hour"), run.get("victories"), run.get("losses"),
        st.get("name"), st.get("encounter_id"), st.get("rerolls_remaining"),
        held, attrs,
    )


def _decision_state_key(state, kind):
    """Exact decision-page fingerprint (progress_key + offered templates/types/tiers/prices). Returning to the
    same key after choosing an option means that option cycled back with zero progress (e.g. Likit Test New
    Treats <-> Nevermind at 0 gold, or Jules' Cafe Rearrange Kitchen <-> Nevermind)."""
    st = state.get("state") or {}
    sel = set(st.get("selection") or [])
    cards = state.get("cards") or []
    offered = tuple(sorted(
        (c.get("template") or c.get("name") or "", c.get("type"), c.get("tier"),
         (c.get("attributes") or {}).get("BuyPrice"))
        for c in cards if c.get("id") in sel
    ))
    return (kind, _progress_key(state), offered)


def snapshot_lineup(state):
    """Compact board / stash / skills / hero stats snapshot from a live state dict."""
    if not state:
        return {"board": [], "stash": [], "skills": [], "stats": {}}
    offered = set((state.get("state") or {}).get("selection") or [])
    mine = [c for c in (state.get("cards") or []) if c.get("owner") == "player" and c.get("id") not in offered]
    keep_attrs = ("DamageAmount", "ShieldApplyAmount", "BurnApplyAmount", "PoisonApplyAmount", "HealAmount",
                  "RegenApplyAmount", "CooldownMax", "Multicast", "CritChance", "AmmoMax", "HasteAmount",
                  "SlowAmount", "FreezeAmount", "ChargeAmount", "SellPrice", "Lifesteal", "Tiny")

    def fmt_item(c, detailed=True):
        out = {"name": c.get("name"), "tier": c.get("tier"), "size": c.get("size"),
               "socket": _socket_index(c), "template": c.get("template")}
        if c.get("enchant"):
            out["enchant"] = c["enchant"]
        if detailed:
            attrs = c.get("attributes") or {}
            compact = {k: attrs[k] for k in keep_attrs if attrs.get(k) not in (None, 0)}
            if compact:
                out["attrs"] = compact
        return out

    board = [fmt_item(c, True) for c in sorted(
        (c for c in mine if c.get("type") == "Item" and c.get("section") == "Hand"), key=_socket_index)]
    stash = [fmt_item(c, False) for c in sorted(
        (c for c in mine if c.get("type") == "Item" and c.get("section") == "Stash"), key=_socket_index)]
    skills = [{"name": c.get("name"), "tier": c.get("tier"), "template": c.get("template")}
              for c in mine if c.get("type") == "Skill"]
    pa = (state.get("player") or {}).get("attributes") or {}
    stats = {k: pa.get(k) for k in ("Level", "Experience", "Gold", "Income", "HealthMax", "HealthRegen", "Prestige")
             if pa.get(k) is not None}
    return {"board": board, "stash": stash, "skills": skills, "stats": stats}


def spawn_hud_window(state_dir):
    """--hud window: the HUD as a separate always-on-top OS window (python/hud/hud_window.py).

    The plugin draws nothing inside the game: the window is the only place the recommendations show, it
    reads highlight.json and writes ai_mode.json (+ autoplay.flag). None on failure (the recommendations
    are still written to highlight.json and the run logs)."""
    script = os.path.normpath(os.path.join(HERE, "..", "hud", "hud_window.py"))
    if not os.path.exists(script):
        print(f"warning: {script} not found; no HUD window is shown", flush=True)
        return None
    kwargs = {"stdin": subprocess.DEVNULL}
    if os.name == "nt":
        kwargs["creationflags"] = getattr(subprocess, "CREATE_NO_WINDOW", 0)  # no extra console window
    try:
        proc = subprocess.Popen([sys.executable, script, "--state-dir", state_dir], **kwargs)
    except OSError as exc:
        print(f"warning: could not start the HUD window: {exc}", flush=True)
        return None
    print(f"HUD window started (pid {proc.pid}); it is the only HUD (nothing is drawn in the game)", flush=True)
    return proc


def start_heartbeat(state_dir):
    """driver.lock in the state folder, refreshed every 2 s while a driver runs (pid + time).

    The plugin's autostart (autostart.json) and the launch scripts check it so a second driver is never
    started on top of a live one; a lock older than 20 s (driver killed) is ignored."""
    lock = os.path.join(state_dir, "driver.lock")
    try:
        fresh = time.time() - os.path.getmtime(lock) <= 20
    except OSError:
        fresh = False
    if fresh:
        return None, lock
    stop = threading.Event()

    def write():
        try:
            os.makedirs(state_dir, exist_ok=True)
            with open(lock, "w", encoding="utf-8") as f:
                json.dump({"pid": os.getpid(), "t": int(time.time() * 1000)}, f)
        except OSError:
            pass

    def beat():
        while not stop.wait(2.0):
            write()

    write()
    threading.Thread(target=beat, name="driver-heartbeat", daemon=True).start()
    return stop, lock


def wait_for_run(driver):
    """--wait-run: sit at the menu until a run is going (the player started or resumed it); nothing is clicked."""
    said = 0.0
    while True:
        try:
            state = driver.br.state()
        except (FileNotFoundError, json.JSONDecodeError, OSError):
            state = {}
        run = state.get("run") or {}
        page = (state.get("state") or {}).get("name")
        if run and page not in (None, "", "MainMenu", "NewRun", "Shutdown", "EndRunVictory", "EndRunDefeat"):
            return state
        if time.time() - said > 20:
            said = time.time()
            driver._write_highlight(status="等待你开局（军师模式不会自己点菜单）...", ttl_ms=60000)
            print(f"[wait-run] page {page}: waiting for a run to start", flush=True)
        time.sleep(2)


def _replace(tmp, path):
    """os.replace with a few retries: on Windows a reader holding the file makes the rename fail briefly."""
    for attempt in range(8):
        try:
            os.replace(tmp, path)
            return True
        except PermissionError:
            time.sleep(0.05)
        except OSError:
            return False
    return False


class _LogTee:
    """Duplicate stdout into a file (--log): the plugin's autostart runs the driver without a console window."""

    def __init__(self, stream, path):
        self.stream = stream
        self.file = open(path, "a", encoding="utf-8", buffering=1)

    def write(self, data):
        try:
            self.file.write(data)
        except Exception:
            pass
        if self.stream is not None:
            try:
                return self.stream.write(data)
            except Exception:
                pass
        return len(data)

    def flush(self):
        for s in (self.file, self.stream):
            try:
                if s is not None:
                    s.flush()
            except Exception:
                pass

    def isatty(self):
        return False


class Driver:
    def __init__(self, args, db=None, digest=TRAINED_GAMEDATA):
        self.args = args
        self.want_mode = "Ranked" if getattr(args, "mode", "unranked") == "ranked" else "Unranked"
        self.bot = autoplay.Bot(seed=args.seed, explore=0)
        self.br = self.bot.br
        self.hero = getattr(args, "hero", None) or "Vanessa"
        self.bridge = live.Bridge(hero=self.hero, db=db)
        # English bridge labels -> Chinese for the HUD window (names from the game's own zh-CN table).
        self.zh = zh_display.Translator(db if db and os.path.exists(db) else live.VOCAB_DB)
        self.gamedata = digest
        self.policy = live.Champion(self.bridge.header)
        trial_path = os.path.join(live.CACHE, "model", "trial")
        raw_trial = open(trial_path).read().strip() if os.path.exists(trial_path) else "v0.1"
        self.model_tag = "v0.1" if raw_trial == "alphabazaar_v0_1" else (raw_trial.split("/")[-1][:14] or "RL")
        self._mode_mtime = None
        self._cached_mode = "advisor" if (args.dry_run or getattr(args, "advisor", False)) else "auto"
        # Human pacing of the commands (--pace): bazaar_ctl.Pacer; the reason of the last batch sent.
        self.pacer = autoplay.bazaar_ctl.Pacer(self.br, getattr(args, "pace", "human"), seed=args.seed)
        if self.pacer.pace == "fast":
            # Keep fast snappy while still waiting for board settle before deciding (avoids 1.5s extra wait per move).
            self.br.quiet = 0.5
        self.pace_last = None
        self.dir = os.path.join(RUNS, time.strftime("%Y%m%d_%H%M%S"))
        os.makedirs(self.dir, exist_ok=True)
        self.memory = {"seed": args.seed}
        self.run_index = 0
        self.failures = 0
        self.last_seq = None
        self.last_state = None
        self.run_key = None
        self.pending_take_over = False
        self.run_started_at = time.time()
        self.run_events = []
        self.day_boards = []
        self.pvp_history = []
        self._last_record = None
        self._last_pvp_phi = None
        self._loop_day_hour = None
        self._tried_choices = {}
        self._failed_choices = {}
        self._progress_hits = {}

    def reset_run_tracking(self):
        self.failures = 0
        self.last_seq = None
        self.last_state = None
        self.run_started_at = time.time()
        self.run_events = []
        self.day_boards = []
        self.pvp_history = []
        self._last_record = None
        self._last_pvp_phi = None
        self._loop_day_hour = None
        self._tried_choices = {}
        self._failed_choices = {}
        self._progress_hits = {}

    def _track_pvp_delta(self, state):
        run = state.get("run") or {}
        w, l, day = run.get("victories"), run.get("losses"), run.get("day")
        if w is None or l is None:
            return
        if self._last_record is not None:
            pw, pl, pday = self._last_record
            if w > pw:
                self.pvp_history.append({"day": pday, "result": "W", "wins": w, "losses": l, "phi": self._last_pvp_phi})
            elif l > pl:
                self.pvp_history.append({"day": pday, "result": "L", "wins": w, "losses": l, "phi": self._last_pvp_phi})
        self._last_record = (w, l, day)

    # --- logging -------------------------------------------------------------------------
    def persist(self):
        """Save the run memory with the fingerprint of the snapshot it was last updated on."""
        if self.last_state is None or self.run_key is None:
            return
        os.makedirs(MEMORY_STORE, exist_ok=True)
        path = os.path.join(MEMORY_STORE, f"{self.run_key}.json")
        with open(path + ".tmp", "w") as f:
            json.dump({"run_key": self.run_key, "saved": time.time(), "log_dir": self.dir, "dry_run": self.args.dry_run,
                       "fingerprint": fingerprint(self.last_state), "memory": self.memory}, f)
        os.replace(path + ".tmp", path)

    def leave_note(self, name, **fields):
        """Why the driver stopped, with the last snapshot it acted on and the one on screen now, into the run's log folder."""
        try:
            now = self.br.state()
        except Exception as error:  # the game or the plugin may be gone
            now = {"unreadable": str(error)}
        path = os.path.join(self.dir, name)
        with open(path, "w") as f:
            json.dump({"t": time.time(), **fields, "run_key": self.run_key, "memory": self.memory,
                       "last_decision_state": self.last_state, "state_now": now}, f, ensure_ascii=False)
        self.persist()
        return path

    def take_over(self, state):
        """Play on the run on screen: its saved memory if one matches, else a fresh one (Phi from the board as it is)."""
        memory, saved = restore(state)
        if memory is None:
            self.run_key = time.strftime("%Y%m%d_%H%M%S")
            self.memory = {"seed": self.args.seed}
            self.log({"kind": "take_over", "note": "no saved memory matches this run: Phi starts from the board as it is, "
                                                   "Fates taken as unused, a new target board"})
            return
        self.run_key, self.memory = saved["run_key"], memory
        f = saved["fingerprint"]
        self.log({"kind": "take_over", "note": f"restored the memory saved at day {f['day']} hour {f['hour']} "
                  f"({f['victories']} wins, {f['losses']} losses; {time.ctime(saved['saved'])}, log {saved['log_dir']}): "
                  f"Phi {memory.get('potential')} (known {memory.get('potential_known')}), Fates used {memory.get('fates_used')}, "
                  f"target board of {len(memory.get('target') or [])} cards from day {memory.get('day')}, "
                  f"{len(memory.get('skills') or [])} skills in order"})

    def _mode_path(self):
        return os.path.join(self.br.dir, "ai_mode.json")

    def _write_mode(self, mode):
        path = self._mode_path()
        tmp = path + ".tmp"
        try:
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump({"mode": mode, "updated_ms": int(time.time() * 1000), "source": "driver"}, f)
            _replace(tmp, path)
            self._mode_mtime = os.path.getmtime(path)
            self._cached_mode = mode
        except OSError:
            pass

    def _live_mode(self):
        """Read bazaar_state/ai_mode.json written by the in-game AiHud ('off' | 'advisor' | 'auto')."""
        path = self._mode_path()
        try:
            mt = os.path.getmtime(path)
            if mt != self._mode_mtime:
                self._mode_mtime = mt
                m = str(json.load(open(path, encoding="utf-8")).get("mode") or "").strip().lower()
                if m in ("off", "advisor", "auto"):
                    self._cached_mode = m
        except OSError:
            pass
        if self.args.dry_run and self._cached_mode == "auto":
            return "advisor"
        return self._cached_mode

    def _sync_autoplay_flag(self, mode):
        auto_flag = os.path.join(self.br.dir, "autoplay.flag")
        try:
            if mode == "auto":
                if not os.path.exists(auto_flag):
                    open(auto_flag, "w").close()
            else:
                if os.path.exists(auto_flag):
                    os.remove(auto_flag)
        except OSError:
            pass

    def _write_highlight(self, option=None, prob=None, ttl_ms=10000, top=None, phase=None,
                         value=None, status=None, sell_target=None, layout=None):
        """Write bazaar_state/highlight.json for the HUD window (python/hud/hud_window.py); labels shown in Chinese."""
        op = option.get("op") if option else None
        card_id = option.get("id") if option else None
        button = None
        if option and not card_id:
            if op == "reroll":
                button = "Reroll"
            elif op == "exit":
                button = "Exit"
        label = self.zh.label((option.get("label") or op or "") if option else "")
        if label and prob is not None and prob >= 0:
            label = f"{label} ({prob * 100:.0f}%)"
        payload = {
            "t": int(time.time() * 1000),
            "ttl_ms": ttl_ms,
            "card_id": card_id,
            "button": button,
            "label": label or None,
            "op": op,
            "phase": phase,
            "model": self.model_tag,
            "status": status,
            "value": round(float(value), 2) if value is not None else None,
            "sell_target": self.zh.label(sell_target) if sell_target else None,
            "top": [{"label": self.zh.label(r.get("label")), "prob": r.get("prob", 0.0), "chosen": bool(r.get("chosen"))}
                    for r in (top or [])],
            "layout": [str(line) for line in (layout or [])],
        }
        path = os.path.join(self.br.dir, "highlight.json")
        tmp = path + ".tmp"
        try:
            with open(tmp, "w", encoding="utf-8") as f:
                json.dump(payload, f, ensure_ascii=False)
            _replace(tmp, path)
        except OSError:
            pass

    def _clear_highlight(self):
        path = os.path.join(self.br.dir, "highlight.json")
        try:
            if os.path.exists(path):
                os.remove(path)
        except OSError:
            pass

    def log(self, row):
        self.persist()
        row = {"t": time.time(), "run": self.run_index, **row}
        with open(os.path.join(self.dir, "decisions.jsonl"), "a", encoding="utf-8") as f:
            f.write(json.dumps(row, ensure_ascii=False) + "\n")
        with open(os.path.join(self.dir, "memory.json"), "w") as f:
            json.dump(self.memory, f, indent=1)
        head = f"[day {row.get('day')} hour {row.get('hour')} {row.get('kind')}]"
        if row.get("chosen"):
            top = ", ".join(f"{label} {p:.2f}" for label, p in row.get("top3") or [])
            print(f"{head} {row['chosen']}   (top: {top})", flush=True)
        else:
            print(f"{head} {row.get('note') or row.get('reason') or ''} {row.get('commands') or ''}", flush=True)

    # --- safety --------------------------------------------------------------------------
    def check(self, s):
        """True when the policy can play this run (Vanessa, the mode it enforces).

        In hint mode (advisor / the autostart's --wait-run / dry-run) a run it cannot play is not an error:
        it returns False and the HUD says why, so switching to a Vanessa run just works. Auto mode still
        refuses, before it could send a single command."""
        hero = (s.get("player") or {}).get("hero")
        actual_mode = autoplay.play_mode(self.br.dir, s)
        hint = bool(self.args.advisor or self.args.wait_run or self.args.dry_run)
        if actual_mode != self.want_mode and not hint:
            raise SystemExit(f"refusing: this run is {actual_mode}, expected {self.want_mode}")
        if hero != self.hero:
            if not hint:
                raise SystemExit(f"refusing: the hero is {hero}; this driver plays {self.hero} (--hero)")
            return False
        return True

    # --- commands ------------------------------------------------------------------------
    def execute(self, commands, reason):
        """Each command through the plugin, waiting for the state to move (autoplay.Bot.moved: no repeats, HTTP 429).
        With --pace human, before each one the waits of bazaar_ctl.Pacer (logged with the command): a think delay
        before a decision's first move, a short gap between the moves of one batch (the rest of a decision, the layout
        after a purchase, the fight picked right after the pre-fight arrangement)."""
        sent = []
        follow_up = reason == "layout" or (reason in ("pvp", "fight") and self.pace_last == "before the fight")
        for index, command in enumerate(commands):
            command = dict(command)
            op = command.pop("op")
            if op not in ALLOWED_OPS:
                raise RuntimeError(f"refusing to send {op}: not a move drive.py makes")
            if self.args.dry_run or self._live_mode() != "auto":
                sent.append({"op": op, **command, "dry_run": True})
                continue
            waits = self.pacer.before(first=index == 0 and not follow_up)
            before = self.br.state()
            ok = self.bot.moved(before, lambda: self.br.send(op, **command))
            sent.append({"op": op, **command, "ok": ok, **waits})
            if not ok:
                self.failures += 1
                self.log({"kind": "command_failed", "note": f"{op} {command} did not change the state ({reason})"})
                break
        if any(not c.get("dry_run") for c in sent):
            self.pace_last = reason
        return sent

    def layout(self):
        """After a purchase or sale: the board as Arrange() lays it out."""
        answer = self.bridge.ask("layout", self.br.state(), self.memory)
        if answer["commands"]:
            sent = self.execute(answer["commands"], "layout")
            self.log({"kind": "layout", "commands": sent, "notes": answer["notes"]})

    def _layout_lines(self, s, commands):
        """The bridge's move/sell commands -> the board they lead to, as lines for the HUD's 摆盘 block.

        The commands are the simulator's executable sequence (temporary parking included), so they are
        applied in order; shown are the sales and each card's final place, for the cards that move."""
        cards, now = {}, {}
        for c in s.get("cards") or []:
            if c.get("owner") != "player":
                continue
            cards[c.get("id")] = c
            sock = c.get("socket") or ""
            at = int(sock[7:]) if sock.startswith("Socket_") and sock[7:].isdigit() else None
            now[c.get("id")] = [c.get("section"), at]
        start = {cid: tuple(v) for cid, v in now.items()}
        sold = []
        for cmd in commands or []:
            op, cid = cmd.get("op"), cmd.get("id")
            if cid not in cards:
                continue
            if op == "sell":
                sold.append(cid)
                now.pop(cid, None)
            elif op == "move":
                sockets = cmd.get("sockets") or []
                now[cid] = [cmd.get("section"), sockets[0] if sockets else None]
        lines = [f"卖「{self.zh.name((cards.get(cid) or {}).get('name') or '?')}」腾位置" for cid in sold]
        hand = sorted(((v[1], cid) for cid, v in now.items()
                       if v[0] == "Hand" and v[1] is not None and (v[0], v[1]) != start.get(cid)),
                      key=lambda t: (t[0], t[1]))
        for at, cid in hand:
            card = cards.get(cid) or {}
            name = self.zh.name(card.get("name") or "?")
            size = SIZE_CELLS.get(card.get("size"), 1)
            where = f"左起第{at + 1}格" if size <= 1 else f"左起第{at + 1}-{at + size}格"
            lines.append(f"{name} → {where}")
        for cid, v in now.items():
            if v[0] == "Stash" and (v[0], v[1]) != start.get(cid):
                lines.append(f"{self.zh.name((cards.get(cid) or {}).get('name') or '?')} → 背包")
        return lines

    def _advisor_layout(self, s, prefight=False, pvp=False):
        """Advisor hint: the moves Arrange() (or BeforeFight before a fight) would make on this board.

        Cached per board layout / level, so an unchanged board costs a single bridge round-trip; [] when
        the board is already in the suggested order."""
        cards = [(c.get("id"), c.get("section"), c.get("socket"))
                 for c in (s.get("cards") or []) if c.get("owner") == "player"]
        key = (prefight, pvp, tuple(sorted(str(x) for x in cards)),
               ((s.get("player") or {}).get("attributes") or {}).get("Level"))
        if key == getattr(self, "_layout_key", None):
            return self._layout_hint
        self._layout_key, self._layout_hint = key, []
        try:
            if prefight:
                answer = self.bridge.ask("prefight", s, self.memory, pvp=pvp)
            else:
                answer = self.bridge.ask("layout", s, self.memory)
        except (RuntimeError, OSError, ValueError) as exc:
            print(f"[layout] hint failed: {exc}", flush=True)
            return []
        if answer.get("memory") is not None and (prefight or answer.get("commands")):
            self.memory = answer["memory"]
        self._layout_hint = self._layout_lines(s, answer.get("commands") or [])
        return self._layout_hint

    # --- one page ------------------------------------------------------------------------
    def step(self):
        mode = self._live_mode()
        self._sync_autoplay_flag(mode)
        if mode == "off":
            self._clear_highlight()
            time.sleep(0.5)
            return "idle"
        advising = mode == "advisor"
        if not advising:
            # Decide on the page once the client has settled (shorter hold in fast mode; avoids acting mid-animation).
            self.pacer.wait_still(hold=0.3 if self.pacer.pace == "human" else 0.15)
        try:
            s = self.br.state()
        except (OSError, json.JSONDecodeError) as exc:
            print(f"[state] could not read the snapshot, retrying: {exc}", flush=True)
            time.sleep(0.5)
            return "wait"
        page = (s.get("state") or {}).get("name")
        run = s.get("run") or {}
        phase_str = self.zh.phase(run.get("day"), run.get("hour"), page or "")
        if page in END:
            self._track_pvp_delta(s)
            self._write_highlight(phase=phase_str, status="本局已结束", ttl_ms=15000)
            return "end"
        self._track_pvp_delta(s)
        if advising:
            # Advisor mode: decide once per new snapshot; the player clicks manually.
            if s.get("seq") == self.last_seq:
                time.sleep(0.35)
                return "idle"
            self.last_seq = s.get("seq")
        if page in autoplay.FIGHTS:
            if advising:
                self._write_highlight(phase=phase_str, status="战斗中...", ttl_ms=15000)
                time.sleep(1.5)
                return "idle"
            self._write_highlight(phase=phase_str, status="战斗中...", ttl_ms=15000)
            return "ok" if self.bot.leave_fight(s) else "stuck"
        if not self.check(s):
            hero = (s.get("player") or {}).get("hero")
            self._write_highlight(phase=phase_str, ttl_ms=15000,
                                  status=f"当前英雄 {hero} 暂不支持（模型仅 {self.hero}）· 请开/继续一局 {self.hero}")
            time.sleep(2)
            return "idle"
        self.last_state = s
        if self.pending_take_over:
            self.pending_take_over = False
            self.take_over(s)
        answer = self.bridge.ask("decide", s, self.memory)
        self.memory = answer["memory"]
        kind = answer["kind"]
        base = {"day": run.get("day"), "hour": run.get("hour"), "page": page, "seq": s.get("seq"), "kind": kind,
                "notes": answer["notes"], "phi": self.memory.get("potential")}
        if kind == "wait":
            time.sleep(1)
            return "wait"
        if kind in DECISIONS:
            p, value = self.policy.probabilities(answer["record"])
            options = answer["options"]
            scores = [float(p[o["record_index"]]) if o["record_index"] >= 0 else -1.0 for o in options]
            ranked = sorted(range(len(options)), key=lambda i: -scores[i])
            top = ranked[:3]
            base.update(t_decide=round(time.time(), 3), probs=[round(x, 4) for x in scores])
            if advising:
                index = ranked[0]
                sell_hint = None
                if options[index]["op"] == "sell" and self.bridge.header.get("S"):
                    st = self.bridge.ask("sell-target-decide", s, self.memory, id=options[index]["id"])
                    if st.get("kind") == "sell_target" and st.get("options"):
                        st_p, _ = self.policy.probabilities(st["record"])
                        st_opts = st["options"]
                        st_scores = [float(st_p[o["record_index"]]) if o["record_index"] >= 0 else -1.0 for o in st_opts]
                        st_idx = max(range(len(st_opts)), key=lambda i: st_scores[i])
                        sell_hint = f"{st_opts[st_idx]['label']} ({st_scores[st_idx] * 100:.0f}%)"
                top_rows = [{"label": self.zh.label(options[i]["label"]), "prob": round(max(0.0, scores[i]), 4),
                             "chosen": i == index} for i in top]
                # 摆盘提示: before a fight the BeforeFight layout (Rebalance + Arrange), otherwise Arrange's board.
                is_fight_pick = kind == "monster" or options[index].get("kind") == "monster"
                layout_hint = self._advisor_layout(s, prefight=is_fight_pick)
                self._write_highlight(options[index], prob=scores[index], ttl_ms=60000, top=top_rows,
                                      phase=phase_str, value=value, status="推荐动作", sell_target=sell_hint,
                                      layout=layout_hint)
                self.log({**base, "options": [o["label"] for o in options], "chosen": options[index]["label"],
                          "top3": [(options[i]["label"], round(scores[i], 4)) for i in top], "value": round(value, 3),
                          "layout": layout_hint})
                return "ok"
            # Anti-loop guard: if a prior choice from this exact zero-progress state already returned here
            # (e.g. Likit Test New Treats <-> Nevermind at 0 gold, or Jules' Cafe submenus), skip already-tried
            # options and take the next highest-scoring untried option; if all options loop, try exit or stop.
            dh = (run.get("day"), run.get("hour"))
            if dh != self._loop_day_hour:
                self._loop_day_hour = dh
                self._tried_choices.clear()
                self._failed_choices.clear()
                self._progress_hits.clear()
            pkey = _progress_key(s)
            skey = _decision_state_key(s, kind)
            self._progress_hits[pkey] = self._progress_hits.get(pkey, 0) + 1
            tried = self._tried_choices.setdefault(skey, set())
            loop_notes = []
            if self._progress_hits[pkey] > 16:
                sent = self.execute([{"op": "exit"}], "no-progress loop cap -> exit")
                self.log({**base, "note": f"no-progress loop cap ({self._progress_hits[pkey]} steps at same state); tried exit",
                          "commands": sent})
                if sent and sent[-1].get("ok"):
                    return "ok"
                raise SystemExit(f"stuck in no-progress loop on {page} day {run.get('day')} hour {run.get('hour')}")
            untried = [i for i in ranked if options[i]["label"] not in tried]
            if not untried:
                if "__exit__" not in tried:
                    tried.add("__exit__")
                    sent = self.execute([{"op": "exit"}], "all options looped -> exit")
                    self.log({**base, "options": [o["label"] for o in options],
                              "note": f"all options already tried with zero progress ({sorted(tried - {'__exit__'})}); trying exit",
                              "commands": sent})
                    if sent and sent[-1].get("ok"):
                        return "ok"
                raise SystemExit(f"stuck in no-progress loop on {page} day {run.get('day')} hour {run.get('hour')}: all options exhausted")
            index = untried[0]
            if index != ranked[0]:
                skipped = [options[i]["label"] for i in ranked if options[i]["label"] in tried]
                loop_notes.append(f"loop_avoided: skipped {skipped}, chose {options[index]['label']}")
            top_rows = [{"label": self.zh.label(options[i]["label"]), "prob": round(max(0.0, scores[i]), 4),
                         "chosen": i == index} for i in top]
            sell_hint = None
            self._write_highlight(options[index], prob=scores[index], ttl_ms=10000, top=top_rows,
                                  phase=phase_str, value=value, status="自动执行")
            if options[index]["op"] == "sell" and self.bridge.header.get("S"):
                # Optional sell-target hook when supported by the active checkpoint.
                sold_id = options[index]["id"]
                st = self.bridge.ask("sell-target-decide", s, self.memory, id=sold_id)
                self.memory = st["memory"]
                if st.get("kind") == "sell_target" and st.get("options"):
                    st_p, st_val = self.policy.probabilities(st["record"])
                    st_opts = st["options"]
                    st_scores = [float(st_p[o["record_index"]]) if o["record_index"] >= 0 else -1.0 for o in st_opts]
                    st_ranked = sorted(range(len(st_opts)), key=lambda i: -st_scores[i])
                    st_idx = st_ranked[0]
                    sell_hint = f"{st_opts[st_idx]['label']} ({st_scores[st_idx] * 100:.0f}%)"
                    self._write_highlight(options[index], prob=scores[index], ttl_ms=10000, top=top_rows,
                                          phase=phase_str, value=value, status="自动执行", sell_target=sell_hint)
                    st_chosen = self.bridge.ask("sell-target-choose", s, self.memory, id=sold_id, index=st_idx)
                    self.memory = st_chosen["memory"]
                    self.log({**base, "kind": "sell_target", "probs": [round(x, 4) for x in st_scores],
                              "options": [o["label"] for o in st_opts], "chosen": st_opts[st_idx]["label"],
                              "top3": [(st_opts[i]["label"], round(st_scores[i], 4)) for i in st_ranked[:3]],
                              "value": round(st_val, 3), "notes": st["notes"] + st_chosen["notes"]})
                    chosen = st_chosen
                else:
                    chosen = self.bridge.ask("choose", s, self.memory, index=index)
                    self.memory = chosen["memory"]
            else:
                chosen = self.bridge.ask("choose", s, self.memory, index=index)
                self.memory = chosen["memory"]
            sent = self.execute(chosen["commands"], options[index]["label"])
            if sent and not sent[-1].get("ok") and options[index]["op"] == "exit" and len(untried) > 1:
                # Some events cannot be left (Mountain Pass: CanExit false); the simulator always offers to pass.
                tried.add(options[index]["label"])
                index = untried[1]
                chosen = self.bridge.ask("choose", self.br.state(), self.memory, index=index)
                self.memory = chosen["memory"]
                sent += self.execute(chosen["commands"], options[index]["label"] + " (could not leave)")
            chosen_label = options[index]["label"]
            if not sent or sent[-1].get("ok"):
                tried.add(chosen_label)
            else:
                fkey = (skey, chosen_label)
                self._failed_choices[fkey] = self._failed_choices.get(fkey, 0) + 1
                if self._failed_choices[fkey] >= 2:
                    tried.add(chosen_label)
            self.log({**base, "options": [o["label"] for o in options], "chosen": chosen_label,
                      "top3": [(options[i]["label"], round(scores[i], 4)) for i in top], "value": round(value, 3),
                      "commands": sent, "notes": answer["notes"] + chosen["notes"] + loop_notes})
            self.run_events.append({
                "day": run.get("day"), "hour": run.get("hour"), "kind": kind,
                "chosen": chosen_label, "prob": round(scores[index], 4),
                "value": round(value, 3), "phi": round(self.memory["potential"], 3) if self.memory.get("potential") is not None else None,
            })
            if options[index]["op"] in ("acquire", "sell") and not self.args.dry_run and self._live_mode() == "auto":
                self.layout()
            return "ok"
        if kind in ("pvp", "fight"):
            if advising:
                layout_hint = self._advisor_layout(s, prefight=True, pvp=kind == "pvp")
                status = "准备进入战斗：先按摆盘摆好，再点击开打" if layout_hint else "准备进入战斗 (请点击开打)"
                self._write_highlight(phase=phase_str, status=status, ttl_ms=30000, layout=layout_hint)
                return "idle"
            pre = self.bridge.ask("prefight", s, self.memory, pvp=kind == "pvp")
            self.memory = pre["memory"]
            sent = self.execute(pre["commands"], "before the fight")
            self.log({**base, "note": f"before the fight: Rebalance + Arrange{', Phi %.3f' % pre['phi'] if kind == 'pvp' else ''}",
                      "commands": sent, "notes": pre["notes"]})
            after_pre = self.br.state()
            if kind == "pvp":
                self._last_pvp_phi = round(float(pre["phi"]), 3) if pre.get("phi") is not None else None
                lineup = snapshot_lineup(after_pre)
                self.day_boards.append({
                    "day": run.get("day"), "wins": run.get("victories"), "losses": run.get("losses"),
                    "phi": self._last_pvp_phi,
                    "board": [f"{c['name']}({c['tier']}{',' + c['enchant'] if c.get('enchant') else ''})" for c in lineup["board"]],
                })
            again = self.bridge.ask("decide", after_pre, self.memory)
            self.memory = again["memory"]
            sent = self.execute(again["commands"], kind)
            self.log({**base, "note": answer.get("reason") or kind, "commands": sent})
            return "ok"
        if kind in ("auto", "unmapped"):
            if advising:
                self._write_highlight(phase=phase_str, status=answer.get("reason") or "手动继续", ttl_ms=30000)
                return "idle"
            sent = self.execute(answer["commands"], answer.get("reason") or kind)
            self.log({**base, "reason": answer.get("reason"), "commands": sent})
            return "ok"
        self.log({**base, "note": f"nothing to do: {answer.get('reason')}"})
        time.sleep(1)
        return "wait"

    def finish(self):
        s = self.br.state()
        run = s.get("run") or {}
        # Capture authoritative run metadata & final lineup BEFORE save_recording() moves messages.jsonl out of STATE_DIR.
        init_info = autoplay.run_init_info(self.br.dir)
        actual_mode = init_info.get("PlayMode") or run.get("play_mode")
        run_id = init_info.get("RunId")
        build_id = init_info.get("BuildId")
        lineup = snapshot_lineup(s)
        if not lineup["board"] and self.last_state:
            lineup = snapshot_lineup(self.last_state)
        finished_at = time.time()
        recording = None
        if not self.args.dry_run and self._live_mode() == "auto":
            # Auto mode only: click through the end screens to the menu, then archive the session's files
            # (states/actions/messages/results/toasts, video) into the recordings folder. In advisor mode the
            # player is at the screen: nothing is clicked and the live files stay where the game writes them
            # (moving them away under a running game broke the commands/state the driver reads next).
            import game  # noqa: PLC0415 - tools/bazaar_plugin
            autoplay.wait_for_menu(self.bot)
            before = set(os.listdir(game.RECORDINGS)) if os.path.isdir(game.RECORDINGS) else set()
            game.save_recording()
            new = sorted(set(os.listdir(game.RECORDINGS)) - before)
            recording = os.path.normpath(os.path.join(game.RECORDINGS, new[-1])) if new else None
        trained_digest, vocab_digest = trained_digests()
        board_str = " | ".join(
            f"{c['name']}({c['tier']}{',' + c['enchant'] if c.get('enchant') else ''})@{c['socket']}"
            for c in lineup["board"]
        )
        summary = {
            "run": self.run_index, "run_id": run_id, "build_id": build_id,
            "started_at": time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(self.run_started_at)),
            "finished_at": time.strftime("%Y-%m-%d %H:%M:%S", time.localtime(finished_at)),
            "duration_s": round(finished_at - self.run_started_at, 1),
            "wins": run.get("victories"), "losses": run.get("losses"), "last_day": run.get("day"),
            "victory": (s.get("state") or {}).get("name") == "EndRunVictory",
            "hero": (s.get("player") or {}).get("hero"), "play_mode": actual_mode,
            "pace": self.pacer.pace, "video": not getattr(self.args, "no_video", False),
            "failures": self.failures, "decisions": len(self.run_events),
            "trial": open(os.path.join(live.CACHE, "model", "trial")).read().strip(),
            "commit": open(os.path.join(live.CACHE, "commit")).read().strip(),
            "sim_gamedata": self.gamedata, "trained_gamedata": trained_digest, "vocab_gamedata": vocab_digest,
            "placement_args": live.placement_args(self.bridge.db)[:2],
            "final_stats": lineup["stats"], "final_board_text": board_str,
            "final_board": lineup["board"], "final_stash": lineup["stash"], "final_skills": lineup["skills"],
            "pvp_history": self.pvp_history, "day_boards": self.day_boards,
            "events": self.run_events,
            "recording": recording, "log": self.dir,
        }
        with open(os.path.join(self.dir, f"summary_{self.run_index}.json"), "w", encoding="utf-8") as f:
            json.dump(summary, f, indent=1, ensure_ascii=False)
        ledger_row = {k: v for k, v in summary.items() if k != "events"}
        ledger_row["summary_path"] = os.path.join(self.dir, f"summary_{self.run_index}.json")
        ledger_row["pvp_wl"] = "".join(p["result"] for p in self.pvp_history)
        ledger_row["encounters"] = [f"D{e['day']}H{e['hour']}:{e['chosen']}" for e in self.run_events if e["kind"] in ("encounter", "monster", "levelup")]
        with open(os.path.join(RUNS, "runs_ledger.jsonl"), "a", encoding="utf-8") as f:
            f.write(json.dumps(ledger_row, ensure_ascii=False) + "\n")
        print(f"run over [{self.run_index}]: {actual_mode} {summary['hero']} {summary['wins']}W-{summary['losses']}L "
              f"(day {summary['last_day']}, {summary['duration_s']}s, {'WIN' if summary['victory'] else 'LOSS'}) "
              f"board=[{board_str}] rec={recording}", flush=True)
        return summary

    def play_run(self, max_steps):
        waits = 0
        steps = 0
        while steps < max_steps:
            result = self.step()
            if result == "end":
                return self.finish()
            if result == "idle":
                waits = 0
                continue
            steps += 1
            if result == "wait":
                waits += 1
                if waits > 60 and not self.args.dry_run and self._live_mode() == "auto" and not self.bot.press_menu():
                    raise SystemExit("stuck: nothing to decide and no known menu button")
                continue
            waits = 0
            if result == "stuck" or self.failures >= 10:
                raise SystemExit(f"stuck after {self.failures} failed commands; see {self.dir}/decisions.jsonl")
        raise SystemExit(f"stopped after {max_steps} steps")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--runs", type=int, default=1, help="runs to play (default: new Normal run of --hero)")
    parser.add_argument("--hero", default="Vanessa",
                        help="hero this driver plays/advises; the model in runtime/model must be trained for it (default: Vanessa)")
    parser.add_argument("--mode", choices=("unranked", "ranked"), default="unranked",
                        help="play mode to start and enforce (default: unranked / Normal)")
    parser.add_argument("--steps", type=int, default=3000, help="pages per run at most")
    parser.add_argument("--seed", type=int, default=1, help="the bridge's seed (target board, sparring partners)")
    parser.add_argument("--take-over", action="store_true", help="play on a run that is already going")
    parser.add_argument("--advisor", action="store_true", help="start in advisor (hint-only) mode; can switch to auto/off live in the HUD window")
    parser.add_argument("--dry-run", action="store_true", help="strict read-only: decide and highlight, never send commands")
    parser.add_argument("--pace", choices=("human", "fast"), default="human",
                        help="human (default): wait for the screen to be still, think 1-3 s before a decision (up to 4 s on "
                             "shops, events and level-ups), 0.8-1.5 s between the moves of one batch, 1-1.5 s after a page "
                             "change (bazaar_ctl.Pacer; the waits are logged with each command); fast: only the plugin's "
                             "hold and 1 s between commands")
    parser.add_argument("--no-video", action="store_true",
                        help="do not create video.flag (skip MP4 screen recording; all JSONL states/actions/messages/decisions and summaries are still saved)")
    parser.add_argument("--hud", choices=("none", "window"), default="window",
                        help="window (default): show the HUD (top-3 recommendations, Off/Advisor/Auto) in its own "
                             "always-on-top OS window (python/hud/hud_window.py); the plugin draws nothing inside the "
                             "game. none: no window (recommendations still go to highlight.json and the run logs)")
    parser.add_argument("--sim-gamedata", choices=("client", "trained"), default="client",
                        help="the simulator's GameData: the client's current one (default) or the trained 19.2")
    parser.add_argument("--wait-run", action="store_true",
                        help="do not start a run yourself: wait at the menu until you have one going (nothing is "
                             "clicked); used by the plugin's autostart, the game's own menu stays untouched")
    parser.add_argument("--log", default=None, help="append this process's stdout to this file as well")
    parser.add_argument("--replay", help="offline: a recording folder (or states.jsonl); print the commands it would send")
    parser.add_argument("--limit", type=int, default=0, help="with --replay: stop after this many decision points")
    args = parser.parse_args()
    if args.log:
        sys.stdout = _LogTee(sys.stdout, args.log)
        sys.stderr = _LogTee(sys.stderr, args.log)

    db, digest = sim_gamedata(args.sim_gamedata)
    if args.replay:
        return replay(args, db)
    state_dir = autoplay.bazaar_ctl.STATE_DIR
    stop_lock, lock_path = start_heartbeat(state_dir)
    if stop_lock is None:
        print("another AlphaBazaar driver is already running (driver.lock is fresh); exiting", flush=True)
        return
    hud = None
    driver = None
    flags = []
    try:
        hud = spawn_hud_window(state_dir) if args.hud == "window" else None
        driver = Driver(args, db, digest)
        initial_mode = "advisor" if (args.dry_run or args.advisor) else "auto"
        flag_names = ("autoplay.flag", "no_video.flag") if args.no_video else ("autoplay.flag", "video.flag")
        flags = [os.path.join(driver.br.dir, name) for name in flag_names]
        video_flag = os.path.join(driver.br.dir, "video.flag")
        state = driver.br.state() if os.path.exists(os.path.join(driver.br.dir, "state.json")) else {}
        page = (state.get("state") or {}).get("name")
        labels = [] if (args.dry_run or args.advisor) else [r["text"] for r in driver.br.ui() if r["clickable"]]
        going = "Resume" in labels or (autoplay.in_run(driver.bot) and not ("Ready" in labels and ("Normal" in labels or "Ranked" in labels)))
        if going and not (args.take_over or args.dry_run or args.advisor):
            run = state.get("run") or {}
            raise SystemExit(f"a run is already going (page {page}, day {run.get('day')}, {run.get('victories')} wins, "
                             f"{(state.get('player') or {}).get('hero')}, {run.get('play_mode')}): not mine to play. "
                             "Use --take-over to play it on, --advisor for HUD-switchable hint mode, or --dry-run to watch.")
        driver._write_mode(initial_mode)
        if args.no_video:
            open(os.path.join(driver.br.dir, "no_video.flag"), "w").close()
            if os.path.exists(video_flag):
                os.remove(video_flag)
        if initial_mode == "auto":
            # autoplay.flag: nobody at the screen, hover pauses off; video.flag: film the bot's run (omitted with --no-video).
            for flag in flags:
                open(flag, "w").close()
        else:
            driver._sync_autoplay_flag(initial_mode)
        for index in range(args.runs):
            driver.run_index = index
            driver.reset_run_tracking()
            if going and index == 0:
                driver.pending_take_over = True  # restored at the first page of the run (after Resume, if any)
            elif args.wait_run:
                if args.dry_run:
                    raise SystemExit("dry run: no run going to watch")
                print("[wait-run] waiting for you to start a run (nothing is clicked)", flush=True)
                wait_for_run(driver)
                driver.pending_take_over = True
                driver.memory = {"seed": args.seed * 1000 + index}
                driver.run_key = time.strftime("%Y%m%d_%H%M%S")
            else:
                if args.dry_run:
                    raise SystemExit("dry run: no run going to watch")
                if not autoplay.new_run(driver.bot, driver.hero, mode=driver.want_mode):
                    raise SystemExit(f"could not start a {driver.want_mode} {driver.hero} run")
                driver.memory = {"seed": args.seed * 1000 + index}
                driver.run_key = time.strftime("%Y%m%d_%H%M%S")
            driver.play_run(args.steps)
    except SystemExit as stop:
        if driver is not None:
            driver.leave_note("exit.json", reason=str(stop.code))
        raise
    except BaseException:
        # A bridge crash, an unexpected page, a KeyError: stop sending, keep what is needed to resume (--take-over).
        if driver is None:
            raise
        path = driver.leave_note("crash.json", reason="exception", traceback=traceback.format_exc())
        raise SystemExit(f"stopped on an exception; nothing more was sent. Details in {path}; resume with --take-over")
    finally:
        if driver is not None:
            driver._clear_highlight()
            for flag in flags:
                if os.path.exists(flag):
                    os.remove(flag)
            driver.bridge.close()
        stop_lock.set()
        try:
            os.remove(lock_path)
        except OSError:
            pass
        if hud is not None:
            try:
                hud.terminate()
                hud.wait(timeout=5)
            except Exception:
                try:
                    hud.kill()
                except Exception:
                    pass


def replay(args, db):
    """Offline: every decision point of a recorded session (actions.jsonl / decisions.jsonl, as check_live.py reads
    them), the champion's choice there and the commands drive.py would send, checked on that snapshot. The memory
    follows what the player did (their action mapped to the bridge's options), the commands are the policy's."""
    from check_commands import play  # noqa: PLC0415
    from check_live import actions, load_states, option_for  # noqa: PLC0415
    folder = os.path.dirname(args.replay) if args.replay.endswith(".jsonl") else args.replay
    states = load_states(folder)
    points = actions(folder, states)
    stats = collections.Counter()
    with live.Bridge(hero=args.hero, db=db) as b:
        policy = live.Champion(b.header)
        memory = {"seed": args.seed}
        seen = set()
        for seq, act in points:
            if seq in seen or (states[seq].get("player") or {}).get("hero") != args.hero:
                continue
            seen.add(seq)
            if args.limit and len(seen) > args.limit:
                break
            s = states[seq]
            run = s.get("run") or {}
            answer = b.ask("decide", s, memory)
            memory = answer["memory"]
            kind = answer["kind"]
            head = f"[{os.path.basename(folder)} seq {seq} day {run.get('day')} hour {run.get('hour')} {s['state']['name']}] {kind}"
            commands, label = [], answer.get("reason") or ""
            if answer.get("options"):
                p, _ = policy.probabilities(answer["record"])
                options = answer["options"]
                index = max(range(len(options)), key=lambda i: float(p[options[i]["record_index"]]))
                label = f"{options[index]['label']} ({float(p[options[index]['record_index']]):.2f})"
                commands = b.ask("choose", s, memory, index=index)["commands"]
                taken = option_for(answer, s, act)
                if taken is not None:
                    memory = b.ask("choose", s, memory, index=taken)["memory"]
            elif kind in ("pvp", "fight"):
                pre = b.ask("prefight", s, memory, pvp=kind == "pvp")
                memory = pre["memory"]
                after, _ = play(s, pre["commands"])
                commands = pre["commands"] + b.ask("decide", after, memory)["commands"]
            else:
                commands = answer.get("commands") or []
            _, problems = play(s, commands)
            stats[kind] += 1
            stats["commands"] += len(commands)
            stats["with problems"] += bool(problems)
            print(head, "->", label)
            for c in commands:
                print("     ", json.dumps(c, ensure_ascii=False))
            for problem in problems:
                print("      PROBLEM:", problem)
    print(dict(stats))


if __name__ == "__main__":
    main()
