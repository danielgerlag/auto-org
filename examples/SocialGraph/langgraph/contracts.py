# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: SocialGraph v0.1.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class SocialGraphNames:
    class Actors:
        SocialRouterActor = "SocialRouterActor"
    class Agents:
        Alice = "Alice"
        Bob = "Bob"
        Cara = "Cara"
        Dan = "Dan"
    class Roles:
        Moderator = "Moderator"
    class Memories:
        TownSquare = "TownSquare"
        ChatterLog = "ChatterLog"

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class UserPrompt(TypedDict):
    event_id: str
    target_agent: str
    text: str

class TurnPrompt(TypedDict):
    event_id: str
    thread_id: str
    from_name: str
    text: str
    hop: int

class AgentReply(TypedDict):
    event_id: str
    speaker: str
    text: str
    ping_friend: str

class ChatterPosted(TypedDict):
    event_id: str
    speaker: str
    listener: str
    text: str
    hop: int

class SocialGraphExterns(Protocol):
    async def pick_next_friend(self, ctx: OrgCallContext, speaker: str, preferred: str) -> str: ...

