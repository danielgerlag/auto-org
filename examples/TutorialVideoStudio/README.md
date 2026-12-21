# TutorialVideoStudio — Interactive Autonomous Tutorial Video Studio Web App

An interactive web app built on `auto-org` (available on **both MAF `.NET 10` and LangGraph `Python 3.12`**) that turns **any documentation URL** (plus an optional live app URL) and your **desired video length range** into a narrated 1280×720 H.264/AAC MP4 tutorial video.

## Studio Pipeline (`video-studio.aorg`)

1. **`ResearchAgent` (`[project_id]` + `WebDocs` tool)**: Fetches your tutorial URL, discovers and explores adjacent documentation pages, saves structured research notes, and **asks you clarifying questions** right in the Web UI before scripting begins.
2. **`ScriptAgent` (`[project_id]`)**: Plans **whatever number of scenes** naturally fits your `[min_duration_sec .. max_duration_sec]` target (mixing animated HTML5/SVG `diagram`, `code`, and live Playwright `screen_demo` scenes), asks clarifying questions if needed, and iterates with you on revisions until you click **✅ Approve & Render**.
3. **System-1 `ScreenScript` Judge + Human `Producer` Gate**: Guards script quality and enforces explicit user approval on the exact `script_hash` before rendering starts.
4. **`ProductionDirectorAgent` (`gpt-6.2-sol`)**: Synthesizes voiceover via **Microsoft Foundry `gpt-4o-mini-tts`**, local macOS `say`/`espeak-ng`/`espeak`, or a duration-matched silent track when no speech engine is installed. It then builds animated HTML5/SVG explainers and records live Playwright browser walkthroughs.
5. **`VideoQAAgent` (`DeepSeek-V4-Flash`)**: Verifies all rendered scenes via `ffprobe` + non-blank frame checks before deterministic **`StudioPipelineActor`** stitches the final MP4 via `ffmpeg` in the post-commit Outbox.

### Formally Verified Invariant (`StudioGuarantees`)
- `NeverPublishWithoutProducerAndQA` — final MP4 assembly is impossible unless `Producer` approved the script and `VideoQAAgent` verified the exact `assets_hash`.

## Run the Interactive Studio Web App (`http://localhost:8084`)

Configure `FOUNDRY_ENDPOINT`, sign in with `az login`, and match the model deployments in `bindings/aorg.dev.toml` to your Foundry resource. Rendering also needs `ffmpeg`, `ffprobe`, and Playwright's browser dependencies. TTS defaults to `auto`: it uses Foundry only when `FOUNDRY_TTS_ENDPOINT` resolves, otherwise `say`, `espeak-ng`, `espeak`, or a silent AAC track so rendering remains usable on Linux and provider-only hosts.

When testing a Bedrock binding, keep `ScriptAgent`'s generated one-tool-per-turn protocol intact: each workspace read/write finishes before the next dependent call, and `write_script` returns the persisted `script_hash` directly.

On a fresh clone, restore the pinned Playwright skill before verifying or starting the MAF app:

```bash
aorg fetch examples/TutorialVideoStudio/video-studio.aorg
aorg verify examples/TutorialVideoStudio/video-studio.aorg

# MAF (.NET 10) Web App
dotnet run --project examples/TutorialVideoStudio/maf

# Or LangGraph (Python 3.12) Web App
python examples/TutorialVideoStudio/langgraph/app.py
```

Open **`http://localhost:8084`**, paste any tutorial/docs URL (e.g. `https://danielgerlag.github.io/auto-org/live-treasury-bank`), set your desired Min/Max duration, answer the Research & Script agents' clarifying questions, approve or revise the scenes, and watch the rendered MP4 right inside the browser!
