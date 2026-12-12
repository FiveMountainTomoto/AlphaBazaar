"""Id-free local size predicates omitted by the original G2 walk (I237).

This is a bounded local-field representation, not a Boolean formula evaluator.
It does not propagate ancestor negations or encode GUIDs, names, or arbitrary tags.
"""
import json
import math
import sqlite3

import numpy as np
from card_tags import latest_db, vocab_ids

ROLES = ('trigger', 'action', 'prerequisite_other')
SIZES = ('Small', 'Medium', 'Large')
COMPARISONS = ('', 'Equal', 'NotEqual', 'LessThan', 'LessThanOrEqual',
               'GreaterThan', 'GreaterThanOrEqual', 'other')
SHAPE = (3, 3, 2, 8, 2)  # role, size, local IsNot, comparison, presence/threshold
DIM = math.prod(SHAPE)
TIERS = ('Bronze', 'Silver', 'Gold', 'Diamond', 'Legendary')
CARD_TYPES = {'TCardItem', 'TCardSkill', 'TCardSocketEffect', 'TCardMusicNoteSocketEffect', 'TCardPlayerEffect'}


def card_features(card, tier):
    """One fixed288-vector, using only abilities/auras actually enabled at the tier."""
    out = np.zeros(SHAPE, dtype=np.float32)
    tiers = card.get('Tiers') or {}
    name = TIERS[tier - 1] if tier else card.get('StartingTier')
    at = tiers.get(name) or {}
    predicates = 0
    contributions = []

    def walk(node, path=(), ancestors=()):
        nonlocal predicates
        if isinstance(node, dict):
            sizes = node.get('Sizes')
            selected = set(sizes) & set(SIZES) if isinstance(sizes, list) else set()
            if selected:
                if 'Prerequisites' in path:
                    role = 2
                elif 'Trigger' in path:
                    role = 0
                elif 'Action' in path:
                    role = 1
                else:
                    role = 2
                parent = next((a for a in reversed(ancestors)
                               if a.get('$type') == 'TPrerequisiteCardCount'), {})
                comparison = parent.get('Comparison') or ''
                comparison = COMPARISONS.index(comparison if comparison in COMPARISONS else 'other')
                amount = parent.get('Amount', 0)
                if isinstance(amount, bool) or not isinstance(amount, (int, float)) or not math.isfinite(amount):
                    amount = 0
                scaled = math.copysign(math.log1p(abs(amount)), amount) / 7
                negative = int(bool(node.get('IsNot', False)))
                for size in selected:
                    contributions.append((role, SIZES.index(size), negative, comparison, scaled))
                predicates += 1
            for key, value in node.items():
                walk(value, path + (key,), ancestors + (node,))
        elif isinstance(node, list):
            for value in node:
                walk(value, path, ancestors)

    for kind, field in (('Abilities', 'AbilityIds'), ('Auras', 'AuraIds')):
        definitions = card.get(kind) or {}
        # Reordering definition ids cannot change the representation.
        for ident in at.get(field) or []:
            ability = definitions.get(str(ident))
            if ability is not None:
                walk(ability)
    for role, size, negative, comparison, amount in sorted(contributions):
        out[role, size, negative, comparison] += (1.0, amount)
    if predicates:
        out /= math.sqrt(predicates)
    return out.reshape(DIM)


def build(db=None):
    ids = vocab_ids()
    with sqlite3.connect(f'file:{db or latest_db()}?mode=ro', uri=True) as connection:
        cards = {c['Id'].lower(): c for (raw,) in connection.execute('SELECT Data FROM cards')
                 if (c := json.loads(raw)).get('Id') and c.get('$type') in CARD_TYPES}
    table = np.zeros((len(ids) + 1, 6, DIM), dtype=np.float32)
    for row, guid in enumerate(ids, 1):
        if guid in cards:
            for tier in range(6):
                table[row, tier] = card_features(cards[guid], tier)
    assert np.isfinite(table).all() and not table[0].any()
    return table


def augment_state(state, table):
    """Extend a separate startup state; never mutate an old checkpoint or pretrained table."""
    import torch
    if table.shape != (state['cards.idx'].shape[0], 6, DIM) or not np.isfinite(table).all():
        raise ValueError('constraint table shape or values do not match the old vocabulary')
    if any(k.startswith(('cards.constraints', 'cards.constraint_in.')) for k in state):
        raise ValueError('startup state already has constraint features')
    width = state['cards.mix.linear2.weight'].shape[0]
    return dict(state, **{'cards.constraints': torch.from_numpy(table.copy()),
                         'cards.constraint_in.weight': torch.zeros(width, DIM)})


def main():
    import argparse
    import hashlib
    from pathlib import Path
    import torch
    parser = argparse.ArgumentParser()
    parser.add_argument('--resume', required=True)
    parser.add_argument('--out', required=True)
    args = parser.parse_args()
    src, dst = Path(args.resume), Path(args.out)
    if src.resolve() == dst.resolve():
        raise ValueError('augmentation must use a separate output checkpoint')
    digest = hashlib.sha256(src.read_bytes()).hexdigest()
    state = torch.load(src, map_location='cpu', weights_only=True)
    new = augment_state(state, build())
    assert all(torch.equal(v, new[k]) for k, v in state.items())
    dst.parent.mkdir(parents=True, exist_ok=True)
    temporary = dst.with_suffix(dst.suffix + '.tmp')
    torch.save(new, temporary)
    temporary.replace(dst)
    assert hashlib.sha256(src.read_bytes()).hexdigest() == digest
    print(json.dumps({'original_checkpoint_sha256': digest, 'old_weights_preserved': True,
                      'dimension': DIM, 'feature_table_shape': list(new['cards.constraints'].shape),
                      'new_projection_zero': True, 'output': str(dst)}))


if __name__ == '__main__':
    main()
