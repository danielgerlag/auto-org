# AUTO-GENERATED Plane 2 Zero-Logic Contracts — DO NOT EDIT
# Source Org: RememberingChatBot v0.1.0
from __future__ import annotations
from typing import Literal, Protocol, TypedDict

class RememberingChatBotNames:
    class Actors:
        ChatGateActor = "ChatGateActor"
    class Agents:
        ChatAgent = "ChatAgent"
    class Roles:
        SupportAdmin = "SupportAdmin"
    class Memories:
        UserFacts = "UserFacts"
        EpisodicMemory = "EpisodicMemory"
        ChatTranscriptLog = "ChatTranscriptLog"

class OrgCallContext(TypedDict, total=False):
    correlation_id: str
    caller_principal: str
    idempotency_key: str | None

class UserMessage(TypedDict):
    turn_id: str
    session_id: str
    text: str

class DraftReply(TypedDict):
    turn_id: str
    reply: str

class ChatReply(TypedDict):
    turn_id: str
    reply: str
    blocked: bool

