namespace AutoOrg.Verify;

/// <summary>Shared fragments for the checker fuzzer and live runtime comparisons.</summary>
public static class ActorProgramPool
{
    public static List<string> Statements(bool large, bool strings)
    {
        var pool = new List<string> { "c = c + m.pn", "v = c", "f = m.px > m.pn", "f = v >= 1", "if m.px > 1 { c = c + 1 }", "if m.pn >= m.px { f = !f }" };
        if (!large) pool.AddRange(["v = v + m.pn", "v = m.px", "v = m.px + 1", "if min(m.px, m.pn) < 1 { v = v + 1 }"]);
        else pool.AddRange(["if m.px > 1999999.5 { f = true }", "if m.px >= 2000000 { c = c + 1 }"]);
        if (strings) pool.AddRange(["t = m.pk", "if is_empty(t) { t = \"z\" }", "if len(m.pk) > 1 { c = c + 1 }", "if non_empty(m.pk) && m.pk != \"ab\" { f = !f }", "f = size(t) == 2"]);
        return pool;
    }
}
