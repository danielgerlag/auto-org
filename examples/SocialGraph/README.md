# SocialGraph — Autonomous Social Graph of Talking Agents

A live interactive web app (available on **both MAF `.NET 10` and LangGraph `Python 3.12`**) modeling a 4-agent social graph (**Alice**, **Bob**, **Cara**, **Dan**):

- **Talk to any agent**: Click an agent node on the live SVG graph and send a message—then watch them reply and pass the conversation randomly across their friends in real time over SSE!
- **Autonomous random chatter**: Click **Trigger Random Chatter** or toggle **Auto-Chatter** to watch the village socialize on its own.
- **Private Diaries + Shared TownSquare**: Each agent has its own isolated `private_memory { diary: kv }` plus shared Foundry vector memory (`TownSquare`) and persistent `thread_by(thread_id)` history.
- **Formally Verified Termination (`social.aorg`)**: Deterministic `SocialRouterActor` + `extern fn pick_next_friend ... ensures` mathematically prove `BoundedChatterStorm` (`hops <= 4`) and `NeverTalksToSelf` even under demonic agents.

## Run Locally (Opens Web UI at `http://localhost:8082`)

```bash
# MAF (.NET 10) Web App
dotnet run --project examples/SocialGraph/maf

# LangGraph (Python 3.12) Web App
src/langgraph/.venv/bin/python examples/SocialGraph/langgraph/app.py

# Scripted 1-round CLI demo (both runtimes)
dotnet run --project examples/SocialGraph/maf -- --demo
src/langgraph/.venv/bin/python examples/SocialGraph/langgraph/app.py --demo
```
