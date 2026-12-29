# Starter organizations

Each folder is a complete small organization that a person can try without knowing anything about auto-org. The folder name is its id. Tools discover templates by listing this directory, so no code names one.

| File | Purpose |
| :--- | :--- |
| `org.aorg` | The organization, with a `verify` block that proves its safety rules |
| `template.json` | What it is for, in plain language, and the first message to send |
| `scenario.json` | Steps that try it with mock tools |

`schema.json` defines both JSON files.

## `template.json`

- `whenToUse`: phrases a person might say when this template fits.
- `needsModel`: true if `org.aorg` has agents or judges. The others run without connecting a model.
- `tools`: every tool, what it does, and whether it is irreversible.
- `start`: the first message, with its sender, target and an example payload.
- `roles`: every human role and what that person decides.

## `scenario.json`

Each scenario runs in a fresh organization. A template needs at least one `happy` and one `refusal` path.

| Step | Meaning |
| :--- | :--- |
| `send` | Send a message as an outside sender |
| `expectTask` | Wait until a role has this task. `context` checks some of what the person is shown |
| `respond` | Answer the task as that role |
| `expectOutput` | Wait for a message the organization sends out. `fields` checks some of its values |

`irreversibleCalls` lists every irreversible call the scenario makes, in order. It must be empty on a refusal path. A scenario must also finish with no unanswered tasks.

`clock` shortens durations while a scenario runs, so reminders and deadlines really happen. `{"7d": "1s"}` changes every `sla`, `after` and `every` of `7d` in a copy of the organization. If only one of them should be shortened, give the others a different duration.

Text in `expectOutput` is compared up to its first 36 characters, because the server's log cuts longer values.

## Rules

- Every message from outside is an `input` in a `verify` block. Other routes are not offered to desktop agents.
- Every irreversible tool operation has an `effect` rule that uses `approved_by(...)`. This also stops agents from using the tool.
- Together, the happy paths use every irreversible operation.

## Check the templates

```bash
python3 scripts/verify_templates.py                  # all templates
python3 scripts/verify_templates.py <id>             # one template
python3 scripts/verify_templates.py --aorg "<command>" --aorg-server "<command>"
```

This validates the JSON, compares it with `org.aorg`, runs `aorg verify`, then plays the scenarios on a temporary `aorg-server` with mock tools. Scenarios of templates that need a model are checked against `org.aorg` but not run, and the output says so.
