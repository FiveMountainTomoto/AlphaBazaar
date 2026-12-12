"""The Bazaar run simulator as a vectorised RL environment.

Starts `env-server` processes (sandbox/RunSim/EnvServer.cs), each hosting several runs, and
batches them: one call steps every run to its next decision. Runs inside a process take turns,
so the parallelism is the number of processes: about one per core.

    env = BazaarVecEnv(processes=8, envs_per_process=4, hero="Vanessa", split="train")
    obs = env.reset()                       # structured numpy array, one record per run
    obs = env.step(actions)                 # actions: int index into each run's options
    obs["mask"], obs["reward"], obs["done"], obs["ep_wins"] ...

A finished run comes back with done=1 and its totals (ep_wins, ep_losses, ep_days); the same
record already shows the next run's first decision. Reward is +1 per PvP win, plus with
shaping=β the potential term β·(Φ' − Φ): Φ is the board's score against the day's 3 sparring
partners, taken before each PvP (3 extra fights a day), and 0 at the end of a run.
phi_source='real' replaces the reward potential with the frozen board model's mean win
probability against a fixed sample of same-day TRAIN ghosts.
"""
import json
import select
import os
import subprocess
import sys
import tempfile
import time

import numpy as np

RESEARCH = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
SANDBOX_DLL = os.path.join(RESEARCH, "sandbox", "bin", "Release", "net9.0", "BazaarSandbox.dll")
DOTNET = os.path.expanduser("~/.dotnet/dotnet")
DEFAULT_PHI_MODEL = os.path.join(RESEARCH, "runs", "_boardvalue", "full", "decision")
GHOSTS = os.environ.get("BAZAAR_GHOSTS") or os.path.join(RESEARCH, "runtime", "data", "ghost_pool.jsonl")
# Training opponents drawn with per-board copies (env-server --opponent-copies; split train only).
OPPONENTS = os.environ.get("BAZAAR_OPPONENT_COPIES")
# G1: the policy lays out the board before each fight (env-server --placement). On for every
# environment this code starts, so the frozen evaluation plays the same game as training.
# BAZAAR_PLACEMENT: 1 (the policy picks and lays out what fights), order (the rule picks, the policy
# lays out), 0 (the rule does both, as without --placement). exp-026 plays "order": with the policy
# also picking, the players' layouts (all items fight, nothing benched) taught it nothing about benching
# and greedy train-split runs fell from 1.07 to 0.73; "order" gave 1.18 (notes/exp-026.md).
PLACEMENT = os.environ.get("BAZAAR_PLACEMENT", "0")  # exp-030: no learned placement (the split alone)
# B1 (exp-062): the last PvP's board-strength potential in global[28] (env-server --phi-feature), on
# for every environment this code starts, so the frozen evaluation sees it too. Its sparring partners
# are the train boards weighted by the trial's opponent_copies.tsv (experiment.sh writes it into the
# trial folder) in every split: an eval run never spars against held-out boards (the env-server refuses).
PHI = os.environ.get("BAZAAR_PHI", "1") != "0"
# B5 (exp-081): per option, a summary of the cards the encounter (or a shop's rerolls) could deal
# (env-server --pools, sandbox/RunSim/EncounterPools.cs); rule data only, on in every split.
POOLS = os.environ.get("BAZAAR_POOLS", "1") != "0"
# F3 (exp-082): the policy picks which board item a pedestal's or an event's upgrade or enchantment
# goes to ("target" decisions, env-server --targets); on in every split, so the evaluation plays it too.
TARGETS = os.environ.get("BAZAAR_TARGETS", "1") != "0"
# D3 v2 (exp-143): this share of training runs starts from the state of one of the env-server's own earlier
# runs at the start of a day (3 or later), wins and losses included (env-server --midgame-own). Only
# split="train" environments pass it, so the frozen evaluation always starts on day 1; converge.py's
# snapshot scoring passes midgame_own=0, and so must any analysis that wants whole runs on train boards.
MIDGAME_OWN = os.environ.get("BAZAAR_MIDGAME_OWN", "0.3")
SPARRING = os.environ.get("BAZAAR_SPARRING_COPIES") or os.path.join(RESEARCH, "opponent_copies.tsv")
# exp-171 (I-141): a PvP's training reward is the mean of its result and the wins of the 3 sparring fights Phi ran on
# the same board just before it (env-server --sparring-reward; split train with Phi only). experiment.sh sets it for
# ppo.py alone: rewards are not read anywhere else (converge.py and the evaluation count ep_wins).
SPARRING_REWARD = os.environ.get("BAZAAR_SPARRING_REWARD", "0") != "0"
# exp-172 (I-142): with the sparring reward, a PvP step's reward also loses (won - q) * Gap (env-server --luck,
# sandbox/RunSim/PvpLuck.cs: the result's worth in later wins from prestige, victories and Fates); ppo.py alone.
LUCK = os.environ.get("BAZAAR_LUCK", "0") != "0"


def sandbox_command():
    """How to start the sandbox: BAZAAR_SANDBOX names a self-contained build (the GPU server,
    which has no .NET installed); otherwise dotnet runs the local Release build."""
    if os.environ.get("BAZAAR_SANDBOX"):
        return [os.environ["BAZAAR_SANDBOX"]]
    return [DOTNET, SANDBOX_DLL]


def record_dtype(h):
    G, E, F, O = h["G"], h["E"], h["F"], h["O"]
    return np.dtype([
        ("global", "<f4", (G,)),
        ("ent_card", "<i4", (E,)), ("ent_tier", "<i4", (E,)), ("ent_type", "<i4", (E,)),
        ("ent_feat", "<f4", (E, F)),
        ("opt_kind", "<i4", (O,)), ("opt_card", "<i4", (O,)), ("opt_enc", "<i4", (O,)), ("opt_tier", "<i4", (O,)),
        ("opt_price", "<f4", (O,)), ("opt_feat", "<f4", (O, F)),
        ("mask", "u1", (O,)), ("reward", "<f4"), ("done", "u1"),
        ("ep_wins", "<i4"), ("ep_losses", "<i4"), ("ep_days", "<i4"),
    ] + ([("ent_pos", "<i4", (E,))] if h.get("P") else [])  # env-server: 1 + start socket, 0 none
      + ([("ent_x", "<f4", (E, h["XE"])), ("opt_x", "<f4", (O, h["X"]))] if h.get("XE") else [])  # enchantments, event gains
      + ([("opt_pool", "<f4", (O, h["PL"]))] if h.get("PL") else [])  # B5: what an encounter could deal
      + ([("opt_pool_card", "<i4", (O, h["PK"])), ("opt_pool_tier", "<i4", (O, h["PK"])),
          ("opt_pool_w", "<f4", (O, h["PK"]))] if h.get("PK") else [])  # exp-085: its likeliest cards
      + ([("run_seed", "<i4"), ("pvp_count", "<i4"), ("last_reward", "<f4"),
          ("last_done", "u1")] if h.get("R") else []))


class RealPhiProcess:
    """One frozen CPU model per vector environment, shared by local env-server workers."""

    def __init__(self, model, ghosts, count, eval_from):
        self.directory = tempfile.TemporaryDirectory(prefix="bazaar-phi-", dir="/tmp")
        self.path = os.path.join(self.directory.name, "model.sock")
        self.proc = None
        try:
            self.proc = subprocess.Popen(
                [sys.executable, os.path.join(RESEARCH, "tools", "rl", "real_phi.py"),
                 self.path, os.path.abspath(model), os.path.abspath(ghosts), str(count), eval_from],
                cwd=RESEARCH, stdin=subprocess.PIPE, stdout=subprocess.PIPE)
            with self.proc.stdout as stdout:
                readable, _, _ = select.select([stdout], [], [], 90)
                if not readable or stdout.readline() != b"ready\n":
                    raise RuntimeError("Real Phi CPU scorer failed to start")
        except BaseException:
            self.close()
            raise

    def close(self):
        if self.proc is not None:
            self.proc.stdin.close()
            try:
                self.proc.wait(timeout=5)
            except subprocess.TimeoutExpired:
                self.proc.kill()
                self.proc.wait()
        self.directory.cleanup()


class BazaarVecEnv:
    """`watchdog` bounds action replies in seconds (0 disables recovery).

    After a replacement, `restarted` contains its process index. Callers consume
    that set and cut/drop the affected slots before using the new initial states.
    """
    def __init__(self, processes=4, envs_per_process=8, hero="Vanessa", split="train", seed=1, command=None, shaping=0.0,
                 server="env-server", extra=(), midgame_own=None, replay=False, watchdog=0, *,
                 phi_source="sim", phi_ghosts=32, phi_model=DEFAULT_PHI_MODEL):
        self.replay = replay
        self.watchdog = float(watchdog)
        if self.watchdog < 0:
            raise ValueError("watchdog must be nonnegative")
        self.restarted = set()  # process indices; consumed by the rollout/scoring caller
        self.restart_counts = [0] * processes
        self.restart_total = 0
        self.sent_at = [time.monotonic()] * processes
        self.last_records = [None] * processes
        self.last_actions = [None] * processes
        self.buffers = [bytearray() for _ in range(processes)]
        midgame_own = (0 if replay else MIDGAME_OWN) if midgame_own is None else midgame_own
        # server="placement-arena" (G1): one episode is laying out one real board, same records.
        self.envs_per_process = envs_per_process
        base = command or sandbox_command()
        if phi_source not in ("sim", "real"):
            raise ValueError(f"Unknown Phi source: {phi_source}")
        self.real_phi = None
        extra = list(extra)
        if phi_source == "real":
            if server != "env-server":
                raise ValueError("Real Phi requires env-server")
            if type(phi_ghosts) is not int or phi_ghosts < 1:
                raise ValueError("phi_ghosts must be a positive integer")
            eval_from = extra[extra.index("--eval-from") + 1] if "--eval-from" in extra else "2026-10-13"
            self.real_phi = RealPhiProcess(phi_model, GHOSTS, phi_ghosts, eval_from)
            extra += ["--real-phi-socket", self.real_phi.path]
        self.procs = []
        try:
            self._start(base, processes, envs_per_process, hero, split, seed, shaping, server, extra, midgame_own, replay)
        except BaseException:
            self.close()
            raise

    def _start(self, base, processes, envs_per_process, hero, split, seed, shaping, server, extra, midgame_own, replay):
        for p in range(processes):
            self.procs.append(
            subprocess.Popen(base + [server, "--envs", str(envs_per_process), "--hero", hero, "--split", split,
                                     "--seed", str(seed + p * 1_000_003), "--ghosts", GHOSTS,
                                     "--shaping", repr(float(shaping))]
                             + (["--opponent-copies", OPPONENTS] if OPPONENTS and split == "train" else [])
                             + ((["--placement"] + (["order"] if PLACEMENT == "order" else []))
                                if PLACEMENT != "0" and server == "env-server" else [])
                             + (["--phi-feature", "--sparring-copies", SPARRING] if PHI and server == "env-server" else [])
                             + (["--pools"] if POOLS and server == "env-server" else [])
                             + (["--targets"] if TARGETS and server == "env-server" else [])
                             + (["--midgame-own", repr(float(midgame_own))] if float(midgame_own) > 0 and split == "train" and server == "env-server" else [])
                             + (["--sparring-reward"] if SPARRING_REWARD and PHI and split == "train" and server == "env-server" else [])
                             + (["--luck"] if LUCK and SPARRING_REWARD and PHI and split == "train" and server == "env-server" else [])
                             + (["--replay"] if replay else []) + extra,
                             cwd=RESEARCH, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                             bufsize=0 if self.watchdog else -1))
        self.commands = [list(proc.args) for proc in self.procs]
        self.seeds = [int(cmd[cmd.index("--seed") + 1]) for cmd in self.commands]
        if self.watchdog:
            for proc in self.procs:
                os.set_blocking(proc.stdout.fileno(), False)
        headers = [self._watchdog_header(p) if self.watchdog else self._header(proc)
                   for p, proc in enumerate(self.procs)]
        self.header = headers[0]
        self.dtype = record_dtype(self.header)
        assert self.dtype.itemsize == self.header["record_bytes"], (self.dtype.itemsize, self.header["record_bytes"])
        assert all(record_dtype(h) == self.dtype for h in headers)
        self.num_envs = processes * envs_per_process
        self._first = None

    @staticmethod
    def _header(proc):
        # Start-up chatter comes first; the header is the line that starts with {"G".
        while True:
            line = proc.stdout.readline()
            if not line:
                raise RuntimeError("env-server exited before its header")
            if line.startswith(b'{"G"'):
                return json.loads(line)

    def _receive(self, p, size=None, timeout=None):
        """Read raw pipe bytes with one deadline, including partial records/headers."""
        timeout = self.watchdog if timeout is None else timeout
        buf = self.buffers[p]
        fd = self.procs[p].stdout.fileno()
        while True:
            end = buf.find(b"\n") + 1 if size is None else size
            if end > 0 and len(buf) >= end:
                data = bytes(buf[:end])
                del buf[:end]
                return data
            remaining = timeout - (time.monotonic() - self.sent_at[p])
            readable, _, _ = select.select([fd], [], [], max(0, remaining))
            if readable:
                self._drain(p)
            else:
                raise TimeoutError("env-server watchdog deadline")

    def _drain(self, p):
        while True:
            try:
                data = os.read(self.procs[p].stdout.fileno(), 1 << 20)
            except BlockingIOError:
                return
            if not data:
                raise RuntimeError("env-server stopped")
            self.buffers[p].extend(data)

    def _watchdog_header(self, p):
        while True:
            # Loading the ghost pool takes longer than the short watchdogs used
            # in direct tests. Startup has a bounded minimum budget of 60s;
            # action replies always use the configured watchdog unchanged.
            line = self._receive(p, timeout=max(60, self.watchdog))
            if line.startswith(b'{"G"'):
                return json.loads(line)

    def _decoded(self, r, slot):
        g = r["global"]
        kinds = self.header["decision_kinds"]
        decision = next((kind for k, kind in enumerate(kinds)
                         if g[20 + k if k < 8 else 21 + k] > .5), None)
        def cards(kind):
            return [{"card_id": int(c), "tier": int(t)} for c, t, ty in
                    zip(r["ent_card"], r["ent_tier"], r["ent_type"]) if ty == kind]
        return dict(slot=slot, day=round(float(g[0]) * 20), hour=round(float(g[1]) * 6),
                    gold=round(float(g[2]) * 50), level=round(float(g[3]) * 10),
                    wins=round(float(g[8]) * 10), losses=round(float(g[9]) * 10),
                    board=cards(1), stash=cards(4), decision_kind=decision,
                    options=[dict(index=int(i), kind=self.header["option_kinds"][r["opt_kind"][i]],
                                  card_id=int(r["opt_card"][i]), encounter_id=int(r["opt_enc"][i]),
                                  tier=int(r["opt_tier"][i]), price=float(r["opt_price"][i]) * 20)
                             for i in np.flatnonzero(r["mask"])])

    def _restart(self, p):
        proc = self.procs[p]
        now = time.time_ns()
        evidence = dict(time_ns=now, pid=proc.pid, process=p,
                        seed=int(proc.args[proc.args.index("--seed") + 1]), command=proc.args,
                        seconds_outstanding=time.monotonic() - self.sent_at[p],
                        actions=self.last_actions[p], partial_bytes=len(self.buffers[p]),
                        slots=[self._decoded(r, p * self.envs_per_process + i)
                               for i, r in enumerate(self.last_records[p])]
                              if self.last_records[p] is not None else [])
        # Evidence is deliberately small: no process/core dump of the multi-GB server.
        directory = os.environ.get("BAZAAR_STALL_DIR")
        try:
            if directory:
                os.makedirs(directory, exist_ok=True)
                with open(os.path.join(directory, f"stall_{now}_{proc.pid}.json"), "w") as f:
                    json.dump(evidence, f, indent=2)
        finally:
            proc.kill()  # SIGKILL also works when the server is SIGSTOP'ed.
            proc.wait()
            proc.stdin.close()
            proc.stdout.close()
        self.restart_counts[p] += 1
        cmd = self.commands[p].copy()
        cmd[cmd.index("--seed") + 1] = str(self.seeds[p] + 7_777_777 * self.restart_counts[p])
        self.procs[p] = subprocess.Popen(cmd, cwd=RESEARCH, stdin=subprocess.PIPE,
                                         stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, bufsize=0)
        os.set_blocking(self.procs[p].stdout.fileno(), False)
        self.buffers[p].clear()
        self.sent_at[p] = time.monotonic()
        try:
            header = self._watchdog_header(p)
            assert record_dtype(header) == self.dtype and header["record_bytes"] == self.dtype.itemsize
            block = self._read_process(p, allow_restart=False)
        except Exception:
            replacement = self.procs[p]
            replacement.kill()
            replacement.wait()
            replacement.stdin.close()
            replacement.stdout.close()
            raise
        self.restarted.add(p)
        self.restart_total += 1
        print(f"env-server restart: process={p} pid={proc.pid} seed={cmd[cmd.index('--seed') + 1]} "
              f"outstanding={evidence['seconds_outstanding']:.1f}s", flush=True)
        return block

    def _read_process(self, p, allow_restart=True):
        size = self.dtype.itemsize * self.envs_per_process
        if self.watchdog:
            try:
                data = self._receive(p, size, timeout=max(60, self.watchdog) if not allow_restart else None)
            except TimeoutError:
                if not allow_restart:
                    raise
                return self._restart(p)
        else:
            data = self.procs[p].stdout.read(size)
        if len(data) != size:
            raise RuntimeError("env-server stopped")
        records = np.frombuffer(data, dtype=self.dtype)
        self.last_records[p] = records.copy()
        self.sent_at[p] = None
        return records

    def _read(self):
        if self.watchdog:
            # Drain every pipe while waiting, so a slow process cannot leave a
            # healthy server blocked on a full stdout pipe past its deadline.
            waiting, blocks = set(range(len(self.procs))), {}
            while waiting:
                blocks.update(self.ready(waiting))
                waiting.difference_update(blocks)
            return np.concatenate([blocks[p] for p in range(len(self.procs))])
        return np.concatenate([self._read_process(p) for p in range(len(self.procs))])

    def reset(self):
        if self._first is None:
            self._first = self._read()
        return self._first

    def step(self, actions):
        actions = np.asarray(actions, dtype="<i4").reshape(len(self.procs), self.envs_per_process)
        for p, row in enumerate(actions):  # send to all first, so they compute together
            self.send(p, row)
        return self._read()

    # exp-104 (ready-batch collection): step env-servers one at a time instead of in lockstep. A lockstep
    # step waits for the slowest of all runs (a PvP with its sparring fights), about 4x the mean.
    def send(self, p, actions):
        """Hand env-server p its runs' actions; its records come back through ready()."""
        proc = self.procs[p]
        self.sent_at[p] = time.monotonic()
        self.last_actions[p] = np.asarray(actions, dtype="<i4").tolist()
        if self.replay:
            proc.stdin.write(np.asarray([0], dtype="<i4").tobytes())
        proc.stdin.write(np.asarray(actions, dtype="<i4").tobytes())
        proc.stdin.flush()

    def send_reset(self, slot, seed, actions):
        """Replay-mode reset; consume initial records first and leave its process idle.

        The reply is one record, read with receive_reset(). Other slots do not
        advance. Default episode seeds are base + process*1_000_003 + local_slot
        + episode*envs_per_process. Replay records expose the actual run_seed,
        including after resets, so callers need not infer episode counters.
        """
        if not self.replay:
            raise ValueError("reset_to requires replay=True")
        if not 0 <= slot < self.num_envs:
            raise IndexError(slot)
        p, local = divmod(slot, self.envs_per_process)
        proc = self.procs[p]
        proc.stdin.write(np.asarray([1, local, seed, len(actions), *actions], dtype="<i4").tobytes())
        proc.stdin.flush()

    def receive_reset(self, slot):
        p = slot // self.envs_per_process
        data = self.procs[p].stdout.read(self.dtype.itemsize)
        if len(data) != self.dtype.itemsize:
            raise RuntimeError("env-server stopped during replay")
        return np.frombuffer(data, dtype=self.dtype).copy()[0]

    def reset_to(self, slot, seed, actions):
        """Reset one idle slot to an exact prefix, returning reward=done=0.

        last_reward/last_done describe only the final prefix transition (zero
        for an empty prefix); they preserve immediate candidate rewards. A
        terminal final action returns the next episode's first decision with
        last_done=1. A prefix extending past termination is rejected.
        """
        self.send_reset(slot, seed, actions)
        return self.receive_reset(slot)

    def ready(self, waiting):
        """Blocks until at least one env-server in `waiting` has answered; returns {p: its records} for every
        one that has. Each answers exactly one record block per send, so nothing sits in the pipe buffers."""
        if self.watchdog:
            size = self.dtype.itemsize * self.envs_per_process
            while True:
                out = {}
                for p in waiting:
                    # Drain again per process: replacing an earlier process may have
                    # taken time while this one finished writing its record block.
                    self._drain(p)
                    if len(self.buffers[p]) >= size:
                        out[p] = self._read_process(p)
                    elif time.monotonic() - self.sent_at[p] >= self.watchdog:
                        out[p] = self._restart(p)
                if out:
                    return out
                fds = {self.procs[p].stdout.fileno(): p for p in waiting}
                timeout = max(0, min(self.watchdog - (time.monotonic() - self.sent_at[p]) for p in waiting))
                select.select(list(fds), [], [], timeout)
        fds = {self.procs[p].stdout.fileno(): p for p in waiting}
        readable, _, _ = select.select(list(fds), [], [])
        size = self.dtype.itemsize * self.envs_per_process
        out = {}
        for fd in readable:
            data = self.procs[fds[fd]].stdout.read(size)
            if len(data) != size:
                raise RuntimeError("env-server stopped")
            p = fds[fd]
            out[p] = np.frombuffer(data, dtype=self.dtype)
            self.last_records[p] = out[p].copy()
            self.sent_at[p] = None
        return out

    def close(self):
        for proc in self.procs:
            try:
                proc.stdin.close()
                proc.wait(timeout=10)
            except Exception:
                proc.kill()
                proc.wait()
            finally:
                proc.stdout.close()
        if self.real_phi is not None:
            self.real_phi.close()


def random_actions(obs, rng):
    """A uniformly random legal option for each run."""
    out = np.zeros(len(obs), dtype=np.int32)
    for i, mask in enumerate(obs["mask"]):
        legal = np.flatnonzero(mask)
        out[i] = rng.choice(legal) if len(legal) else 0
    return out


if __name__ == "__main__":
    import argparse
    import time

    parser = argparse.ArgumentParser()
    parser.add_argument("--processes", type=int, default=4)
    parser.add_argument("--envs", type=int, default=4)
    parser.add_argument("--steps", type=int, default=300)
    args = parser.parse_args()
    env = BazaarVecEnv(args.processes, args.envs)
    rng = np.random.default_rng(0)
    obs = env.reset()
    print("header:", {k: v for k, v in env.header.items() if k not in ("decision_kinds", "option_kinds", "heroes")})
    start, finished = time.time(), []
    for _ in range(args.steps):
        obs = env.step(random_actions(obs, rng))
        finished += [(int(w), int(d)) for w, d, done in zip(obs["ep_wins"], obs["ep_days"], obs["done"]) if done]
    elapsed = time.time() - start
    steps = args.steps * env.num_envs
    print(f"{steps} decisions in {elapsed:.1f}s = {steps / elapsed:.0f} decisions/s; {len(finished)} runs finished, "
          f"{len(finished) / elapsed:.2f} runs/s; wins per run {np.mean([w for w, _ in finished]) if finished else float('nan'):.2f}, "
          f"last day {np.mean([d for _, d in finished]) if finished else float('nan'):.1f}")
    env.close()
