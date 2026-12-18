"""The live bridge (bridge/*.cs, built by build.sh) and the champion policy, for drive.py and the checks.

    from bridge import Bridge, Champion
    with Bridge() as b:
        answer = b.ask("decide", state, memory)          # kind, record, options, commands, memory, derived
    policy = Champion(b.header)
    probs = policy.probabilities(answer["record"])      # per option of the decision, as the frozen evaluation scores them

Everything comes from .cache/live_rl: the binary (server main's sandbox + the bridge), server main's tools/rl
(model.py, bazaar_env.py: the code the frozen evaluation imports), the trial's model and the data it was scored on.
"""
import base64
import json
import os
import shlex
import shutil
import subprocess
import sys

HERE = os.path.dirname(os.path.abspath(__file__))
RESEARCH = os.path.normpath(os.path.join(HERE, "..", ".."))
CACHE = os.path.abspath(os.environ["LIVE_RL_CACHE"]) if os.environ.get("LIVE_RL_CACHE") else os.path.join(RESEARCH, ".cache", "live_rl")
DLL = os.path.abspath(os.environ["LIVE_RL_DLL"]) if os.environ.get("LIVE_RL_DLL") else os.path.join(CACHE, "bin", "BazaarSandbox.dll")
def _dotnet():
    """LIVE_RL_DOTNET, else ~/.dotnet/dotnet (macOS install), else the dotnet on PATH (Windows/Linux)."""
    explicit = os.environ.get("LIVE_RL_DOTNET")
    if explicit:
        return explicit
    home = os.path.join(os.path.expanduser("~"), ".dotnet", "dotnet" + (".exe" if os.name == "nt" else ""))
    if os.path.exists(home):
        return home
    return shutil.which("dotnet") or os.path.expanduser("~/.dotnet/dotnet")


DOTNET = _dotnet()
DATA = {
    "--db": os.path.join(CACHE, "data", "GameData.db"),
    "--ghosts": os.path.join(CACHE, "data", "ghost_pool.jsonl"),
    "--sparring-copies": os.path.join(CACHE, "model", "opponent_copies.tsv"),
    "--encounter-tiers": os.path.join(CACHE, "data", "encounter_tiers_by_day.json"),
}
VOCAB_19_2 = os.path.join(CACHE, "data", "vocab_19_2.db")
IS_S20 = os.path.exists(VOCAB_19_2)
VOCAB_DB = VOCAB_19_2 if IS_S20 else DATA["--db"]
PLACER_DIR = os.path.join(CACHE, "placer")
PLACER_SERVE = os.path.join(CACHE, "src", "tools", "placement_s20", "serve.py")
SERVER_RL = os.path.join(CACHE, "src", "tools", "rl")
MIDGAME_DIR = os.path.join(CACHE, "train_midgame")
HAS_SELL_UNIFIED = os.path.exists(os.path.join(MIDGAME_DIR, "sell_unified.py"))


def _want_sell_targets():
    env = os.environ.get("LIVE_RL_SELL_TARGETS")
    if env is not None:
        return env not in ("", "0", "false", "False")
    return HAS_SELL_UNIFIED


def placement_args(db=None):
    """CLI flags for S20 Placement v3 when present in CACHE (or LIVE_RL_PLACEMENT_MODEL is set)."""
    provider = os.environ.get("LIVE_RL_PLACEMENT_PROVIDER")
    if provider == "none":
        return []
    override = os.environ.get("LIVE_RL_PLACEMENT_MODEL")
    if override:
        return ["--placement-provider", provider or "model", "--placement-model", override]
    model_path = os.path.join(PLACER_DIR, "model.pt")
    if not (os.path.exists(model_path) and os.path.exists(PLACER_SERVE)):
        return []
    cmd = [
        sys.executable, PLACER_SERVE,
        "--model", model_path,
        "--db", db or DATA["--db"],
        "--width", os.environ.get("LIVE_RL_PLACER_WIDTH", "8"),
        "--augment-candidates", os.environ.get("LIVE_RL_PLACER_AUG", "off"),
        "--device", os.environ.get("LIVE_RL_PLACER_DEVICE", "cpu"),
        "--amp", os.environ.get("LIVE_RL_PLACER_AMP", "none"),
        "--threads", os.environ.get("LIVE_RL_PLACER_THREADS", "2"),
    ]
    critic = os.path.join(PLACER_DIR, "critic.pt")
    if os.path.exists(critic):
        cmd += ["--critic", critic]
    text_emb = os.path.join(PLACER_DIR, "card_text_emb.pt")
    if os.path.exists(text_emb):
        cmd += ["--text-emb", text_emb]
    # ModelPlacement runs the command through the platform's shell: cmd.exe on Windows, /bin/sh elsewhere.
    command = subprocess.list2cmdline(cmd) if os.name == "nt" else " ".join(shlex.quote(x) for x in cmd)
    return ["--placement-provider", provider or "model", "--placement-model", command]


def sandbox_args(command, extra=(), db=None):
    """The live build's command line with the trial's data (cwd-independent). With db, the simulator runs on that
    GameData (the live client's) and the vocabulary stays the trial's (--vocab-db)."""
    active_db = db or DATA["--db"]
    extra_list = list(extra)
    args = [DOTNET, DLL, command]
    for key, path in DATA.items():
        args += [key, active_db if key == "--db" else path]
    if os.path.realpath(VOCAB_DB) != os.path.realpath(active_db) and "--vocab-db" not in extra_list:
        args += ["--vocab-db", VOCAB_DB]
    if (IS_S20 or "LIVE_RL_EVAL_FROM" in os.environ) and "--eval-from" not in extra_list:
        args += ["--eval-from", os.environ.get("LIVE_RL_EVAL_FROM", "none")]
    if (IS_S20 or "LIVE_RL_GHOST_GAINS" in os.environ) and "--ghost-gains" not in extra_list:
        args += ["--ghost-gains", os.environ.get("LIVE_RL_GHOST_GAINS", "none")]
    if os.environ.get("LIVE_RL_SPARRING") and "--sparring-partners" not in extra_list:
        args += ["--sparring-partners", os.environ["LIVE_RL_SPARRING"]]
    if _want_sell_targets():
        if "--sell-targets" not in extra_list:
            args += ["--sell-targets"]
        if "--opt-ent" not in extra_list:
            args += ["--opt-ent"]
    if "--placement-provider" not in extra_list:
        args += placement_args(db=active_db)
    return args + extra_list


class Bridge:
    """A live-bridge process: one JSON request per line, one answer per line."""

    def __init__(self, hero="Vanessa", db=None, split="eval"):
        self.db = db or DATA["--db"]
        self._stderr_path = os.path.join(CACHE, "bridge_stderr.log")
        self._stderr = open(self._stderr_path, "w", encoding="utf-8")
        self.proc = subprocess.Popen(sandbox_args("live-bridge", ["--hero", hero, "--split", split], db=db), cwd=RESEARCH, stdin=subprocess.PIPE,
                                     stdout=subprocess.PIPE, stderr=self._stderr, text=True, bufsize=1)
        line = self.proc.stdout.readline()
        if not line:
            self._stderr.flush()
            tail = open(self._stderr_path, encoding="utf-8", errors="replace").read()[-1000:]
            raise RuntimeError(f"live-bridge exited before its header (run tools/live_rl/build.sh)\n{tail}")
        self.header = json.loads(line)

    def ask(self, op, state, memory=None, **fields):
        request = {"op": op, "state": state, "memory": memory or {}, **fields}
        self.proc.stdin.write(json.dumps(request, ensure_ascii=False) + "\n")
        self.proc.stdin.flush()
        answer = json.loads(self.proc.stdout.readline())
        if not answer.get("ok"):
            raise RuntimeError(f"bridge {op}: {answer.get('error')}")
        return answer

    def close(self):
        try:
            self.proc.stdin.close()
            self.proc.wait(timeout=10)
        except Exception:
            self.proc.kill()
        try:
            self._stderr.close()
        except Exception:
            pass

    def __enter__(self):
        return self

    def __exit__(self, *exc):
        self.close()


def server_rl():
    """Server main's tools/rl on sys.path (model.py, bazaar_env.py), as evaluate_frozen.py puts the trial's."""
    if SERVER_RL not in sys.path:
        sys.path.insert(0, SERVER_RL)
    import bazaar_env  # noqa: F401
    import model  # noqa: F401
    return sys.modules["bazaar_env"], sys.modules["model"]


def _patch_sell_unified(bazaar_env, model, torch, np, state):
    """Patch bazaar_env.record_dtype, model.FIELDS, and model.Policy for MIDGAME_SELL_UNIFIED checkpoints
    (bit-identical to train_midgame/midgame_env.py without requiring server paths)."""
    if getattr(bazaar_env, "_live_sell_patched", False):
        return
    if MIDGAME_DIR not in sys.path:
        sys.path.insert(0, MIDGAME_DIR)
    from sell_unified import EncoderLora, OptEntProj, encode_with_lora

    # Infer r and lora_r directly from checkpoint tensors so any unified checkpoint loads cleanly.
    r = int(state["opt_ent_proj.cand_proj.weight"].shape[0])
    lora_r = int(state["sell_lora.layers.0.qkv.A.weight"].shape[0])

    orig_dtype = bazaar_env.record_dtype

    def record_dtype(h):
        base = orig_dtype(h)
        extra = []
        if h.get("S"):
            extra += [("ent_sold", "u1", (h["E"],)), ("sell_row", "u1")]
        if h.get("ST"):
            extra += [("start_type", "u1")]
        if h.get("OE"):
            extra += [("opt_ent", "i1", (h["O"],))]
        return np.dtype(base.descr + extra) if extra else base

    bazaar_env.record_dtype = record_dtype
    for f in ("ent_sold", "sell_row", "opt_ent", "start_type"):
        if f not in model.FIELDS:
            model.FIELDS = tuple(model.FIELDS) + (f,)

    orig_init = model.Policy.__init__
    orig_main = model.Policy.main
    orig_encode = model.encode

    def _init(self, *a, **kw):
        orig_init(self, *a, **kw)
        if self.target_prior is None:
            return
        d = self.logit.in_features
        f_dim = a[0]["F"] if a else kw["header"]["F"]
        card_dim = self.card.embedding_dim
        ffn_dim = self.encoder.layers[0].linear1.out_features
        self._mg = None
        self.sold_embed = torch.nn.Parameter(torch.zeros(d))
        self.sell_row_embed = torch.nn.Parameter(torch.zeros(d))
        self.sell_opt_embed = torch.nn.Parameter(torch.zeros(d))
        self.opt_ent_proj = OptEntProj(d=d, card_dim=card_dim, xe=self.XE, f_dim=f_dim, r=r, dropout=0.0)
        self.sell_lora = EncoderLora(layers=len(self.encoder.layers), d=d, ffn_dim=ffn_dim, r=lora_r, dropout=0.0)
        object.__setattr__(self.encoder, "_mg_owner", self)

    def _inject(policy, tokens, b_sub):
        n_ent = b_sub["ent_type"].shape[1]
        n_opt = b_sub["mask"].shape[1]
        d = tokens.shape[-1]
        dtype = tokens.dtype
        g_raw = tokens[:, 0]
        e_raw = tokens[:, 1:1 + n_ent]
        ent_sold_f = b_sub["ent_sold"].float()
        with torch.no_grad():
            ent_cards = policy.card_vectors(b_sub["ent_card"], b_sub["ent_tier"]).float()
        sold_w = ent_sold_f / ent_sold_f.sum(dim=1, keepdim=True).clamp_min(1.0)
        e_sold = (e_raw.float() * sold_w.unsqueeze(-1)).sum(dim=1)
        c_sold = (ent_cards * sold_w.unsqueeze(-1)).sum(dim=1)
        x_sold = (b_sub["ent_x"].float() * sold_w.unsqueeze(-1)).sum(dim=1)
        opt_ent = b_sub["opt_ent"].long()
        valid_ent = (opt_ent >= 0) & (opt_ent < n_ent)
        safe_idx = opt_ent.clamp(0, max(0, n_ent - 1))
        valid_f = valid_ent.unsqueeze(-1).float()
        e_cand = e_raw.float().gather(1, safe_idx.unsqueeze(-1).expand(-1, -1, d)) * valid_f
        c_cand = ent_cards.gather(1, safe_idx.unsqueeze(-1).expand(-1, -1, policy.opt_ent_proj.card_dim)) * valid_f
        x_cand = b_sub["ent_x"].float().gather(1, safe_idx.unsqueeze(-1).expand(-1, -1, policy.XE)) * valid_f
        f_dim = b_sub["ent_feat"].shape[-1]
        f_cand = b_sub["ent_feat"].float().gather(1, safe_idx.unsqueeze(-1).expand(-1, -1, f_dim)) * valid_f
        cand_is_sold = (ent_sold_f.gather(1, safe_idx) * valid_ent.float()).unsqueeze(-1)
        proj = policy.opt_ent_proj(g_raw, e_cand, c_cand, x_cand, f_cand, cand_is_sold, e_sold, c_sold, x_sold).to(dtype)
        g = tokens[:, :1] + policy.sell_row_embed.to(dtype)[None, None, :]
        e_cond = e_raw + ent_sold_f.to(dtype).unsqueeze(-1) * policy.sold_embed.to(dtype)
        o_base = policy.sell_opt_embed.to(dtype)[None, None, :].expand(tokens.shape[0], n_opt, d)
        o_cond = o_base + valid_ent.unsqueeze(-1).to(dtype) * proj
        return torch.cat([g, e_cond, o_cond], dim=1)

    def _unified_encode(encoder, x, mask):
        owner = getattr(encoder, "_mg_owner", None)
        if owner is None or getattr(owner, "sell_lora", None) is None or owner._mg is None or not owner._mg.get("unified"):
            return orig_encode(encoder, x, mask)
        b = owner._mg["trimmed"]
        if "sell_row" not in b:
            return orig_encode(encoder, x, mask)
        sell_mask = b["sell_row"] > 0
        if not bool(sell_mask.any()):
            return orig_encode(encoder, x, mask)
        if bool(sell_mask.all()):
            return encode_with_lora(encoder, _inject(owner, x, b), mask, owner.sell_lora)
        s_idx = sell_mask.nonzero(as_tuple=True)[0]
        ns_idx = (~sell_mask).nonzero(as_tuple=True)[0]
        b_sell = {k: v.index_select(0, s_idx) for k, v in b.items()}
        out_sell = encode_with_lora(encoder, _inject(owner, x.index_select(0, s_idx), b_sell), mask.index_select(0, s_idx), owner.sell_lora)
        out_ns = orig_encode(encoder, x.index_select(0, ns_idx), mask.index_select(0, ns_idx))
        out = torch.zeros(x.shape, device=x.device, dtype=out_ns.dtype)
        out = out.index_put((ns_idx,), out_ns)
        out = out.index_put((s_idx,), out_sell.to(out.dtype))
        return out

    def _main(self, b, t, width=None, chosen=None):
        if getattr(self, "opt_ent_proj", None) is not None:
            trimmed = model.Policy.trim(b)
            self._mg = {"unified": (t is self), "trimmed": trimmed}
            try:
                return orig_main(self, b, t, width, chosen)
            finally:
                self._mg = None
        return orig_main(self, b, t, width, chosen)

    model.Policy.__init__ = _init
    model.Policy.main = _main
    model.encode = _unified_encode
    bazaar_env._live_sell_patched = True


class Champion:
    """The trial's policy as ar/evaluate_frozen.py builds it: Policy(header, **policy_config), greedy argmax over
    the legal options."""

    def __init__(self, header, device="cpu"):
        import numpy as np
        import torch
        bazaar_env, model = server_rl()
        self.np, self.torch, self.model = np, torch, model
        ckpt_path = os.path.join(CACHE, "model", "model.pt")
        try:
            state = torch.load(ckpt_path, map_location="cpu", weights_only=True)
        except TypeError:
            state = torch.load(ckpt_path, map_location="cpu")
        if "opt_ent_proj.cand_proj.weight" in state:
            _patch_sell_unified(bazaar_env, model, torch, np, state)
        self.dtype = bazaar_env.record_dtype(header)
        assert self.dtype.itemsize == header["record_bytes"], (self.dtype.itemsize, header["record_bytes"])
        config = json.load(open(os.path.join(CACHE, "model", "policy_config.json")))
        self.policy = model.Policy(header, **config)
        self.policy.load_state_dict(state, strict=True)
        self.policy.eval()
        self.device = device
        self.policy.to(device)

    def records(self, encoded):
        """base64 records (or raw bytes) -> structured numpy array."""
        raw = b"".join(base64.b64decode(r) if isinstance(r, str) else r for r in encoded)
        return self.np.frombuffer(raw, dtype=self.dtype)

    def logits(self, records):
        torch = self.torch
        with torch.inference_mode():
            logits, value = self.policy(self.model.to_tensors(records, self.device))
        mask = torch.from_numpy(self.np.array(records["mask"], copy=True)).reshape(logits.shape).to(logits.device)
        return logits.float().masked_fill(mask == 0, -1e9).cpu().numpy(), value.float().cpu().numpy()

    def probabilities(self, record):
        """Softmax over the record's options (index = record option index) and the value."""
        records = self.records([record])
        logits, value = self.logits(records)
        row = logits[0] - logits[0].max()
        p = self.np.exp(row)
        p[records["mask"][0] == 0] = 0
        return p / p.sum(), float(value[0])
