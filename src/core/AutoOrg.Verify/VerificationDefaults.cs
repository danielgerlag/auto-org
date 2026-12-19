namespace AutoOrg.Verify;

/// <summary>Bound defaults shared by every verification engine (BFS checker, TLA+ emitter, symbolic backends).</summary>
public static class VerificationDefaults
{
    public const int MaxMailboxes = 4;
    public const int MaxAgentSteps = 4;
    public const int MaxRepeatTicks = 2;
    public const int MaxSuspendedTurns = 4;
}
