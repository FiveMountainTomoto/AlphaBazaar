"""Entity-transformer policy for the env-server's records.

Tokens: one global token (gold, day, level, hero, which decision...), one per owned entity
(board items, skills, socket effects: card embedding + tier + kind + the card's numbers), and one
per option of the current decision (option kind, card or encounter embedding, tier, price, card
numbers). A small transformer mixes them; each option token gives one logit (illegal options
masked), the global token gives the value. The parameter count does not grow with the card pool
beyond the embedding table.
"""
import numpy as np
import torch
import torch.nn as nn
from conditional_pool import attention_delta
from action_factorization import factorized_logits
from card_constraints import DIM as CONSTRAINT_DIM

# The encoder's inference fast path (eval mode) turns a float attention mask that is nonzero
# everywhere (the G3 relation bias once trained) into NaN for every row; the regular path is exact.
torch.backends.mha.set_fastpath_enabled(False)

FIELDS = ("global", "ent_card", "ent_tier", "ent_type", "ent_feat", "ent_x", "ent_pos", "opt_kind", "opt_card", "opt_enc",
          "opt_tier", "opt_price", "opt_feat", "opt_x", "opt_pool", "opt_pool_card", "opt_pool_tier", "opt_pool_w", "mask", "patch")


def to_tensors(records, device):
    """Structured numpy records (any leading shape) -> dict of tensors, flattened to a batch."""
    out = {}
    for name in FIELDS:
        if name not in records.dtype.names:
            continue
        array = np.ascontiguousarray(records[name])
        array = array.reshape((-1,) + array.shape[records.ndim:])
        tensor = torch.from_numpy(array.astype(np.int64 if array.dtype.kind in "iu" else np.float32))
        out[name] = tensor.to(device)
    return out


def struct_vectors(m, index, tier):
    """Card vectors from structure (G2), computed once per distinct (card, tier) in the batch; m
    holds struct_idx, struct_num, struct_emb, struct_numbers, card_mixer, card_out."""
    key = index * 6 + tier.clamp(0, 5)
    unique, inverse = torch.unique(key.reshape(-1), return_inverse=True)
    card, t = unique // 6, unique % 6
    idx = m.struct_idx[card]
    tokens = m.struct_emb(idx).sum(-2) + m.struct_numbers(m.struct_num[card, t])
    present = idx[:, :, 0] > 0
    has_any = present[:, 0]
    present = present.clone()
    present[:, 0] = True  # rows without tokens (none, encounters) would mask everything
    mixed = m.card_mixer(tokens, src_key_padding_mask=~present)
    pooled = (mixed * present.unsqueeze(-1)).sum(1) / present.sum(1, keepdim=True)
    vectors = m.card_out(pooled) * has_any.unsqueeze(-1)
    return vectors[inverse].reshape(*index.shape, -1)


def encode(encoder, x, mask):
    """nn.TransformerEncoder (post-norm, ReLU, no dropout) with a float attention mask [B, H, L, L]:
    the same layers and weights as encoder(x, mask=mask.flatten(0, 1)), the attention computed with
    scaled_dot_product_attention directly. Under autocast the mask is cast once, not in every layer."""
    B, L, d = x.shape
    if torch.is_autocast_enabled(x.device.type):
        mask = mask.to(torch.get_autocast_dtype(x.device.type))
    for layer in encoder.layers:
        sa = layer.self_attn
        assert not layer.norm_first and layer.dropout.p == 0
        qkv = torch.nn.functional.linear(x, sa.in_proj_weight, sa.in_proj_bias)
        q, k, v = qkv.view(B, L, 3, sa.num_heads, d // sa.num_heads).permute(2, 0, 3, 1, 4)
        a = torch.nn.functional.scaled_dot_product_attention(q, k, v, attn_mask=mask)
        x = layer.norm1(x + sa.out_proj(a.transpose(1, 2).reshape(B, L, d)))
        x = layer.norm2(x + layer.linear2(layer.activation(layer.linear1(x))))
    return x if encoder.norm is None else encoder.norm(x)


class CardEncoder(nn.Module):
    """The id-free card encoder (G2) on its own, for a placer next to a card-id model."""

    def __init__(self, vocab, card_struct, card_dim):
        super().__init__()
        S, T, M, NUM = card_struct
        self.register_buffer("struct_idx", torch.zeros(vocab, T, M, dtype=torch.long))
        self.register_buffer("struct_num", torch.zeros(vocab, 6, T, NUM))
        self.struct_emb = nn.Embedding(S + 1, card_dim, padding_idx=0)
        self.struct_numbers = nn.Linear(NUM, card_dim)
        self.card_mixer = nn.TransformerEncoderLayer(card_dim, 2, 2 * card_dim, dropout=0.0, batch_first=True)
        self.card_out = nn.Linear(card_dim, card_dim)

    def forward(self, index, tier):
        return struct_vectors(self, index, tier)


class PlacementCardEncoder(nn.Module):
    """G2a: the placement model's card encoder (tools/placement_model/model.py CardEncoder), same
    parameter names, shapes and computation, so its pretrained weights (`cards.*` of
    .cache/placement_model/model_5.pt, idx and num buffers included) load as they are: a token is
    the sum of its structure-id embeddings, its numbers' projection and its slot's embedding; a
    4-head attention layer mixes a card's tokens and the card token's output is the card's vector.
    Computed once per distinct (card, tier) in the batch; rows without tokens (padding, monsters,
    encounters) give zero, as G2's struct_vectors does."""

    def __init__(self, vocab, card_struct, card_dim, constraints=False):
        super().__init__()
        S, T, M, NUM = card_struct
        self.register_buffer("idx", torch.zeros(vocab, T, M, dtype=torch.long))
        self.register_buffer("num", torch.zeros(vocab, 6, T, NUM))
        self.structure = nn.Embedding(S + 1, card_dim, padding_idx=0)
        self.numbers = nn.Linear(NUM, card_dim)
        self.slot = nn.Embedding(T, card_dim)
        self.mix = nn.TransformerEncoderLayer(card_dim, 4, 2 * card_dim, dropout=0.0, batch_first=True)
        self.constraint_in = None
        if constraints:
            self.register_buffer("constraints", torch.zeros(vocab, 6, CONSTRAINT_DIM))
            with torch.random.fork_rng(devices=[]):
                self.constraint_in = nn.Linear(CONSTRAINT_DIM, card_dim, bias=False)
            nn.init.zeros_(self.constraint_in.weight)

    def forward(self, index, tier):
        key = index * 6 + tier.clamp(0, 5)
        if not torch.is_grad_enabled():
            # exp-121: without gradients (the actor, snapshots, evaluation) every (card, tier) comes from
            # a table of all of them, rebuilt when a weight changes; B5 v2's pool cards made the
            # per-batch encoding the actor's largest cost.
            return self.table()[key]
        unique, inverse = torch.unique(key.reshape(-1), return_inverse=True)
        return self.encode(unique)[inverse].reshape(*index.shape, -1)

    def encode(self, key):
        """Vectors of distinct (card, tier) keys (card * 6 + tier)."""
        card, t = key // 6, key % 6
        ids = self.idx[card]
        tokens = self.structure(ids).sum(2) + self.numbers(self.num[card, t]) + self.slot.weight
        empty = ids[:, :, 0] == 0
        has_any = ~empty[:, 0]
        empty[:, 0] = False  # keep the card token so a row never masks everything
        mixed = self.mix(tokens, src_key_padding_mask=empty)
        vector = mixed[:, 0] * has_any.unsqueeze(-1).to(mixed.dtype)
        if self.constraint_in is not None:
            vector = vector + self.constraint_in(self.constraints[card, t])
        return vector

    def table(self):
        """Vectors of every (card, tier), cached until a parameter or buffer changes in place (an
        optimizer step, load_state_dict) or the device or autocast setting does. Not in state_dict."""
        dtype = torch.get_autocast_dtype(self.idx.device.type) if torch.is_autocast_enabled(self.idx.device.type) else None
        version = tuple((v._version, v.data_ptr()) for v in list(self.parameters()) + list(self.buffers())) + (dtype,)
        if getattr(self, "_table_version", None) != version:
            keys = torch.arange(self.idx.shape[0] * 6, device=self.idx.device)
            self._table = torch.cat([self.encode(k) for k in keys.split(4096)])
            self._table_version = version
        return self._table


class BoardContext(nn.Module):
    """exp-109: the placement model's lineup reader (tools/placement_model/model.py Placer.encode),
    same parameter names and shapes, so `tier.*`, `ench.*`, `cells.*`, `role.*`, `socket.*`, `hero.*`,
    `numbers.*` and `encoder.*` of .cache/placement_model/model_5.pt load as they are. It reads the
    held items (board and stash), skills and socket effects with a global token (hero, day, unlocked
    sockets, level), as the placement model does, and returns that global token's output and every
    entity's (zero for entities it does not read: the shop window, padding): what each card is in this
    lineup, learnt from 730k scored layouts. The card vectors are the shared G2a encoder's."""

    # EnvServer's enchantment one-hot order (Encoder.Enchantments).
    ENCHANTMENTS = ["Heavy", "Icy", "Turbo", "Shielded", "Toxic", "Fiery", "Mossy", "Restorative", "Obsidian",
                    "Deadly", "Shiny", "Radiant", "Golden"]

    def __init__(self, d=128, layers=3, heads=4, run_features=0, v3_context=False):
        super().__init__()
        self.tier = nn.Embedding(6, d)
        self.ench = nn.Embedding(22, d)
        self.cells = nn.Embedding(4, d)
        self.role = nn.Embedding(4, d)  # 0 global, 1 item, 2 skill, 3 socket effect
        self.socket = nn.Embedding(11, d)  # a socket effect's socket + 1 (= its ent_pos)
        self.hero = nn.Embedding(17, d)
        self.v3_context = v3_context
        self.numbers = nn.Linear(21 if v3_context else 4, d)
        self.run_features = run_features
        self.run_in = nn.Linear(run_features, d, bias=False) if run_features else None
        if self.run_in is not None:
            nn.init.zeros_(self.run_in.weight)
        layer = nn.TransformerEncoderLayer(d, heads, 4 * d, dropout=0.0, batch_first=True)
        self.encoder = nn.TransformerEncoder(layer, layers, enable_nested_tensor=False)
        # Our enchantment (one-hot index + 1, 0 none) -> the placement model's index; its hero index.
        self.register_buffer("ench_map", torch.zeros(len(self.ENCHANTMENTS) + 1, dtype=torch.long))
        self.register_buffer("hero_index", torch.zeros((), dtype=torch.long))

    def load(self, path, hero="Vanessa"):
        ckpt = torch.load(path, map_location="cpu", weights_only=False)
        own = set(self.state_dict()) - {"ench_map", "hero_index"}
        self.load_state_dict({k: v for k, v in ckpt["state"].items() if k in own}, strict=False)
        missing = own - set(ckpt["state"]) - {"run_in.weight"}
        assert not missing, missing
        names = ckpt["names"]
        with torch.no_grad():
            for i, e in enumerate(self.ENCHANTMENTS):
                self.ench_map[i + 1] = names["ench"].index(e) if e in names["ench"] else 0
            self.hero_index.fill_(names["hero"].index(hero))
        return len(own)

    def forward(self, cards, b, XE):
        kind = b["ent_type"]
        piece, skill, effect = (kind == 1) | (kind == 4), kind == 2, kind == 3
        read = piece | skill | effect
        tier = b["ent_tier"].clamp(0, 5)
        if XE:
            onehot = b["ent_x"][..., :len(self.ENCHANTMENTS)]
            ench = torch.where(onehot.amax(-1) > 0.5, onehot.argmax(-1) + 1, torch.zeros_like(tier))
        else:
            ench = torch.zeros_like(tier)
        cells = (b["ent_feat"][..., 0] * 3).round().long().clamp(0, 3)
        pos = b.get("ent_pos")
        pos = torch.zeros_like(tier) if pos is None else pos.clamp(0, 10)
        role = piece.long() + 2 * skill.long() + 3 * effect.long()
        tokens = (cards + self.tier(tier) + self.role(role)
                  + piece.unsqueeze(-1) * (self.ench(self.ench_map[ench]) + self.cells(cells))
                  + effect.unsqueeze(-1) * self.socket(pos))
        if self.run_in is not None and "ent_x" in b:
            tokens = tokens + self.run_in(b["ent_x"][..., -self.run_features:])
        g = b["global"]
        level, day = (g[:, 3] * 10).round(), (g[:, 0] * 20).round()
        low, high = (4 - level).clamp(min=0), (5 + level).clamp(max=9)
        numbers = torch.stack([day / 10, low / 9, high / 9, level / 10], -1)
        if self.v3_context:
            # v3 named columns: day/low/high/level, horizon, defense, log-health,
            # gold, income, regen, Custom_0..10. Last twelve are unobserved here.
            extra = torch.stack([torch.ones_like(day), torch.ones_like(day),
                                 torch.log1p((g[:, 6] * 3000).clamp_min(0)) / 10,
                                 g[:, 2] * .5, g[:, 5] * 2], -1)
            numbers = torch.cat([numbers, extra, torch.zeros_like(g[:, :12])], -1)
        top = self.hero(self.hero_index.expand(g.shape[0])) + self.numbers(numbers) + self.role.weight[0]
        tokens = torch.cat([top.unsqueeze(1), tokens], 1)
        padding = torch.cat([torch.zeros_like(read[:, :1]), ~read], 1)
        mixed = self.encoder(tokens, src_key_padding_mask=padding)
        return mixed[:, 0], mixed[:, 1:] * read.unsqueeze(-1).to(mixed.dtype)


class Policy(nn.Module):
    # Relations between two placed entities (positions=True): same item, adjacent on the right /
    # left, one cell between them (a small item) on the right / left, further right / left, item sits on the
    # socket effect, socket effect under the item. Anything else (unplaced, global, options) is 0.
    RELATIONS = 10

    def __init__(self, header, d=128, layers=2, heads=4, card_dim=64, card_struct=None, positions=False, placer=False,
                 placer_struct=None, split=False, card_encoder="g2", board_context=False, after_critic=False, return_bins=0, conditional_pool=False,
                 after_return_bins=0, card_constraints=False, stage_actor=False, v3_context=False, input_masks=False, factorized_actions=False, patch_embedding=False):
        super().__init__()
        F, G, self.X, self.XE = header["F"], header["G"], header.get("X", 0), header.get("XE", 0)
        # XR columns after the legacy block are the card's economic state (EnvServer.Encoder.RunState: quest
        # progress, economic counters, sell value, bought this visit); XC follows for combat. They go through their own
        # layer, zero at the start, so the rest of entity_in computes exactly what a checkpoint from
        # before them computed: such a checkpoint loads (load_state_dict fills the layer with zeros) and
        # acts the same, bit for bit.
        self.XR = header.get("XR", 0)
        self.XC = header.get("XC", 0)
        self.card = nn.Embedding(header["vocab"], card_dim, padding_idx=0)
        # card_struct = [S, tokens, M, NUM] (tools/rl/card_struct.py): cards (board, stash, skills,
        # shop and loot offers) are encoded from what they do, never from their id. Each card is a
        # card token plus one token per ability or aura: a bag of structure ids and the numbers it
        # uses at the card's tier; a small attention layer mixes a card's tokens, the mean is the
        # card's vector. The id embedding above is then only used for encounters (opt_enc).
        # card_encoder="placement" (G2a): the same card_struct features through the placement model's
        # card encoder (PlacementCardEncoder, card_dim 128 to load its pretrained weights) instead.
        self.card_struct = card_struct
        self.cards = None
        if card_struct and card_encoder == "placement":
            self.cards = PlacementCardEncoder(header["vocab"], card_struct, card_dim, constraints=card_constraints)
        elif card_struct:
            S, T, M, NUM = card_struct
            self.register_buffer("struct_idx", torch.zeros(header["vocab"], T, M, dtype=torch.long))
            self.register_buffer("struct_num", torch.zeros(header["vocab"], 6, T, NUM))
            self.struct_emb = nn.Embedding(S + 1, card_dim, padding_idx=0)
            self.struct_numbers = nn.Linear(NUM, card_dim)
            self.card_mixer = nn.TransformerEncoderLayer(card_dim, 2, 2 * card_dim, dropout=0.0, batch_first=True)
            self.card_out = nn.Linear(card_dim, card_dim)
        if card_constraints and self.cards is None:
            raise ValueError("card_constraints needs the placement card encoder")
        self.tier = nn.Embedding(6, 8)
        # 1 board, 2 skill, 3 socket effect, 4 stash; 5 the shop window (header W: offers too dear to buy yet)
        self.entity_kind = nn.Embedding(6 if header.get("W") else 5, 8)
        self.option_kind = nn.Embedding(len(header["option_kinds"]), 16)
        self.entity_in = nn.Linear(card_dim + 8 + 8 + F + self.XE - self.XR - self.XC, d)
        self.entity_run = None
        if self.XR:
            self.entity_run = nn.Linear(self.XR, d, bias=False)
            nn.init.zeros_(self.entity_run.weight)
        self.option_in = nn.Linear(16 + card_dim * 2 + 8 + 1 + F + self.X, d)
        # B5 (header PL): per option, what the encounter could deal (EncounterPools), added to the option
        # token. Zero-initialised, so a checkpoint without it loads (strict=False) and starts unchanged.
        self.PL = header.get("PL", 0)
        if self.PL:
            self.pool_in = nn.Linear(self.PL, d)
            nn.init.zeros_(self.pool_in.weight)
            nn.init.zeros_(self.pool_in.bias)
        # exp-112 (exp-085, header PK): the likeliest cards an option's encounter deals, as the share-weighted
        # mean of this model's own card vectors (G2a's encoder) and tier embeddings, into the option token.
        # Zero-initialised.
        self.PK = header.get("PK", 0)
        if self.PK:
            self.pool_cards_in = nn.Linear(card_dim + 8, d)
            nn.init.zeros_(self.pool_cards_in.weight)
            nn.init.zeros_(self.pool_cards_in.bias)
        self.global_in = nn.Linear(G, d)
        self.patch_embedding = nn.Embedding(4, d) if patch_embedding else None
        if self.patch_embedding is not None:
            nn.init.zeros_(self.patch_embedding.weight)
        self.input_masks = input_masks
        if input_masks:
            self.global_missing = nn.Linear(G, d, bias=False)
            self.entity_missing = nn.Linear(self.XE, d, bias=False)
            self.option_missing = nn.Linear(1 + self.X, d, bias=False)
            for module in (self.global_missing, self.entity_missing, self.option_missing):
                nn.init.zeros_(module.weight)
        layer = nn.TransformerEncoderLayer(d, heads, 4 * d, dropout=0.0, batch_first=True)
        self.encoder = nn.TransformerEncoder(layer, layers, enable_nested_tensor=False)
        # exp-109: the placement model's lineup reader (BoardContext) on the G2a card vectors; its
        # per-entity output goes into the entity tokens, its global token's into the global token,
        # each through a zero-initialised layer, so a model without it loads and starts unchanged.
        self.ctx = None
        if board_context:
            assert self.cards is not None and card_dim == 128, "board_context needs G2a's card encoder"
            self.ctx = BoardContext(card_dim, run_features=self.XC, v3_context=v3_context)
            self.ctx_in = nn.Linear(card_dim, d)
            self.ctx_top = nn.Linear(card_dim, d)
            for layer_ in (self.ctx_in, self.ctx_top):
                nn.init.zeros_(layer_.weight)
                nn.init.zeros_(layer_.bias)
        # G3: where things sit. ent_pos is 1 + the start socket of a fighting board item or of a
        # socket effect, 0 otherwise (records without it read as all 0). An absolute embedding per
        # socket (and "on the board but not fighting"), and a learned per-head attention bias by
        # relation (Shaw et al. 2018), so the encoder sees who is adjacent to whom. Zero-initialised:
        # a model without positions loads unchanged (strict=False) and starts as it was.
        self.heads, self.positions = heads, positions
        if positions:
            self.slot = nn.Embedding(2 * 11 + 1, d)
            self.relation = nn.Embedding(self.RELATIONS, heads)
            nn.init.zeros_(self.slot.weight)
            nn.init.zeros_(self.relation.weight)
        self.logit = nn.Linear(d, 1)
        self.value = nn.Sequential(nn.Linear(d, d), nn.Tanh(), nn.Linear(d, 1))
        # exp-179 (I-148): an afterstate critic. Per option, Q(s, o) = V(s) (no gradient) + after(option token): the
        # expected value once o is chosen, before what it reveals (the shop's new offers, a fight, loot, level-up
        # offers) is drawn. ppo.py --after-lambda mixes it into the advantages so that one draw's luck reaches the
        # earlier decisions less. Zero-initialised last layer: Q = V at the start. Unused by the evaluation.
        # forward() keeps returning (logits, value); with want_q set it also leaves Q per option in self.q.
        self.after = None
        if after_critic:
            self.after = nn.Sequential(nn.Linear(d, d), nn.Tanh(), nn.Linear(d, 1))
            nn.init.zeros_(self.after[2].weight)
            nn.init.zeros_(self.after[2].bias)
        self.return_bins = return_bins
        if return_bins not in (0, 51):
            raise ValueError("return_bins must be 0 or 51")
        self.return_head = None
        if return_bins:
            # A training-only auxiliary classifier. Preserve all original RNG draws.
            with torch.random.fork_rng(devices=[]):
                self.return_head = nn.Linear(d, return_bins)
            nn.init.zeros_(self.return_head.weight)
            nn.init.zeros_(self.return_head.bias)
        self.want_return_logits, self.return_logits = False, None
        if after_return_bins not in (0, 51) or (after_return_bins and self.after is None):
            raise ValueError("after_return_bins must be 0, or 51 with after_critic")
        self.after_return_bins = after_return_bins
        self.after_return_head = None
        if after_return_bins:
            with torch.random.fork_rng(devices=[]):
                self.after_return_head = nn.Linear(d, after_return_bins)
            nn.init.zeros_(self.after_return_head.weight)
            nn.init.zeros_(self.after_return_head.bias)
        # A learner-only readout of the selected option; actions never enter policy tokens.
        self.after_return_actions, self.after_return_logits = None, None
        self.conditional_pool = conditional_pool
        self.pool_query, self.pool_residual = None, None
        if conditional_pool:
            if not self.PK:
                raise ValueError("conditional_pool needs existing PK observations")
            with torch.random.fork_rng(devices=[]):
                self.pool_query = nn.Linear(d, card_dim + 8)
                self.pool_residual = nn.Linear(card_dim + 8, d, bias=False)
            nn.init.zeros_(self.pool_residual.weight)
        if type(stage_actor) is not bool:
            raise ValueError("stage_actor must be a boolean")
        self.stage_actor = stage_actor
        self.stage_columns = tuple(29 if name == "target" else 20 + i
                                   for i, name in enumerate(header["decision_kinds"]))
        if stage_actor and self.stage_columns != (*range(20, 28), 29):
            raise ValueError("stage_actor needs the current nine-decision header")
        self.stage_logit = None
        if stage_actor:
            # Stage-common biases cancel in the categorical distribution.
            with torch.random.fork_rng(devices=[]):
                self.stage_logit = nn.Linear(d, 9, bias=False)
            nn.init.zeros_(self.stage_logit.weight)
        self.factorized_actions = factorized_actions
        self.kind_gate = None
        if factorized_actions:
            with torch.random.fork_rng(devices=[]):
                self.kind_gate = nn.Linear(d, len(header["option_kinds"]))
            nn.init.zeros_(self.kind_gate.weight)
            nn.init.zeros_(self.kind_gate.bias)
        self.want_q, self.q = False, None
        # G1 split: the shop and economy decisions (shop, event_offer, loot: buy, sell, reroll, leave,
        # take a card) get their own copy of the trunk (Trunk: input layers, encoder, logit and value
        # heads); the rest (encounter, event_step, levelup, monster) keep the original. Card encoder and
        # small embeddings stay shared. The copy starts equal to the original (copy_split, on resume).
        # F3 (exp-087): at a "target" decision the rule's pick (option 0, the bot's Score order) starts
        # with a learned logit bonus, so PPO begins from the rule's choice instead of a near-random one
        # (exp-082: the imitation never saw target options and picked the rule's item half the time).
        self.target_prior = None
        if "target" in header["decision_kinds"]:
            self.target_decision = 29  # global[29]: past Phi's 28 (EnvServer)
            self.target_prior = nn.Parameter(torch.tensor(3.0))
        self.econ = None
        if split:
            kinds = header["decision_kinds"]
            self.econ_kinds = [20 + kinds.index(k) for k in ("shop", "event_offer", "loot")]
            self.econ = Trunk(self)
        # G1: "place" decisions (env-server --placement) go to their own trunk and head, which
        # share only the card encoder and the small embeddings with the rest. The value stays the
        # main trunk's (one value function for the whole run).
        self.placer = None
        if placer:
            self.place_decision = 20 + header["decision_kinds"].index("place")
            self.place_option = header["option_kinds"].index("place")
            # Without card_struct (a card-id model) the placer gets its own id-free card encoder
            # (placer_struct, the same shape), so it can learn from every hero's boards.
            own = CardEncoder(header["vocab"], placer_struct, card_dim) if placer_struct and not card_struct else None
            self.placer = PlaceTrunk(d, layers, heads, card_dim, F, G, len(header["option_kinds"]), own)

    def load_state_dict(self, state_dict, *args, **kwargs):
        """A checkpoint from before the run state (no entity_run): its layers start at zero, as a new
        model's do, so it acts exactly as it did (ar/evaluate_frozen.py loads strict)."""
        state = dict(state_dict)
        for k, v in self.state_dict().items():
            if (k.endswith("entity_run.weight") or k.endswith("ctx.run_in.weight") or k.endswith("patch_embedding.weight")) and k not in state:
                state[k] = torch.zeros_like(v)
        return super().load_state_dict(state, *args, **kwargs)

    def set_card_struct(self, idx, num):
        self.struct_idx.copy_(torch.as_tensor(idx, dtype=torch.long))
        self.struct_num.copy_(torch.as_tensor(num, dtype=torch.float32))

    def load_placement_cards(self, path):
        """G2a: the placement model's card encoder (its `cards.*`, struct tables included)."""
        state = torch.load(path, map_location="cpu", weights_only=False)["state"]
        cards = {k[len("cards."):]: v for k, v in state.items() if k.startswith("cards.")}
        if self.cards.constraint_in is None:
            self.cards.load_state_dict(cards)  # strict: same names and shapes
        else:
            missing, unexpected = self.cards.load_state_dict(cards, strict=False)
            assert set(missing) in (set(), {"constraints", "constraint_in.weight"}) and not unexpected, (missing, unexpected)
        return len(cards)

    def freeze_cards(self, frozen):
        """G2a: keep the pretrained card encoder (and exp-109's lineup reader) fixed (no gradients) or let it learn."""
        for p in list(self.cards.parameters()) + (list(self.ctx.parameters()) if self.ctx is not None else []):
            p.requires_grad_(not frozen)

    def card_vectors(self, index, tier):
        """Card vectors from structure, computed once per distinct (card, tier) in the batch."""
        if not self.card_struct:
            return self.card(index)
        if self.cards is not None:
            return self.cards(index, tier)
        return struct_vectors(self, index, tier)

    def place(self, b, entities, padding):
        """Add slot embeddings to the entity tokens; the attention mask [B, H, L, L] over global +
        entities + options: the per-head relation bias (relation 0 between anything but two placed
        entities), -inf at padded keys: one gather from the relation table with a -inf row appended,
        laid out [B, H, L, L] (no masked_fill and flatten copies)."""
        pos = b.get("ent_pos")
        if pos is None:
            pos = torch.zeros_like(b["ent_type"])
        kind = b["ent_type"]
        board, socket = kind == 1, kind == 3
        slot = torch.where(board, torch.where(pos > 0, pos, torch.full_like(pos, 11)),
                           torch.where(socket & (pos > 0), 11 + pos, torch.zeros_like(pos)))
        entities = entities + self.slot(slot)
        B, E = pos.shape
        L = padding.shape[1]
        ids = torch.zeros(B, L, L, dtype=torch.long, device=pos.device)
        ids[:, 1:1 + E, 1:1 + E] = Policy.relations(pos, kind, b["ent_feat"][..., 0])  # global first, options last
        ids.masked_fill_(padding[:, None, :], Policy.RELATIONS)
        # A gather along the table's last dim: its backward is a scatter_add per (row, head), several
        # times cheaper than the embedding's backward over B * L * L ids (exp-093).
        w = self.relation.weight
        table = torch.cat([w, torch.full_like(w[:1], float("-inf"))]).t()  # [H, RELATIONS + 1]
        H = table.shape[0]
        mask = table.unsqueeze(0).expand(B, H, -1).gather(2, ids.view(B, 1, L * L).expand(B, H, L * L))
        return entities, mask.view(B, H, L, L)

    @staticmethod
    def relations(pos, kind, cells_feat):
        """[B, E, E] relation ids between entities (see RELATIONS)."""
        board, socket = kind == 1, kind == 3
        cells = (cells_feat * 3).round().long().clamp(min=1)
        start = pos - 1
        item = board & (pos > 0)
        sock = socket & (pos > 0)
        s_i, s_j = start[:, :, None], start[:, None, :]
        e_i = (start + cells)[:, :, None]
        e_j = (start + cells)[:, None, :]
        both = item[:, :, None] & item[:, None, :]
        gap_right = s_j - e_i  # j to the right of i: cells between them
        gap_left = s_i - e_j
        rel = torch.zeros_like(both, dtype=torch.long)
        rel = torch.where(both & (gap_right > 1), torch.full_like(rel, 6), rel)
        rel = torch.where(both & (gap_left > 1), torch.full_like(rel, 7), rel)
        rel = torch.where(both & (gap_right == 1), torch.full_like(rel, 4), rel)
        rel = torch.where(both & (gap_left == 1), torch.full_like(rel, 5), rel)
        rel = torch.where(both & (gap_right == 0), torch.full_like(rel, 2), rel)
        rel = torch.where(both & (gap_left == 0), torch.full_like(rel, 3), rel)
        n = pos.shape[1]
        eye = torch.eye(n, dtype=torch.bool, device=pos.device)[None]
        rel = torch.where(both & eye, torch.ones_like(rel), rel)
        covers = (s_j >= s_i) & (s_j < e_i)  # socket j under item i
        rel = torch.where(item[:, :, None] & sock[:, None, :] & covers, torch.full_like(rel, 8), rel)
        covered = (s_i >= s_j) & (s_i < e_j)
        return torch.where(sock[:, :, None] & item[:, None, :] & covered, torch.full_like(rel, 9), rel)

    def forward(self, b):
        self.q = None
        self.return_logits = None
        self.after_return_logits = None
        chosen = self.after_return_actions
        if chosen is not None:
            if self.after_return_head is None or chosen.shape != (len(b["mask"]),) or chosen.dtype != torch.long:
                raise ValueError("selected after-return readout needs a configured head and long [batch] actions")
            if bool(((chosen < 0) | (chosen >= b["mask"].shape[1])).any()):
                raise ValueError("after-return action out of bounds")
            if not bool((b["mask"].gather(1, chosen[:, None]) != 0).all()):
                raise ValueError("after-return action must be legal")
        if self.econ is None:
            logits, value = self.main(b, self, chosen=chosen)
            q = self.q_part
            self.return_logits = self.return_part
            self.after_return_logits = self.after_return_part
        else:
            econ = (b["global"][:, self.econ_kinds] > 0.5).any(1)
            logits = torch.full_like(b["mask"], -1e9, dtype=torch.float32)
            value = torch.zeros_like(b["global"][:, 0])
            q = torch.zeros_like(logits) if self.want_q and self.after is not None else None
            aux = (torch.zeros(len(value), self.return_bins, device=value.device)
                   if self.want_return_logits and self.return_head is not None else None)
            after_aux = torch.zeros(len(value), self.after_return_bins, device=value.device) if chosen is not None else None
            # Trim the all-padding columns before copying each trunk's rows (main trims again, to its rows).
            trimmed = Policy.trim(b)
            for rows, trunk in ((~econ, self), (econ, self.econ)):
                idx = rows.nonzero(as_tuple=True)[0]
                if len(idx):
                    sub_logits, sub_value = self.main({k: v.index_select(0, idx) for k, v in trimmed.items()}, trunk,
                                                      b["mask"].shape[1], chosen=chosen.index_select(0, idx) if chosen is not None else None)
                    logits = logits.index_put((idx,), sub_logits.to(logits.dtype))
                    value = value.index_put((idx,), sub_value.to(value.dtype))
                    if q is not None:
                        q = q.index_put((idx,), self.q_part.to(q.dtype))
                    if aux is not None:
                        aux = aux.index_put((idx,), self.return_part.float())
                    if after_aux is not None:
                        after_aux = after_aux.index_put((idx,), self.after_return_part.float())
            self.return_logits = aux
            self.after_return_logits = after_aux
        self.q = q if self.want_q and self.after is not None else None
        if self.placer is not None:
            rows = b["global"][:, self.place_decision] > 0.5
            if bool(rows.any()):
                logits = logits.clone()
                logits[rows] = self.placer(self, {k: v[rows] for k, v in b.items()}, logits.shape[1])
        if self.target_prior is not None:
            rows = (b["global"][:, self.target_decision] > 0.5).to(logits.dtype)
            logits = torch.cat([logits[:, :1] + rows[:, None] * self.target_prior.to(logits.dtype), logits[:, 1:]], 1)
        return logits, value

    def copy_split(self):
        """Start the economy trunk as a copy of the original one."""
        own = self.state_dict()
        for k in self.econ.state_dict():
            self.econ.state_dict()[k].copy_(own[k])

    @staticmethod
    def trim(b):
        """Entities and options are packed at the front of their slots; drop the columns that are
        padding in every row of the batch (exact: padded tokens are masked out of attention)."""
        n_ent = max(1, int((b["ent_type"] != 0).sum(1).max()))
        n_opt = max(1, int((b["mask"] != 0).sum(1).max()))
        return {k: v[:, :n_ent] if k.startswith("ent_") else v[:, :n_opt] if k.startswith("opt_") or k == "mask" else v
                for k, v in b.items()}

    def main(self, b, t, width=None, chosen=None):
        """One trunk t (self, or the economy Trunk) on a batch; card encoder and embeddings are self's.
        Logits padded back to `width` options (default: the batch's)."""
        width = width or b["mask"].shape[1]
        b = Policy.trim(b)
        n_ent, n_opt = b["ent_type"].shape[1], b["mask"].shape[1]
        ent_cards = self.card_vectors(b["ent_card"], b["ent_tier"])
        entities = t.entity_in(torch.cat([ent_cards, self.tier(b["ent_tier"]),
                                             self.entity_kind(b["ent_type"]), b["ent_feat"]]
                                            + ([b["ent_x"][..., :self.XE - self.XR - self.XC]] if self.XE else []), -1))
        if self.XR:
            entities = entities + t.entity_run(b["ent_x"][..., self.XE - self.XR - self.XC:self.XE - self.XC or None])
        top = 0
        if self.patch_embedding is not None:
            patch = b.get("patch")
            if patch is None:
                patch = torch.full((len(b["global"]),), 2, dtype=torch.long, device=b["global"].device)
            top = t.patch_embedding(patch.long()).unsqueeze(1)
        if self.ctx is not None:
            ctx_top, ctx_ent = self.ctx(ent_cards, b, self.XE)
            entities = entities + t.ctx_in(ctx_ent)
            top = top + t.ctx_top(ctx_top).unsqueeze(1)
        options = t.option_in(torch.cat([self.option_kind(b["opt_kind"]), self.card_vectors(b["opt_card"], b["opt_tier"]),
                                            self.card(b["opt_enc"]), self.tier(b["opt_tier"]),
                                            b["opt_price"].unsqueeze(-1), b["opt_feat"]]
                                           + ([b["opt_x"]] if self.X else []), -1))
        if self.input_masks:
            if "ent_missing" in b:
                entities = entities + t.entity_missing(b["ent_missing"])
            if "opt_missing" in b:
                options = options + t.option_missing(b["opt_missing"])
            if "global_missing" in b:
                top = top + t.global_missing(b["global_missing"]).unsqueeze(1)
        if self.PL:
            options = options + t.pool_in(b["opt_pool"])
        if self.PK:
            # exp-130: in the learner the pool cards' vectors come from a table of every (card, tier) taken once per
            # update without gradients (ppo.py sets pool_table): the card encoder learns from the board and the
            # offers only, and B5 v2's per-batch encoding of 512 pool cards a decision (2.5x the control's learner
            # time in exp-121) is gone. Elsewhere (actor, snapshots, evaluation) the exact table, as before.
            table = getattr(self, "pool_table", None)
            if table is not None and torch.is_grad_enabled():
                pool = table[b["opt_pool_card"] * 6 + b["opt_pool_tier"].clamp(0, 5)]
            else:
                pool = self.card_vectors(b["opt_pool_card"], b["opt_pool_tier"])
            cards = torch.cat([pool.float(), self.tier(b["opt_pool_tier"]).float()], -1)
            options = options + t.pool_cards_in((cards * b["opt_pool_w"].unsqueeze(-1)).sum(-2))
            if self.conditional_pool:
                held = ((b["ent_type"] > 0) & (b["ent_type"] < 5)).unsqueeze(-1)
                summary = (entities * held).sum(1) / held.sum(1).clamp_min(1)
                delta = attention_delta(cards, b["opt_pool_w"], t.pool_query(summary))
                options = options + t.pool_residual(delta)
        padding = torch.cat([torch.zeros_like(b["mask"][:, :1], dtype=torch.bool),
                             b["ent_type"] == 0, b["mask"] == 0], 1)
        if t.positions:
            entities, mask = t.place(b, entities, padding)
            tokens = torch.cat([t.global_in(b["global"]).unsqueeze(1) + top, entities, options], 1)
            mixed = encode(t.encoder, tokens, mask)
        else:
            tokens = torch.cat([t.global_in(b["global"]).unsqueeze(1) + top, entities, options], 1)
            mixed = t.encoder(tokens, src_key_padding_mask=padding)
        first_option = 1 + entities.shape[1]
        logits = t.logit(mixed[:, first_option:]).squeeze(-1)
        if self.stage_actor:
            logits = logits + stage_readout(mixed[:, first_option:], b["global"][:, self.stage_columns], t.stage_logit)
        if self.factorized_actions:
            logits = factorized_logits(logits, b["opt_kind"], b["mask"], t.kind_gate(mixed[:, 0]))
        if logits.dtype == torch.float16:
            # Preserve the original finite mask sentinel outside Half range.
            logits = logits.float()
        logits = logits.masked_fill(b["mask"] == 0, -1e9)
        if n_opt < width:
            logits = torch.nn.functional.pad(logits, (0, width - n_opt), value=-1e9)
        value = t.value(mixed[:, 0]).squeeze(-1)
        self.return_part = None
        if self.want_return_logits and self.return_head is not None:
            hidden = t.value[1](t.value[0](mixed[:, 0]))
            self.return_part = t.return_head(hidden)
        self.q_part = None
        if self.want_q and self.after is not None:
            q = value.detach().unsqueeze(1) + t.after(mixed[:, first_option:]).squeeze(-1)
            self.q_part = torch.nn.functional.pad(q, (0, width - n_opt)) if n_opt < width else q
        self.after_return_part = None
        if chosen is not None:
            selected = mixed[:, first_option:].gather(1, chosen[:, None, None].expand(-1, 1, mixed.shape[-1]))[:, 0]
            hidden = t.after[1](t.after[0](selected))
            self.after_return_part = t.after_return_head(hidden)
        return logits, value


def stage_readout(hidden, phase, head):
    """Choose a stage's option slopes, preserving the original autocast dtype."""
    scores = head(hidden)
    phase = phase.to(scores.dtype)
    if scores.ndim == 3:
        phase = phase.unsqueeze(1)
    return (scores * phase).sum(-1, dtype=scores.dtype)


class Trunk(nn.Module):
    """A copy of Policy's own trunk (same names and shapes) for the economy decisions (split)."""

    def __init__(self, p):
        super().__init__()
        import copy
        extra = ((("pool_in",) if p.PL else ()) + (("pool_cards_in",) if p.PK else ())
                 + (("ctx_in", "ctx_top") if p.ctx is not None else ()))
        extra += ("after",) if p.after is not None else ()
        extra += ("return_head",) if p.return_head is not None else ()
        extra += ("after_return_head",) if p.after_return_head is not None else ()
        extra += ("pool_query", "pool_residual") if p.conditional_pool else ()
        extra += ("stage_logit",) if p.stage_actor else ()
        extra += ("kind_gate",) if p.factorized_actions else ()
        extra += ("patch_embedding",) if p.patch_embedding is not None else ()
        extra += ("entity_run",) if p.XR else ()
        extra += ("global_missing", "entity_missing", "option_missing") if p.input_masks else ()
        for name in ("entity_in", "option_in", "global_in", "encoder", "logit", "value") + extra:
            setattr(self, name, copy.deepcopy(getattr(p, name)))
        self.positions, self.heads = p.positions, p.heads
        if p.positions:
            self.slot, self.relation = copy.deepcopy(p.slot), copy.deepcopy(p.relation)

    def place(self, b, entities, padding):
        return Policy.place(self, b, entities, padding)


class PlaceTrunk(nn.Module):
    """Lays out the board (G1), one "place" decision at a time: put a card at the cursor, skip a
    cell, or stop. Tokens: global, entities (placed items carry their socket, the rest wait in the
    stash), options; a place option sits at the cursor, so the relation bias (Policy.relations)
    shows what it would be next to and which socket effect it would cover."""

    def __init__(self, d, layers, heads, card_dim, F, G, option_kinds, cards=None):
        super().__init__()
        self.cards = cards
        self.entity_in = nn.Linear(card_dim + 8 + 8 + F, d)
        self.option_in = nn.Linear(16 + card_dim + 8 + 1 + F, d)
        self.global_in = nn.Linear(G, d)
        layer = nn.TransformerEncoderLayer(d, heads, 4 * d, dropout=0.0, batch_first=True)
        self.encoder = nn.TransformerEncoder(layer, layers, enable_nested_tensor=False)
        self.slot = nn.Embedding(2 * 11 + 1, d)
        self.relation = nn.Embedding(Policy.RELATIONS, heads)
        nn.init.normal_(self.slot.weight, std=0.02)
        nn.init.zeros_(self.relation.weight)
        self.logit = nn.Linear(d, 1)

    def forward(self, p, b, width):
        n_ent = max(1, int((b["ent_type"] != 0).sum(1).max()))
        n_opt = max(1, int((b["mask"] != 0).sum(1).max()))
        b = {k: v[:, :n_ent] if k.startswith("ent_") else v[:, :n_opt] if k.startswith("opt_") or k == "mask" else v
             for k, v in b.items()}
        cards = self.cards if self.cards is not None else p.card_vectors
        entities = self.entity_in(torch.cat([cards(b["ent_card"], b["ent_tier"]), p.tier(b["ent_tier"]),
                                             p.entity_kind(b["ent_type"]), b["ent_feat"]], -1))
        options = self.option_in(torch.cat([p.option_kind(b["opt_kind"]), cards(b["opt_card"], b["opt_tier"]),
                                            p.tier(b["opt_tier"]), b["opt_price"].unsqueeze(-1), b["opt_feat"]], -1))
        ent_pos = b.get("ent_pos")
        if ent_pos is None:
            ent_pos = torch.zeros_like(b["ent_type"])
        is_place = (b["opt_kind"] == p.place_option) & (b["mask"] != 0)
        opt_pos = torch.where(is_place, (b["opt_price"] * 20).round().long() + 1, torch.zeros_like(b["opt_kind"]))
        pos = torch.cat([ent_pos, opt_pos], 1)
        kind = torch.cat([b["ent_type"], is_place.long()], 1)
        cells = torch.cat([b["ent_feat"][..., 0], b["opt_feat"][..., 0]], 1)
        board, socket = kind == 1, kind == 3
        slot = torch.where(board, torch.where(pos > 0, pos, torch.full_like(pos, 11)),
                           torch.where(socket & (pos > 0), 11 + pos, torch.zeros_like(pos)))
        tokens = torch.cat([entities, options], 1) + self.slot(slot)
        rel = torch.nn.functional.pad(Policy.relations(pos, kind, cells), (1, 0, 1, 0))
        bias = self.relation(rel).permute(0, 3, 1, 2)
        tokens = torch.cat([self.global_in(b["global"]).unsqueeze(1), tokens], 1)
        padding = torch.cat([torch.zeros_like(b["mask"][:, :1], dtype=torch.bool), b["ent_type"] == 0, b["mask"] == 0], 1)
        mask = bias.masked_fill(padding[:, None, None, :], float("-inf"))
        mixed = self.encoder(tokens, mask=mask.flatten(0, 1))
        logits = self.logit(mixed[:, 1 + n_ent:]).squeeze(-1).masked_fill(b["mask"] == 0, -1e9)
        return torch.nn.functional.pad(logits, (0, width - n_opt), value=-1e9)


def pad_rows(state, policy):
    """A checkpoint from a header with fewer option kinds (the bot's records predate "place" and
    "skip"): embedding rows the checkpoint lacks start as the model's own initialisation. One from
    before the extra entity and option inputs (ent_x, opt_x, which come last in entity_in and
    option_in): zero columns there, so it is the same function."""
    own = policy.state_dict()
    for k, v in list(state.items()):
        if k.endswith(("entity_in.weight", "option_in.weight")) and k in own and v.dim() == 2 \
                and v.shape[0] == own[k].shape[0] and v.shape[1] < own[k].shape[1]:
            state[k] = torch.cat([v, v.new_zeros(v.shape[0], own[k].shape[1] - v.shape[1])], 1)
            continue
        if k in own and v.shape != own[k].shape and v.dim() == own[k].dim() and v.shape[1:] == own[k].shape[1:] \
                and v.shape[0] < own[k].shape[0]:
            grown = own[k].clone()
            grown[:v.shape[0]] = v
            state[k] = grown
    return state
