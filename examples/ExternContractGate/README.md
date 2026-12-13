# Extern Contract Gate (`extern fn ... ensures`)

A 100% offline dual-runtime (`.NET 10` + `Python 3.12`) example demonstrating how `extern fn ... ensures` guards host-implemented calculations and read-only lookups before an actor commits state or fires irreversible tools.

## Spec (`refund-calculator.aorg`)

```aorg
extern fn calc_prorated_refund(captured_usd: Int, days_used: Int) -> Int
  ensures result >= 0 && result <= captured_usd
```

## Run offline right away (uses the pre-compiled `refund-calculator.orgir.json` bundle)

```bash
# Python 3.12 (zero .NET or Azure required after `pip install --pre autoorg-langgraph`)
python examples/ExternContractGate/langgraph/app.py

# .NET 10
dotnet run --project examples/ExternContractGate/maf
```

### What you should see

- **Scenario 1 (valid return):** Host code returns `$120` for a `$200` order used 8 days. The postcondition passes, actor state commits (`settled=True, refund_usd=120`), and `PaymentApi.issue_refund` fires once.
- **Scenario 2 (buggy return):** Host code returns `$250` for a `$200` order. The step kernel raises `ENSURES_VIOLATION`, rolls back `ORD-200` (`state=uncommitted`), and fires **zero** additional `PaymentApi` calls (`total calls still=1`).

## Optional: Edit & recompile `refund-calculator.aorg`

You only need the `.NET 10` `aorg` CLI if you modify `refund-calculator.aorg` and want to re-verify and rebuild `refund-calculator.orgir.json`:

```bash
aorg verify examples/ExternContractGate/refund-calculator.aorg
aorg build examples/ExternContractGate/refund-calculator.aorg -o examples/ExternContractGate/refund-calculator.orgir.json
```
