# Skill Evals and Hill-Climbing (`evals/skills/`)

Deterministic regression evaluation and reflective Pareto hill-climbing for `skills/auto-org-author/SKILL.md` and `skills/auto-org-implement/SKILL.md`.

## Layout

- `tasks/author_dev.jsonl`, `tasks/implement_dev.jsonl`: development split visible to the hill-climber.
- `tasks/author_holdout.jsonl`, `tasks/implement_holdout.jsonl`: frozen regression gate, never shown to the optimizer.
- `tasks/reference_solutions.json`: verified reference answers used by offline tests.
- `grade.py`: deterministic grader calling `aorg contracts`, `aorg verify --fail-on-vacuity`, `aorg diff --impact`, `aorg mutate`, and `autoorg_core.bindings`.
- `run_eval.py`: regression runner reporting `pass@1`, `pass@k`, `mean_score`, mutation kill rate, and skill size.
- `hillclimb.py`: Pareto reflective optimizer (zero extra dependencies) plus optional `--optimizer gepa` backend, gated on Layer 1 drift checks, a hard line cap, and non-regression on the frozen holdout split.

## Run offline tests (no API keys)

The grader runs the CLI built from this checkout, never an `aorg` on `PATH`. Set `AORG_BIN` to grade with another executable.

```bash
dotnet build src/core/AutoOrg.Cli
python3 -m unittest discover -s evals/skills -p 'test_*.py' -v
python3 evals/skills/run_eval.py --skill author --split all --provider reference
python3 evals/skills/run_eval.py --skill implement --split all --provider reference
```

## Run regression evals against a live model

```bash
# Authoring skill (OpenRouter, OpenAI, Foundry, Anthropic, or Gemini)
OPENROUTER_API_KEY=... python3 evals/skills/run_eval.py \
  --skill author --split holdout \
  --provider openrouter --model openai/gpt-4.1-mini \
  --repair-turns 2 \
  --json-out /tmp/author-eval.json

# Gate a PR against a recorded baseline
OPENROUTER_API_KEY=... python3 evals/skills/run_eval.py \
  --skill author --split holdout \
  --provider openrouter --model openai/gpt-4.1-mini \
  --baseline /tmp/author-baseline.json --fail-on-regression
```

## Hill-climb a skill

```bash
# Built-in zero-dependency reflective Pareto hill-climber
OPENROUTER_API_KEY=... python3 evals/skills/hillclimb.py \
  --skill author \
  --provider openrouter --model openai/gpt-4.1-mini \
  --proposer-model anthropic/claude-sonnet-4.5 \
  --iterations 4 --max-lines 220 \
  --out /tmp/SKILL.candidate.md \
  --report-out /tmp/hillclimb-report.json

# Optional GEPA backend (`pip install gepa`)
OPENROUTER_API_KEY=... python3 evals/skills/hillclimb.py \
  --skill author --optimizer gepa \
  --provider openrouter --model openai/gpt-4.1-mini \
  --proposer-model openrouter/anthropic/claude-sonnet-4.5 \
  --out /tmp/SKILL.gepa.md
```

A candidate is promoted only when it passes Layer 1 hygiene/drift checks, stays within `--max-lines`, improves the `dev` split, and does not regress the frozen `holdout` split.
