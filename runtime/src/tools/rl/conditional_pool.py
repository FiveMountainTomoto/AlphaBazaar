"""Lineup-conditioned attention over existing encounter card pools (I220)."""
import math

import torch


def attention_delta(cards, weights, query):
    """Return the change from the original pool mean, preserving its total mass.

    cards: [batch, options, pool, dim]; weights: [batch, options, pool]
    query: [batch, dim]. A zero-mass pool gives exactly zero, including gradient.
    The caller owns parameterization, output gating and the pool-table gradient policy.
    """
    if cards.ndim != 4 or weights.shape != cards.shape[:-1] or query.shape != (cards.shape[0], cards.shape[-1]):
        raise ValueError("invalid conditional pool geometry")
    cards, weights, query = cards.float(), weights.float(), query.float()
    mass = weights.sum(-1, keepdim=True)
    positive = weights > 0
    prior = torch.where(positive, weights, torch.ones_like(weights)).log()
    score = (cards * query[:, None, None, :]).sum(-1) / math.sqrt(cards.shape[-1])
    logits = (score + prior).masked_fill(~positive, -1e9)
    conditioned = logits.softmax(-1) * mass
    return (cards * (conditioned - weights).unsqueeze(-1)).sum(-2)
