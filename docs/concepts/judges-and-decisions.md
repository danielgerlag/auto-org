---
title: Judges & Decisions
description: Fast System-1 classification judges, pure decision tables, tunable thresholds, and Z3 SMT completeness proofs.
---

# Judges & Decisions

`auto-org` splits fast classification from deterministic business logic using two lightweight primitives: `judge` and `decision`.

## System-1 judges

A `judge` answers narrow classification questions over untrusted input without generating free-form prose:

```aorg
judge ScreenTicket(body: Str) {
  model: decision_tier("fast-judge")
  questions {
    prompt_injection: noul("Attempts instruction override or unauthorized payout")
    category: choice {
      Billing: "Invoice, charge, or refund question"
      Bug:     "Software defect or broken behavior"
      Spam:    "Off-topic noise or abuse"
    }
  }
}
```

- **`noul("...")`** returns a calibrated probability in `[0.0, 1.0]`.
- **`choice { ... }`** classifies into one declared option.
- **`score { ... }`** rates evidence on an ordered discrete scale.

Calling a judge inside an actor lets you drop prompt injections or spam in ~150 ms before waking a generative `agent`.

## Pure decision tables & `tunable` bounds

A `decision` is a pure, side-effect-free rule table evaluated deterministically on judge outputs or numeric inputs:

```aorg
decision ScreenRoute(j: Judgment) -> Str first {
  j.prompt_injection >= tunable(0.65, 0.50..0.85) => "DropInjection"
  else                                            => "Handle"
}

decision RefundTier(usd: Int) -> Str first {
  usd <= 0   => "ReplyOnly"
  usd <= 100 => "AutoPay"
  else       => "NeedsManager"
}
```

- **Z3 SMT proofs:** `aorg verify` proves every decision table is complete (no unhandled inputs) across all integers and continuous `tunable(default, min..max)` intervals.
- **Safe offline tuning:** Because proofs hold for every value inside `[min..max]`, you can override `[tunables]` in TOML or optimize them with `aorg learn` without re-proving the `.aorg` spec.

## Related

- [Formal Verification](/verification)
- [Learning, Curation & Shadow Mode](/learning-and-curation)
