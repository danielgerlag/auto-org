"""Declarative `aorg.<env>.toml` bindings loader + tunable interval validator (Python 3.11+ stdlib `tomllib`)."""
from __future__ import annotations

import math
from pathlib import Path
import tomllib
from typing import Any


class OrgBindingsValidationError(ValueError):
    pass


def load_bindings(path: str | Path) -> dict[str, Any]:
    with open(path, "rb") as f:
        return tomllib.load(f)


def extract_tunable_bounds(bundle: dict[str, Any]) -> dict[str, tuple[float, float]]:
    bounds: dict[str, tuple[float, float]] = {}

    def scan(expr: dict[str, Any], dec_name: str, counter: list[int]) -> None:
        k = expr["$type"]
        if k == "tunable":
            bounds[f"{dec_name}#{counter[0]}"] = (float(expr["minVal"]), float(expr["maxVal"]))
            counter[0] += 1
        elif k == "unary":
            scan(expr["operand"], dec_name, counter)
        elif k == "binary":
            scan(expr["left"], dec_name, counter)
            scan(expr["right"], dec_name, counter)
        elif k == "call":
            for a in expr["args"]:
                scan(a, dec_name, counter)

    for dec in bundle["ir"]["decisions"]:
        c = [0]
        for row in dec["rows"]:
            scan(row["condition"], dec["name"], c)
            scan(row["result"], dec["name"], c)
    return bounds


def validate_tunables(bindings: dict[str, Any], bundle: dict[str, Any]) -> dict[str, float]:
    overrides = bindings.get("tunables", {})
    bounds = extract_tunable_bounds(bundle)
    validated: dict[str, float] = {}
    for k, val in overrides.items():
        if k not in bounds:
            raise OrgBindingsValidationError(f"Unknown tunable override '{k}'")
        lo, hi = bounds[k]
        fval = float(val)
        if not math.isfinite(fval) or fval < lo or fval > hi:
            raise OrgBindingsValidationError(f"Tunable '{k}={fval}' outside proven finite range [{lo}..{hi}]")
        validated[k] = fval
    return validated
