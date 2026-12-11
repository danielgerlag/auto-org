# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: TutorialVideoStudio v0.3.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class TutorialVideoStudioNames:
    class Actors:
        StudioPipelineActor = "StudioPipelineActor"
    class Agents:
        ResearchAgent = "ResearchAgent"
        ScriptAgent = "ScriptAgent"
        ProductionDirectorAgent = "ProductionDirectorAgent"
        VideoQAAgent = "VideoQAAgent"
    class Roles:
        Producer = "Producer"
    class Memories:
        StyleGuide = "StyleGuide"
        StudioAuditLog = "StudioAuditLog"

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class StartProject(TypedDict):
    project_id: str
    tutorial_url: str
    app_url: str
    min_duration_sec: int
    max_duration_sec: int
    notes: str

class ResearchTask(TypedDict):
    project_id: str
    tutorial_url: str
    app_url: str
    min_duration_sec: int
    max_duration_sec: int
    notes: str

class ResearchReply(TypedDict):
    project_id: str
    user_answer: str

class ResearchQuestion(TypedDict):
    project_id: str
    question: str
    summary_so_far: str

class ResearchReady(TypedDict):
    project_id: str
    summary: str
    research_hash: str

class ScriptTask(TypedDict):
    project_id: str
    tutorial_url: str
    app_url: str
    min_duration_sec: int
    max_duration_sec: int
    research_hash: str
    feedback: str

class ScriptReply(TypedDict):
    project_id: str
    user_feedback: str

class ScriptQuestion(TypedDict):
    project_id: str
    question: str
    summary_so_far: str

class ScriptDraftReady(TypedDict):
    project_id: str
    scene_count: int
    est_duration_sec: int
    narration_preview: str
    script_hash: str

class UserAnswer(TypedDict):
    project_id: str
    answer: str

class ScriptRevisionRequested(TypedDict):
    project_id: str
    feedback: str

class ApprovalGranted(TypedDict):
    project_id: str
    role: str
    payload_hash: str

class ProductionTask(TypedDict):
    project_id: str
    tutorial_url: str
    app_url: str
    script_hash: str
    rev: int
    feedback: str

class AssetsRendered(TypedDict):
    project_id: str
    rev: int
    assets_hash: str
    clip_summary: str

class QAVerdict(TypedDict):
    project_id: str
    rev: int
    assets_hash: str
    approved: bool
    notes: str

class StageUpdate(TypedDict):
    project_id: str
    stage: str
    detail: str

class UserPromptRequired(TypedDict):
    project_id: str
    prompt_kind: str
    question: str
    summary: str
    payload_hash: str

class VideoPublished(TypedDict):
    project_id: str
    output_path: str
    assets_hash: str

class pw_PlaywrightCliTool(Protocol):
    async def open(self, ctx: OrgCallContext, url: str) -> str: ...
    async def goto(self, ctx: OrgCallContext, url: str) -> str: ...
    async def resize(self, ctx: OrgCallContext, width: int, height: int) -> str: ...
    async def snapshot(self, ctx: OrgCallContext) -> str: ...
    async def click(self, ctx: OrgCallContext, ref: str) -> str: ...
    async def fill(self, ctx: OrgCallContext, ref: str, text: str) -> str: ...
    async def press(self, ctx: OrgCallContext, key: str) -> str: ...
    async def highlight(self, ctx: OrgCallContext, ref: str) -> str: ...
    async def scroll(self, ctx: OrgCallContext, dx: int, dy: int) -> str: ...
    async def screenshot(self, ctx: OrgCallContext, filename: str) -> str: ...
    async def video_start(self, ctx: OrgCallContext, filename: str) -> str: ...
    async def video_chapter(self, ctx: OrgCallContext, title: str, duration_ms: int) -> str: ...
    async def video_show_actions(self, ctx: OrgCallContext) -> str: ...
    async def video_stop(self, ctx: OrgCallContext) -> str: ...
    async def close(self, ctx: OrgCallContext) -> str: ...

class WebDocsTool(Protocol):
    async def fetch_page(self, ctx: OrgCallContext, url: str) -> str: ...
    async def list_links(self, ctx: OrgCallContext, url: str) -> str: ...

class StudioWorkspaceTool(Protocol):
    async def write_research(self, ctx: OrgCallContext, markdown: str) -> str: ...
    async def read_research(self, ctx: OrgCallContext) -> str: ...
    async def write_script(self, ctx: OrgCallContext, json_content: str) -> str: ...
    async def read_script(self, ctx: OrgCallContext) -> str: ...
    async def render_voiceover(self, ctx: OrgCallContext, scene_id: str, narration_text: str) -> str: ...
    async def record_animated_diagram(self, ctx: OrgCallContext, scene_id: str, html_content: str, duration_sec: float, caption: str) -> str: ...
    async def record_screen_demo(self, ctx: OrgCallContext, scene_id: str, target_url: str, actions_json: str, duration_sec: float, caption: str) -> str: ...
    async def mux_video_clip(self, ctx: OrgCallContext, scene_id: str, video_path: str, duration_sec: float) -> str: ...
    async def inspect_clips(self, ctx: OrgCallContext) -> str: ...
    async def compute_assets_hash(self, ctx: OrgCallContext) -> str: ...

class VideoCompositorTool(Protocol):
    async def assemble_final_mp4(self, ctx: OrgCallContext, project_id: str, assets_hash: str) -> str: ...

