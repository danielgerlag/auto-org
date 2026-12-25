"""Check an explicit IR assurance declaration against one strict, signed proof certificate."""
from __future__ import annotations

import math
from typing import Any

from ._proof_references import bind_predicate

_FLAGS = {"unboundedSafety", "verifiedLiveness", "protectedIrreversibleEffects", "noVacuity"}
_KINDS = {"invariants": "invariant", "temporals": "temporal", "effects": "effect",
          "responses": "response", "precedences": "precedence"}
_STATE_TYPES = {"Int", "Float", "Double", "Bool", "Str", "Hash", "Set<Str>", "Set<Role>"}
_MESSAGE_TYPES = {"Id", "Int", "Float", "Double", "Decimal", "Int64", "Bool", "Str", "Hash"}
_MONITOR_SCALARS = {"Id", "Str", "Hash", "Bool", "Int", "Float"}
_STATEMENTS = {
    "require", "assign", "if", "let_decide", "let_judge", "let_extern", "let_call", "emit", "stash_until",
    "assign_role_task", "append_memory", "curate_memory", "escalate", "schedule_timer", "cancel_timer",
    "schedule_reminder", "cancel_reminder",
}


def _check_policy(policy: Any) -> None:
    if not isinstance(policy, dict) or policy.keys() != _FLAGS | {"name", "mutationScore"}:
        raise ValueError("missing or unknown assurance fields")
    score = policy["mutationScore"]
    if (not isinstance(policy["name"], str) or not policy["name"].strip()
            or any(type(policy[k]) is not bool for k in _FLAGS)
            or (score is not None and (type(score) is not int or not 0 <= score <= 100))
            or (score is None and not any(policy[k] for k in _FLAGS))):
        raise ValueError("invalid assurance declaration; specify a name and at least one requirement")


def _check_mutation(run: Any, minimum: int) -> None:
    counts = ("total", "killed", "survived", "inconclusive", "unsupported")
    if (not isinstance(run, dict) or run.get("complete") is not True or run.get("fullScope") is not True
            or any(type(run.get(k)) is not int or not 0 <= run[k] < 2**31 for k in counts)
            or not run["total"] or run["inconclusive"] or run["unsupported"]
            or run["killed"] + run["survived"] != run["total"]):
        raise ValueError("mutation_score requires a complete, full-scope, nonempty run with consistent counts")
    killed, total = run["killed"], run["total"]
    # Math.Round(double, 1) scales by ten before rounding midpoint ties to even.
    if type(run.get("score")) not in (int, float) or run["score"] != round(100.0 * killed / total * 10) / 10:
        raise ValueError("mutation_score disagrees with the signed counts")
    if 100 * killed < minimum * total:
        raise ValueError(f"mutation_score {killed}/{total} below {minimum}% by exact counts")


def _records(rows: Any, label: str) -> list[dict]:
    if not isinstance(rows, list) or not all(isinstance(row, dict) for row in rows):
        raise ValueError(f"malformed {label} records")
    return rows


def _calls_effect_hash(*nodes: Any) -> bool:
    pending = list(nodes)
    while pending:
        node = pending.pop()
        if isinstance(node, list):
            pending.extend(node)
        elif isinstance(node, dict):
            if node.get("$type") == "call" and node.get("funcName") == "effect_hash":
                return True
            pending.extend(node.values())
    return False


def _emitted(actor: dict) -> set[str]:
    from .effects import _statements

    return {stmt["msgType"] for handler in _records(actor["handlers"], "handler")
            for stmt in _statements(handler["body"]) if stmt["$type"] == "emit"}


def _induction_cone(ir: dict, roots: list[str]) -> list[dict]:
    """Mirror InductionFragment.Cone: the roots plus, transitively, every actor emitting a message the cone handles."""
    actors = _index(ir["actors"], "actor")
    emits = {name: _emitted(actor) for name, actor in actors.items()}
    cone, pending = [], [r for r in dict.fromkeys(roots) if r in actors]
    seen = set(pending)
    while pending:
        actor = actors[pending.pop(0)]
        cone.append(actor)
        for handler in _records(actor["handlers"], "handler"):
            if handler["handlerKind"] != "message":
                continue
            for producer, messages in emits.items():
                if handler["msgType"] in messages and producer not in seen:
                    seen.add(producer)
                    pending.append(producer)
    return cone


def _induction_roots(ir: dict, result: dict) -> list[str] | None:
    """Mirror InductionFragment.Roots for one fuzz-validated unbounded result (None: no such declaration)."""
    kind, verify, name = result["kind"], result["verify"], result["name"]
    emitters = {a["name"]: _emitted(a) for a in _records(ir["actors"], "actor")}
    domains = ir.get("domainDecls") or []
    if kind == "inductive_invariant":
        for block in ir["verifications"]:
            if block["name"] == verify:
                for claim in block.get("invariants") or []:
                    target = claim.get("targetCollection")
                    if claim["name"] == name and isinstance(target, str) and target != "__global__":
                        return [target]
    elif kind == "guarantee":
        for d in domains:
            for c in d.get("contracts") or []:
                if c["kind"] == "guarantee" and f"{d['name']}.{c['name']}" == name:
                    members = set(d.get("actors") or []) | set(d.get("agents") or [])
                    return [a for a, ms in emitters.items() if a in members and c["msgType"] in ms]
    elif kind == "assumption":
        for d in domains:
            for c in d.get("contracts") or []:
                if c["kind"] == "assume" and f"{d['name']}.{c['name']}" == name:
                    return [a for a, ms in emitters.items() if c["msgType"] in ms]
            for tag in d.get("assumes") or []:
                if f"{d['name']}.{tag}" != name:
                    continue
                for peer in (p for p in domains if p["name"] != d["name"]):
                    for c in peer.get("contracts") or []:
                        if c["kind"] == "guarantee" and c["name"] == tag:
                            return [a for a, ms in emitters.items() if c["msgType"] in ms]
    return None


def _check_induction_fragment(ir: dict, roots: list[str]) -> None:
    """Mirror AutoOrg.Core.InductionFragment over the obligation's cone in the executing IR, not the signer's flags."""
    from .effects import _statements

    if any(v.get("conservations") for v in ir["verifications"]):
        raise ValueError("conservation claims are outside fuzz-validated induction")
    if not _records(ir["actors"], "actor"):
        raise ValueError("fuzz-validated induction needs actors")
    cone = _induction_cone(ir, roots)
    names = {a["name"] for a in cone}
    enums = {e["name"] for e in _records(ir["enums"], "enum")}
    if any(e.get("actorName") in names for v in ir["verifications"] for e in v.get("effects") or []):
        raise ValueError("irreversible effect contracts are outside fuzz-validated induction")
    statements = [stmt for actor in cone for handler in _records(actor["handlers"], "handler")
                  for stmt in _statements(handler["body"])]
    decisions = _index(ir["decisions"], "decision")
    reached, pending = set(), [s["decisionName"] for s in statements if s["$type"] == "let_decide"]
    while pending:
        name = pending.pop()
        if name in decisions and name not in reached:
            reached.add(name)
            inner = (decisions[name].get("protocol") or {}).get("approversDecisionName")
            if inner:
                pending.append(inner)
    externs = {s["externName"] for s in statements if s["$type"] == "let_extern"}
    used_externs = [f.get("ensures") for f in ir.get("externFns") or [] if f["name"] in externs]
    if _calls_effect_hash(cone, [decisions[d] for d in reached], used_externs):
        raise ValueError("effect_hash is outside fuzz-validated induction")
    for name in reached:
        if decisions[name]["hitPolicy"] not in {"first", "unique", "utility", "collect", "protocol"}:
            raise ValueError(f"{name}: hit policy outside fuzz-validated induction")
    messages = {s["msgType"] for s in statements if s["$type"] == "emit"}
    messages |= {h["msgType"] for actor in cone for h in actor["handlers"] if h["handlerKind"] == "message"}
    for message in _records(ir["messages"], "message"):
        if message["name"] in messages and any(f["typeName"] not in _MESSAGE_TYPES and f["typeName"] not in enums
                                               for f in _records(message["fields"], "field")):
            raise ValueError(f"{message['name']}: message field outside fuzz-validated induction")
    for actor in cone:
        if any(f["typeName"] not in _STATE_TYPES and f["typeName"] not in enums
               for f in _records(actor["stateFields"], "state field")):
            raise ValueError(f"{actor['name']}: state field outside fuzz-validated induction")
        seen = set()
        for handler in _records(actor["handlers"], "handler"):
            kind = handler["handlerKind"]
            if kind not in {"message", "timer", "reminder"}:
                raise ValueError(f"{actor['name']}: handler outside fuzz-validated induction")
            if kind == "message":
                sources = handler["allowedSources"]
                if not isinstance(sources, list) or not sources or "*" in sources:
                    raise ValueError(f"{actor['name']}: wildcard or empty sources outside fuzz-validated induction")
                for source in sources:
                    key = handler["msgType"], source
                    if key in seen:
                        raise ValueError(f"{actor['name']}: overlapping handlers outside fuzz-validated induction")
                    seen.add(key)
            for stmt in _statements(handler["body"]):
                if stmt["$type"] not in _STATEMENTS:
                    raise ValueError(f"{actor['name']}: statement outside fuzz-validated induction")


def _index(rows: Any, label: str, field: str = "name") -> dict[str, dict]:
    result = {}
    for row in _records(rows, label):
        name = row.get(field)
        if not isinstance(name, str) or not name.strip() or name in result:
            raise ValueError(f"missing or ambiguous {label} name: {name}")
        result[name] = row
    return result


def _check_protection(ir: dict, blocks: dict[str, dict], bounds: dict[str, dict], rules: dict) -> None:
    operations = {(t["name"], op["name"]) for t in _records(ir["tools"], "tool")
                  if t["effect"] == "ExternalIrreversible" for op in _records(t["opDecls"], "operation")}
    if not operations:
        raise ValueError("protected irreversible effects require an external_irreversible operation")
    missing = operations - rules.keys()
    if missing:
        raise ValueError("unprotected irreversible operation(s): " + ", ".join(sorted(".".join(op) for op in missing)))
    for verify, block in blocks.items():
        protected = {(e["toolName"], e["opName"]) for e in block.get("effects") or []}
        expected = {f"{tool}.{op}" for tool, op in operations - protected}
        uncovered = bounds[verify].get("unprotectedOperations")
        if not isinstance(uncovered, list) or set(uncovered) != expected:
            raise ValueError(f"{verify}: missing or inconsistent unprotectedOperations")


def _declarations(blocks: dict[str, dict]) -> dict[tuple[str, str], str]:
    expected = {}
    for verify, block in blocks.items():
        if block.get("conservations"):
            raise ValueError(f"{verify}: conservation is not eligible for strict_formal assurance")
        if block.keys() - {"name", "bounds", "externalEmits", *_KINDS}:
            raise ValueError(f"{verify}: unsupported verify declaration")
        for field, kind in _KINDS.items():
            declarations = block.get(field, [])
            if field in ("effects", "responses", "precedences") and declarations is None:
                continue
            for name in _index(declarations, kind):
                if (verify, name) in expected:
                    raise ValueError(f"{verify}.{name}: ambiguous property name")
                expected[verify, name] = kind
    return expected


def _check_response(subject: str, rule: dict, actor: dict, enums: dict[str, set[str]]) -> None:
    """Type-check both sides of every expression, even if runtime evaluation would short-circuit."""
    variable = rule.get("quantifierVar")
    if not isinstance(variable, str) or not variable.strip() or variable in {"true", "false", "tunable"}:
        raise ValueError(f"{subject}: invalid response quantifier")
    deadline = rule.get("withinSteps")
    if deadline is not None and (type(deadline) is not int or not 0 <= deadline < 2**31):
        raise ValueError(f"{subject}: withinSteps requires a nonnegative Int")
    fields = _index(actor["stateFields"], f"{subject} state field")

    def matches_string(expr: dict, other: str) -> bool:
        value = expr.get("value")
        return (expr.get("$type") == "lit" and isinstance(value, str)
                and (other in {"Id", "Hash"} or value in enums.get(other, ())))

    def type_of(expr: dict) -> str:
        kind = expr.get("$type")
        if kind == "lit":
            value = expr.get("value")
            if type(value) is bool:
                return "Bool"
            if type(value) is int and -(2**31) <= value < 2**31:
                return "Int"
            if type(value) is float and math.isfinite(value):
                return "Float"
            if isinstance(value, str):
                return "Str"
        elif kind == "member":
            target, field = expr["target"], expr["member"]
            if target.get("$type") != "ident" or target.get("name") != variable:
                raise ValueError(f"{subject}: expected response variable '{variable}'")
            if field == "escalated" and field not in fields:
                return "Bool"
            state_type = fields.get(field, {}).get("typeName")
            if state_type not in _MONITOR_SCALARS and state_type not in enums:
                raise ValueError(f"{subject}: unknown or unsupported state field '{field}'")
            return state_type
        elif kind == "unary":
            arg = expr["operand"]
            operand = type_of(arg)
            if expr["op"] == "!" and operand == "Bool":
                return "Bool"
            if expr["op"] == "-" and arg["$type"] == "lit" and operand in {"Int", "Float"}:
                return operand
        elif kind == "binary":
            op, left, right = expr["op"], expr["left"], expr["right"]
            if op in {"==", "!="} and (left["$type"] == "ident" or right["$type"] == "ident"):
                symbol, operand = (left, right) if left["$type"] == "ident" else (right, left)
                if symbol["name"] != variable and symbol["name"] in enums.get(type_of(operand), ()):
                    return "Bool"
                raise ValueError(f"{subject}: invalid enum symbol '{symbol['name']}'")
            a, b = type_of(left), type_of(right)
            numeric = {a, b} <= {"Int", "Float"}
            if op in {"&&", "||", "implies"} and a == b == "Bool":
                return "Bool"
            if op in {"<", "<=", ">", ">="} and numeric:
                return "Bool"
            if op in {"==", "!="} and (a == b or numeric or matches_string(left, b) or matches_string(right, a)):
                return "Bool"
        raise ValueError(f"{subject}: invalid response expression or operand types ({kind})")

    for part in ("trigger", "response"):
        predicate = rule.get(part)
        if not isinstance(predicate, dict) or type_of(predicate) != "Bool":
            raise ValueError(f"{subject}: {part} must be a Bool predicate")


def _check_precedences(ir: dict, blocks: dict[str, dict], enums: dict[str, set[str]]) -> None:
    """Bind ordering keys as in .NET TemporalBindings.ValidatePrecedence."""
    messages = _index(ir["messages"], "precedence message")
    tasks = _index(ir.get("roleTasks") or [], "precedence task")
    scalars = _MONITOR_SCALARS | enums.keys()

    def payload_fields(name: str, subject: str) -> dict:
        if name in messages:
            return _index(messages[name]["fields"], f"{subject} message field")
        if name not in tasks:
            raise ValueError(f"{subject} requires a declared message or task, got '{name}'")
        fields = _index([
            {"name": "role", "typeName": "Str"},
            {"name": "principal", "typeName": "Str"},
            {"name": "hash", "typeName": "Hash"},
            *tasks[name]["responseFields"],
        ], f"{subject} task response field")
        for actor in ir["actors"]:
            key = actor.get("keyBy")
            if key is not None and any(h["msgType"] == name for h in actor["handlers"]):
                fields.setdefault(key["name"], key)
        return fields

    for verify, block in blocks.items():
        for rule in block.get("precedences") or []:
            subject = f"{verify}.{rule['name']}: precedence"
            left = payload_fields(rule["message"], subject)
            right = payload_fields(rule["prerequisite"], subject)
            matching = rule.get("matching")
            if (not isinstance(matching, list) or not matching
                    or not all(isinstance(f, str) and f.strip() for f in matching)
                    or len(set(matching)) != len(matching)):
                raise ValueError(f"{subject} requires distinct, nonempty matching fields")
            for field in matching:
                field_type = left.get(field, {}).get("typeName")
                if field_type not in scalars or right.get(field, {}).get("typeName") != field_type:
                    raise ValueError(f"{subject} field '{field}' needs the same scalar or enum type on both messages")
            for field in left.keys() & right.keys():
                if left[field]["typeName"] == right[field]["typeName"] == "Id" and field not in matching:
                    raise ValueError(f"{subject} matching must include shared Id field '{field}'")


def _rank_expression(expr: dict, in_turn: bool) -> bool:
    kind = expr["$type"]
    if kind == "lit":
        return type(expr["value"]) is bool or type(expr["value"]) is int and -(2**31) <= expr["value"] < 2**31
    if kind == "member":
        return expr["target"]["$type"] == "ident"
    if kind == "ident":
        return in_turn
    if kind == "unary":
        arg = expr["operand"]
        if expr["op"] == "-":
            return arg["$type"] == "lit" and type(arg["value"]) is int and _rank_expression(arg, in_turn)
        return expr["op"] == "!" and _rank_expression(arg, in_turn)
    if kind == "binary" and (expr["op"] in {"&&", "||", "implies", "==", "!=", "<", "<=", ">", ">="}
                             or in_turn and expr["op"] in {"+", "-"}):
        return _rank_expression(expr["left"], in_turn) and _rank_expression(expr["right"], in_turn)
    return False


def _check_rank(ir: dict, rule: dict) -> None:
    """Mirror RankedResponseFragment. The signed proof, not this shape check, establishes decrease."""
    from .effects import _statements

    if len(ir["actors"]) != 1 or ir["agents"] or ir["roles"] or ir.get("domainDecls"):
        raise ValueError("ranked response requires one actor without agents, roles or domains")
    actor = ir["actors"][0]
    key = actor["keyBy"]
    fields = _index(actor["stateFields"], "state field")
    rank = rule["ranking"]
    progress = rank["fairDelivery"]
    messages = _index(ir["messages"], "message")
    handlers = _index(actor["handlers"], "handler", "msgType")
    if (rule["targetCollection"] != actor["name"] or actor.get("isReentrant") or actor.get("isStateless")
            or key["typeName"] != "Id" or key["name"] in fields or fields[rank["field"]]["typeName"] != "Int"
            or any(f["typeName"] not in ("Int", "Bool") for f in fields.values())
            or messages[progress]["fields"] != [key] or handlers[progress]["allowedSources"] != [actor["name"]]):
        raise ValueError("ranked response requires an Int rank and key-only fair self-delivery")
    predicates = [i["predicate"] for v in ir["verifications"] for i in v["invariants"]
                  if i["targetCollection"] == actor["name"]]
    if not all(_rank_expression(p, False) for p in [rule["trigger"], rule["response"], *predicates]):
        raise ValueError("unsupported ranked response predicate")
    for name, handler in handlers.items():
        payload = _index(messages[name]["fields"], "message field")
        if (handler["handlerKind"] != "message" or handler.get("isReentrant") or handler["paramName"] in fields
                or handler["paramName"] == key["name"] or payload.get(key["name"]) != key
                or any(f != key and f["typeName"] not in ("Int", "Bool") for f in payload.values())):
            raise ValueError("ranked response requires atomic handlers with typed keyed inputs")
        for stmt in _statements(handler["body"]):
            if stmt["$type"] == "if" and _rank_expression(stmt["condition"], True):
                continue
            if (stmt["$type"] == "assign" and not stmt.get("setAdd") and stmt["targetField"] in fields
                    and _rank_expression(stmt["value"], True)):
                continue
            if (stmt["$type"] == "emit" and stmt["msgType"] == progress and stmt["targets"] == [actor["name"]]
                    and len(stmt["args"]) == 1):
                arg = stmt["args"][0]
                if (arg["$type"] == "ident" and arg["name"] == key["name"] or
                        arg["$type"] == "member" and arg["target"]["$type"] == "ident" and arg["member"] == key["name"]):
                    continue
            raise ValueError("unsupported ranked response statement")


def _declares_contract(ir: dict, proof: dict) -> bool:
    domains = ir.get("domainDecls") or []
    kind = "assume" if proof["kind"] == "assumption" else "guarantee"
    for domain in domains:
        if any(c["kind"] == kind and f"{domain['name']}.{c['name']}" == proof["name"]
               for c in domain.get("contracts") or []):
            return True
        if kind == "assume" and any(
                f"{domain['name']}.{tag}" == proof["name"] and c["kind"] == "guarantee" and c["name"] == tag
                for tag in domain["assumes"] for peer in domains if peer["name"] != domain["name"]
                for c in peer.get("contracts") or []):
            return True
    return False


def _check_inventory(ir: dict, cert: dict, policy: dict) -> None:
    blocks = _index(ir["verifications"], "verify")
    bounds = _index(cert["bounds"], "bounds", "verify")
    if blocks.keys() != bounds.keys():
        raise ValueError("missing or unexpected bounds for verify blocks")
    engines = _index(cert["engines"], "engine")
    bfs = engines.get("bfs", {})
    if not all(bfs.get(k) is True for k in ("completed", "passed", "exhaustive")):
        raise ValueError("missing exhaustive BFS run")

    expected = _declarations(blocks)
    enums = {e["name"]: set(e["values"]) for e in _records(ir["enums"], "enum")
             if e["name"] not in _MONITOR_SCALARS and isinstance(e.get("values"), list) and e["values"]}
    if "precedence" in expected.values():
        _check_precedences(ir, blocks, enums)
    if policy["unboundedSafety"] and "invariant" not in expected.values():
        raise ValueError("unbounded safety requires at least one invariant")
    if policy["verifiedLiveness"] and not {"temporal", "response"}.intersection(expected.values()):
        raise ValueError("verified liveness requires a temporal eventually goal or a recurring response; precedence checks ordering only")

    from .effects import EffectContracts

    contracts = EffectContracts(ir)
    engine = engines.get("induction", {})
    bounded, induction = {}, {}
    unbounded = set()
    properties = _records(cert["properties"], "property")
    for p in properties:
        # Undeclared subjects are rejected with their specific diagnostics below.
        if p.get("scope") == "unbounded" and p.get("fuzzValidated") is True and (roots := _induction_roots(ir, p)) is not None:
            _check_induction_fragment(ir, roots)
    for result in properties:
        key = result["verify"], result["name"]
        if result.get("scope") == "unbounded":
            claim = (*key, result["kind"])
            if claim in unbounded or result["kind"] != "ranked_response" and result.get("ranking") is not None:
                raise ValueError(f"{key}: duplicate or inconsistent unbounded evidence")
            unbounded.add(claim)
            if (engine.get("completed") is not True or engine.get("passed") is not True
                    or result.get("engine") != "induction" or result.get("result") != "proved"
                    or result.get("inductionStatus") not in ("Proved", "ProvedWithLemmas")):
                raise ValueError(f"{key}: incomplete induction evidence")
            if result["kind"] == "ranked_response":
                if (result.get("fuzzValidated") is not False or expected.get(key) != "response"
                        or result["inductionStatus"] != "Proved"):
                    raise ValueError(f"{key}: unsupported ranked response evidence")
                rule = _index(blocks[key[0]]["responses"], "response")[key[1]]
                if not rule.get("ranking") or rule["ranking"] != result.get("ranking") or rule.get("withinSteps") is not None:
                    raise ValueError(f"{key}: ranked response results do not match the verify claims in the IR")
                _check_rank(ir, rule)
            elif result["kind"] == "effect":
                if (result.get("fuzzValidated") is not False or expected.get(key) != "effect"
                        or key in contracts.approval_properties):
                    raise ValueError(f"{key}: unsupported unbounded effect claim; approval history is bounded only")
            elif result["kind"] in ("assumption", "guarantee"):
                if result["verify"] != "" or not _declares_contract(ir, result):
                    raise ValueError(f"{key}: undeclared domain contract")
            elif result["kind"] != "inductive_invariant" or expected.get(key) != "invariant":
                raise ValueError(f"{key}: unsupported unbounded claim")
        if result["kind"] == "inductive_invariant":
            if key in induction or result.get("scope") != "unbounded":
                raise ValueError(f"{key}: ambiguous or malformed induction result")
            induction[key] = result
        elif result.get("scope") != "unbounded" and result["kind"] != "decision":
            if (key in bounded or key not in expected or expected[key] != result["kind"] or result["engine"] != "bfs"
                    or result.get("scope") not in (None, "bounded")):
                raise ValueError(f"{key}: unexpected or ambiguous bounded property")
            bounded[key] = result
    if not expected or bounded.keys() != expected.keys():
        raise ValueError("incomplete bounded property inventory")

    actors = _index(ir["actors"], "actor")
    roles = {r["name"] for r in _records(ir["roles"], "role")}
    constants = roles.union(*enums.values())
    globals_ = constants | {"correlation_cost", "correlation_tokens", "agent_steps"}
    for verify, block in blocks.items():
        for field in ("invariants", "temporals", "responses"):
            kind = _KINDS[field]
            for claim in block.get(field) or []:
                name = claim["name"]
                target = claim.get("targetCollection")
                variable = claim.get("quantifierVar")
                if kind != "response" and target == "__global__" and variable == "__global__":
                    if kind == "invariant" and (policy["unboundedSafety"] or (verify, name) in induction):
                        raise ValueError(f"{verify}.{name}: global invariants are bounded only; induction requires an actor target")
                    variable = None
                    fields = set()
                elif not isinstance(target, str) or target == "__global__" or target not in actors:
                    raise ValueError(f"{verify}.{name}: {kind} requires a declared actor target, got {target!r}")
                elif kind == "response":
                    _check_response(f"{verify}.{name}", claim, actors[target], enums)
                    continue
                else:
                    if not isinstance(variable, str) or not variable.strip():
                        raise ValueError(f"{verify}.{name}: missing {kind} quantifier")
                    fields = set(_index(actors[target]["stateFields"], f"{verify}.{name} state field")) | {"escalated"}
                try:
                    bind_predicate(claim["predicate"], variable=variable, fields=fields, roles=roles,
                                   constants=globals_ if variable is None else constants)
                except (KeyError, TypeError, ValueError) as exc:
                    raise ValueError(f"{verify}.{name}: invalid {kind} predicate: {exc}") from exc

    coverage = cert["coverage"]
    counts = {"verifyBlocks": len(blocks), "propertiesChecked": len(expected),
              "propertiesProved": sum(p["result"] == "proved" for p in bounded.values())}
    if any(type(coverage[k]) is not int or coverage[k] != n for k, n in counts.items()):
        raise ValueError("inconsistent verify block or property counts")
    reported = coverage["vacuousProperties"]
    if not isinstance(reported, list) or not set(reported) <= {f"{v}.{n}" for v, n in expected}:
        raise ValueError("inconsistent vacuity evidence")
    vacuous = set(reported)
    if policy["noVacuity"] and vacuous:
        raise ValueError("no_vacuity: vacuous properties " + ", ".join(sorted(vacuous)))

    for (verify, name), kind in expected.items():
        subject = f"{verify}.{name}"
        result = bounded[verify, name]
        if (subject in vacuous) != (result["result"] == "vacuous"):
            raise ValueError(f"{subject}: inconsistent vacuity evidence")
        rescued = kind == "invariant" and result["result"] == "vacuous"
        if result["result"] != "proved" and not rescued:
            raise ValueError(f"{subject}: bounded property not proved")
        if kind == "invariant" and (policy["unboundedSafety"] or rescued):
            proof = induction.get((verify, name), {})
            if proof.get("fuzzValidated") is not True:
                raise ValueError(f"{subject}: missing fuzz-validated induction proof")
        if kind == "temporal" and result.get("holdsInitially") is not False:
            raise ValueError(f"{subject}: temporal goal must start false in the initial state")
        if kind == "effect":
            triggers = bounds[verify].get("effectTriggers")
            if (result.get("scope") != "bounded" or not isinstance(triggers, dict)
                    or type(triggers.get(name)) is not int or triggers[name] <= 0):
                raise ValueError(f"{subject}: missing bounded effect proof or triggers")
    if policy["protectedIrreversibleEffects"]:
        _check_protection(ir, blocks, bounds, contracts.rules)


def assurance_blockers(ir: dict, cert: dict) -> list[str]:
    """Fail closed on malformed declarations or incomplete evidence at the JSON boundary."""
    policy = ir["assurance"]
    try:
        _check_policy(policy)
        _check_inventory(ir, cert, policy)
        if policy["mutationScore"] is not None:
            _check_mutation(cert.get("mutation"), policy["mutationScore"])
    except (KeyError, TypeError, AttributeError, ValueError) as exc:
        return [f"assurance: {exc}"]
    return []
