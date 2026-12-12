"""A categorical policy over the present legal kinds, then options within each kind."""
import torch

def factorized_logits(raw, kinds, mask, kind_scores):
    # Finite sentinels also keep absent-kind derivatives finite. Empty kinds are
    # never gathered by a legal option and receive no probability mass.
    dtype=torch.float64 if raw.dtype==torch.float64 else torch.float32
    raw=raw.to(dtype)
    classes=torch.arange(kind_scores.shape[1],device=raw.device)
    member=(kinds.unsqueeze(-1)==classes)&mask.bool().unsqueeze(-1)
    denom=torch.logsumexp(raw.unsqueeze(-1).masked_fill(~member,-1e9),dim=1)
    logits=raw-denom.gather(1,kinds)+kind_scores.to(dtype).gather(1,kinds)
    return logits.masked_fill(~mask.bool(),-1e9)
