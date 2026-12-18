"""The frozen card-text embedding table (`--text-emb` file) as model.py's `text_table()` loads it.

The builder that produced `card_text_emb.pt` (Qwen3-Embedding-0.6B, last_token+l2) is not part of this
release; this module is only its loader: a GUID-keyed table read into `[cards + 1, dim]` rows aligned to a
GameData vocabulary (row 0 = none, unknown GUIDs stay zeros), float32, plus its provenance.
"""
import torch


def load_text_table(path, vocab, with_meta=False):
    """(table [len(vocab) + 1, dim] aligned to vocab (lowercase GUID -> row, 1-based), meta dict)."""
    saved = torch.load(path, map_location="cpu", weights_only=False)
    emb = saved["emb"]
    guids = saved.get("guids") or list(saved["by_guid"])
    index = {str(g).lower(): i for i, g in enumerate(guids)}
    dim = int(emb.shape[1])
    table = torch.zeros(len(vocab) + 1, dim, dtype=torch.float32)
    missing = 0
    for guid, row in vocab.items():
        i = index.get(str(guid).lower())
        if i is None:
            missing += 1
            continue
        table[row] = emb[i].to(torch.float32)
    meta = {"path": path, "dim": dim, "cards": len(vocab), "missing": missing,
            "model_name": saved.get("model_name"), "pooling": saved.get("pooling"),
            "db": saved.get("db"), "table": len(guids)}
    return (table, meta) if with_meta else table
