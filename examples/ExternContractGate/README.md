# Extern Contract Gate (`extern fn ... ensures`)

A 100% offline dual-runtime (`.NET 10` + `Python 3.12`) example demonstrating how `extern fn ... ensures` guards host-implemented calculations and read-only lookups before an actor commits state or fires irreversible tools.

## Spec (`refund-calculator.aorg`)

```aorg
extern fn calc_prorated_refund(captured_usd: Int, days_used: Int) -> Int
  ensures result >= 0 && result <= captured_usd
```

- **Scenario 1 (valid return):** Host code performs a read-only lookup (`await Task.Delay(25, ct)` in `.NET`, sync callable in `Python`), returns `$120` for a `$200` order used 8 days, satisfies `ensures`, commits state, and dispatches `PaymentApi.issue_refund`.
- **Scenario 2 (buggy return):** Host code returns `$250` for a `$200` order. `OrgStepKernel` / `PythonOrgStepKernel` catches `ENSURES_VIOLATION`, rolls back the actor state draft, and fires zero `PaymentApi` calls.

## Run offline

```bash
# 1. Formally verify and build the portable OrgBundle
aorg verify examples/ExternContractGate/refund-calculator.aorg
aorg build examples/ExternContractGate/refund-calculator.aorg -o examples/ExternContractGate/refund-calculator.orgir.json

# 2. Run the .NET 10 async extern example
dotnet run --project examples/ExternContractGate/maf

# 3. Run the Python 3.12 LangGraph example against the exact same bundle
python examples/ExternContractGate/langgraph/app.py
```
