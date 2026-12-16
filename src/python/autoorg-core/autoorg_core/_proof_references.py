"""Reference binding for named assertions and effects, mirroring .NET ProofReferenceBinder."""
from __future__ import annotations

import math
from typing import Any

_ARITY = {"min": 2, "max": 2, "abs": 1, "size": 1, "len": 1, "count": 1,
          "is_empty": 1, "non_empty": 1, "not_empty": 1}
_BINARY = {"&&", "||", "implies", "==", "!=", "<", "<=", ">", ">=", "+", "-", "in", "subset_of"}


def bind_predicate(predicate: dict[str, Any], *, variable: str | None, fields: set[str],
                   roles: set[str], constants: set[str], effect_args: list[str] | None = None) -> bool:
    """Bind even short-circuited branches. Only effects can require approval evidence."""
    pending = [predicate]
    approval = False
    while pending:
        expr = pending.pop()
        if not isinstance(expr, dict):
            raise ValueError("expected a predicate expression")
        kind = expr.get("$type")
        if kind == "lit":
            value = expr.get("value")
            if not isinstance(value, (bool, str, int, float)) or isinstance(value, float) and not math.isfinite(value):
                raise ValueError("invalid proof literal")
        elif kind == "tunable" and effect_args is None:
            for key in ("defaultVal", "minVal", "maxVal"):
                value = expr.get(key)
                if type(value) is not int and not (type(value) is float and math.isfinite(value)):
                    raise ValueError(f"invalid tunable {key}")
        elif kind == "ident":
            name = expr["name"]
            if effect_args is not None:
                bound = name != "state" and (name in effect_args or name in constants)
            else:
                bound = name == variable or name in constants
            if not isinstance(name, str) or not name or not bound:
                raise ValueError(f"unbound identifier '{name}'")
        elif kind == "member":
            target = expr["target"]
            if variable is None or target["$type"] != "ident" or target["name"] != variable or expr["member"] not in fields:
                raise ValueError(f"unknown state field '{expr['member']}' or quantifier")
        elif kind == "call":
            fn, args = expr["funcName"], expr["args"]
            if not isinstance(args, list):
                raise ValueError(f"invalid arguments for '{fn}'")
            if fn == "approved_by" and effect_args is not None:
                names = [a["name"] if a["$type"] == "ident" else None for a in args]
                if not names or names[0] == "state" or names[0] not in roles or names[0] in effect_args or names[1:] != effect_args:
                    raise ValueError("approved_by requires a declared role and every argument in declaration order")
                approval = True
            elif _ARITY.get(fn) == len(args):
                pending.extend(args)
            else:
                raise ValueError(f"unsupported proof call '{fn}' or wrong argument count")
        elif kind == "binary" and expr["op"] in _BINARY:
            pending.extend((expr["left"], expr["right"]))
        elif kind == "unary" and expr["op"] in {"!", "-"}:
            pending.append(expr["operand"])
        elif kind == "set" and isinstance(expr["elements"], list):
            pending.extend(expr["elements"])
        else:
            raise ValueError(f"unsupported proof expression '{kind}'")
    return approval
