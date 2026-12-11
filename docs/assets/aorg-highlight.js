(() => {
  const DECL_KEYWORDS = new Set([
    "org", "unit", "enum", "msg", "tool", "memory", "memory_group", "private_memory",
    "judge", "decision", "role", "actor", "agent", "policy", "verify", "world", "learn"
  ]);
  const FN_KEYWORDS = new Set(["op", "fn", "extern"]);
  const VERIFY_KEYWORDS = new Set(["invariant", "temporal"]);
  const CONTROL_KEYWORDS = new Set([
    "if", "else", "when", "on", "from", "require", "stash_until", "emit", "call",
    "append", "request_approval", "escalate", "decide", "by", "ensures", "always",
    "eventually", "forall", "implies", "in", "subset_of", "on_timeout", "on_hash",
    "reason", "keyed_by", "thread_by", "version", "world_emit", "deny", "let", "pub"
  ]);
  const SECTION_KEYWORDS = new Set([
    "state", "harness", "questions", "bounds", "model", "max_turns", "memory_groups",
    "tools", "decisions", "receives", "emits", "escalates_to", "directive", "effect",
    "ops", "classification", "sla", "approvers", "vetoers", "consult", "maximize",
    "table", "utility", "protocol"
  ]);
  const MODE_CONSTANTS = new Set([
    "unique", "first", "collect", "daci", "signoff", "consent", "quorum_vote",
    "pure", "read_only", "sandboxed_mutating", "external_irreversible",
    "kv", "log", "semantic", "graph", "artifact", "read", "write", "propose", "curate",
    "default_reject", "Public", "Internal", "Confidential", "Restricted", "External"
  ]);
  const BUILTINS = new Set([
    "tunable", "tier", "decision_tier", "noul", "predicate", "choice", "score",
    "box", "linear", "is_empty", "non_empty", "hash", "classification"
  ]);
  const PRIMITIVE_TYPES = new Set([
    "Id", "Hash", "Str", "Int", "Float", "Bool", "Judgment", "Set", "Role", "Option", "List"
  ]);
  const BOOLEANS = new Set(["true", "false"]);

  const TOKEN_RE = new RegExp(
    [
      "(?<comment>//[^\\n]*)",
      '(?<tstring>"""[\\s\\S]*?""")',
      '(?<string>"(?:\\\\.|[^"\\\\\\n])*")',
      "(?<duration>\\b\\d+(?:s|m|h|d)\\b)",
      "(?<number>\\b\\d[\\d_]*(?:\\.\\d+)?\\b)",
      "(?<arrow>->|=>|~>|\\.\\.)",
      "(?<op>==|!=|<=|>=|&&|\\|\\||\\+=|[<>!=+\\-*|])",
      "(?<ident>[A-Za-z_][A-Za-z0-9_]*)"
    ].join("|"),
    "g"
  );

  function escapeHtml(str) {
    return str
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;");
  }

  function highlightAorg(source) {
    let out = "";
    let last = 0;
    let expectTypeName = false;
    let expectFnName = false;

    for (const m of source.matchAll(TOKEN_RE)) {
      const idx = m.index ?? 0;
      if (idx > last) {
        out += escapeHtml(source.slice(last, idx));
      }

      const g = m.groups || {};
      const raw = m[0];
      const safe = escapeHtml(raw);
      let cls = "";

      if (g.comment) {
        cls = "aorg-comment";
      } else if (g.tstring || g.string) {
        cls = "aorg-string";
        expectTypeName = false;
        expectFnName = false;
      } else if (g.duration || g.number) {
        cls = "aorg-number";
        expectTypeName = false;
        expectFnName = false;
      } else if (g.arrow) {
        cls = "aorg-arrow";
        expectTypeName = false;
        expectFnName = false;
      } else if (g.op) {
        cls = "aorg-op";
        expectTypeName = false;
        expectFnName = false;
      } else if (g.ident) {
        if (expectTypeName) {
          cls = "aorg-type-name";
          expectTypeName = false;
        } else if (expectFnName) {
          cls = "aorg-fn-name";
          expectFnName = false;
        } else if (DECL_KEYWORDS.has(raw)) {
          cls = "aorg-decl";
          expectTypeName = raw !== "private_memory";
        } else if (FN_KEYWORDS.has(raw)) {
          cls = "aorg-decl";
          expectFnName = raw !== "extern";
        } else if (VERIFY_KEYWORDS.has(raw)) {
          cls = "aorg-verify";
          expectFnName = true;
        } else if (CONTROL_KEYWORDS.has(raw)) {
          cls = "aorg-kw";
        } else if (SECTION_KEYWORDS.has(raw)) {
          cls = "aorg-section";
        } else if (BUILTINS.has(raw)) {
          cls = "aorg-builtin";
        } else if (PRIMITIVE_TYPES.has(raw)) {
          cls = "aorg-type";
        } else if (MODE_CONSTANTS.has(raw)) {
          cls = "aorg-mode";
        } else if (BOOLEANS.has(raw)) {
          cls = "aorg-bool";
        } else if (source[idx + raw.length] === "(") {
          cls = "aorg-call";
        }
      }

      out += cls ? `<span class="${cls}">${safe}</span>` : safe;
      last = idx + raw.length;
    }

    if (last < source.length) {
      out += escapeHtml(source.slice(last));
    }
    return out;
  }

  function run() {
    document.querySelectorAll("code.language-aorg, div.language-aorg pre code").forEach((el) => {
      if (el.dataset.aorgHighlighted) return;
      el.innerHTML = highlightAorg(el.textContent || "");
      el.dataset.aorgHighlighted = "true";
      const pre = el.closest("pre");
      if (pre) pre.dataset.lang = "aorg";
    });

    // Add subtle language labels to all fenced code blocks
    document.querySelectorAll("div[class*='language-']").forEach((wrap) => {
      const m = wrap.className.match(/language-([a-z0-9_+-]+)/i);
      const pre = wrap.querySelector("pre");
      if (m && pre && !pre.dataset.lang) {
        pre.dataset.lang = m[1].toLowerCase();
      }
    });
  }

  if (document.readyState === "loading") {
    document.addEventListener("DOMContentLoaded", run);
  } else {
    run();
  }
})();
