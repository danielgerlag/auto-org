"""
Declarative actor state migrator for zero-downtime `law_sha256` upgrades in `autoorg-core` / `autoorg-langgraph`.
Mirrors `.NET` `AutoOrg.Core.StateMigrator`.
"""
from __future__ import annotations

import copy
from typing import Any

from .kernel import ActorInstanceState, eval_expr
from .value_types import coerce_state_fields


def find_migration(next_bundle: dict[str, Any], from_version: str) -> dict[str, Any] | None:
    for m in (next_bundle.get("ir") or {}).get("migrateDecls") or []:
        if str(m.get("fromVersion")) == str(from_version):
            return m
    return None


def migrate_actor_state(
    target_actor: dict[str, Any],
    old_state: ActorInstanceState,
    migration: dict[str, Any] | None,
) -> ActorInstanceState:
    rule = None
    if migration is not None:
        for r in migration.get("actorRules") or []:
            if r.get("actorName") == target_actor["name"]:
                rule = r
                break

    dropped: set[str] = set()
    mapped: dict[str, str] = {}
    inited: dict[str, dict[str, Any]] = {}
    if rule is not None:
        for op in rule.get("ops") or []:
            k = op.get("kind")
            if k == "drop":
                dropped.add(op["targetField"])
            elif k == "map" and op.get("sourceField"):
                mapped[op["targetField"]] = op["sourceField"]
            elif k == "init" and op.get("initExpr") is not None:
                inited[op["targetField"]] = op["initExpr"]

    next_fields: dict[str, Any] = {}
    for sf in target_actor.get("stateFields") or []:
        fname = sf["name"]
        if fname in mapped and mapped[fname] in old_state.fields:
            next_fields[fname] = copy.deepcopy(old_state.fields[mapped[fname]])
        elif fname in inited:
            next_fields[fname] = copy.deepcopy(eval_expr(inited[fname], old_state.fields))
        elif fname not in dropped and fname in old_state.fields:
            next_fields[fname] = copy.deepcopy(old_state.fields[fname])
        else:
            next_fields[fname] = copy.deepcopy(eval_expr(sf["defaultValue"], {}))

    coerce_state_fields(target_actor, next_fields)
    return ActorInstanceState(
        fields=next_fields,
        processed_envelope_ids=set(old_state.processed_envelope_ids),
        stashed_envelopes=list(old_state.stashed_envelopes),
        effect_ledger=set(old_state.effect_ledger),
    )
