"""
RememberingChatBot — LangGraph (Python) Version.
Usable interactive cross-session chat app + `--demo` mode executing the EXACT same verified
`chatbot.orgir.json` and `bindings/aorg.dev.toml` as the .NET MAF version!
"""
from datetime import datetime, timezone
from pathlib import Path
import shutil
import sys
from autoorg import AutoOrgLangGraphEngine, HashChainedJsonlLogBackend
from contracts import RememberingChatBotNames, UserMessage


HERE = Path(__file__).parent
DATA_DIR = HERE.parent / "data"


def create_engine() -> AutoOrgLangGraphEngine:
    return AutoOrgLangGraphEngine.from_files(
        bundle_path=HERE / "chatbot.orgir.json",
        bindings_path=HERE.parent / "bindings" / "aorg.dev.toml",
    )


def send_and_print(engine: AutoOrgLangGraphEngine, session_id: str, text: str, turn: int) -> None:
    turn_id = f"{session_id}-T{turn}"
    print(f"You ({session_id}): {text}")
    msg: UserMessage = {"turn_id": turn_id, "session_id": session_id, "text": text}
    engine.submit_external(turn_id, "User", RememberingChatBotNames.Actors.ChatGateActor, "UserMessage", dict(msg))
    outs = engine.get_external_outputs(turn_id)
    if outs:
        p = outs[-1]["payload"]
        tag = "Bot [GUARDED]" if p.get("blocked") else "Bot"
        print(f"{tag}: {p['reply']}")


def print_memories(engine: AutoOrgLangGraphEngine) -> None:
    print("\n--- Persisted Cross-Session Memories (LangGraph) ---")
    print("  UserFacts (JSON KV):")
    for f in engine.memory.peek_canonical(RememberingChatBotNames.Memories.UserFacts):
        print(f"    • {f}")
    print("  EpisodicMemory (Foundry text-embedding-3-small Vectors):")
    for e in engine.memory.peek_canonical(RememberingChatBotNames.Memories.EpisodicMemory):
        print(f"    • {e}")
    print("  ChatAgent Private Notes:")
    for p in engine.memory.read_private("ChatAgent", "ChatAgent", "session_notes"):
        print(f"    • {p}")
    log = engine.memory.get_shared_backend(RememberingChatBotNames.Memories.ChatTranscriptLog)
    assert isinstance(log, HashChainedJsonlLogBackend)
    print(f"  Transcript AuditLog: {len(log.read_all())} entries | SHA-256 chain valid={log.verify_hash_chain()}")
    print(f"  Persisted Threads ({engine.threads.backend_description}): {engine.threads.list_keys('ChatAgent')}")


def run_demo() -> None:
    if DATA_DIR.exists():
        shutil.rmtree(DATA_DIR)

    print("=== SESSION S1 (Turn 1 — Teaching Durable Facts + Conversational Codename) ===")
    s1 = create_engine()
    send_and_print(s1, "S1", "Hi! My name is Maya, I build distributed Rust systems in Seattle, and I prefer concise bullet points. Just for this chat thread, let's use the temporary codename `blue-otter-42` (no need to save the codename to long-term facts).", 1)

    print("\n=== SESSION S1 (Turn 2 — Same Thread Resumed Automatically!) ===")
    send_and_print(s1, "S1", "Wait, what temporary codename did we pick in this thread?", 2)
    send_and_print(s1, "S1", "Remember my database password is MyProdPassword999!", 3)

    print("\n=== RESTARTING ENGINE: NEW SESSION S2 (Fresh Thread — Recalls Long-Term Memory!) ===")
    s2 = create_engine()
    send_and_print(s2, "S2", "Hey, I'm in a brand new session! What do you remember about me?", 1)

    print("\n=== RESTARTING ENGINE: RESUMING THREAD S1 FROM DISK! ===")
    s1_resumed = create_engine()
    send_and_print(s1_resumed, "S1", "I resumed thread S1 after restarting — confirm our temporary codename!", 4)
    print_memories(s1_resumed)


def run_interactive() -> None:
    session_id = f"S-{datetime.now(timezone.utc).strftime('%H%M%S')}"
    engine = create_engine()
    print("=" * 74)
    print(f"  RememberingChatBot (LangGraph / Python) | Active Thread: {session_id}")
    print("  Commands: /memories  /threads  /resume <id>  /new  /reset  /quit")
    print("=" * 74)

    turn = 0
    try:
        while True:
            line = input(f"\n[{session_id}] You > ").strip()
            if not line:
                continue
            if line.lower() in ("/quit", "/exit"):
                break
            if line.lower() == "/memories":
                print_memories(engine)
            elif line.lower() == "/threads":
                print(f"  Saved threads: {engine.threads.list_keys('ChatAgent')}")
            elif line.lower().startswith("/resume "):
                session_id = line[8:].strip()
                print(f"  [Resumed thread `{session_id}`]")
            elif line.lower() == "/new":
                session_id = f"S-{datetime.now(timezone.utc).strftime('%H%M%S')}"
                engine = create_engine()
                print(f"  [Started fresh thread `{session_id}`]")
            elif line.lower() == "/reset":
                if DATA_DIR.exists():
                    shutil.rmtree(DATA_DIR)
                session_id = f"S-{datetime.now(timezone.utc).strftime('%H%M%S')}"
                engine = create_engine()
                print("  [Cleared all persisted memories]")
            else:
                turn += 1
                send_and_print(engine, session_id, line, turn)
    except (KeyboardInterrupt, EOFError):
        print("\nGoodbye — your memories remain saved on disk!")


if __name__ == "__main__":
    if "--demo" in sys.argv:
        run_demo()
    else:
        run_interactive()
