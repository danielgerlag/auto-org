<script setup lang="ts">
import { onBeforeUnmount, onMounted, ref } from 'vue'

interface StageInfo {
  id: number
  short: string
  title: string
  command: string
  artifact: string
  summary: string
  color: string
}

const stages: StageInfo[] = [
  {
    id: 0,
    short: '1. Author',
    title: 'Author the spec, libraries, and skills',
    command: 'aorg init ./my-org --target maf  |  aorg fetch org.aorg',
    artifact: 'org.aorg + libs/*.aorg + aorg.lock',
    summary:
      'Declare messages, agents, deterministic actors, memory groups, human roles, policies, and invariants in one .aorg file. Import reusable tool libraries and pin remote GitHub skills into aorg.lock.',
    color: 'var(--vp-c-brand-1)'
  },
  {
    id: 1,
    short: '2. Verify',
    title: 'Prove safety and liveness offline',
    command: 'aorg verify org.aorg --backend tlc',
    artifact: 'Static taint pass + Z3 SMT proofs + BFS / TLA+ TLC check',
    summary:
      'Run static policy and taint checks, prove decision tables across continuous tunable bounds with Z3 SMT, and exhaustively model-check adversarial agents with built-in BFS or external TLA+ TLC.',
    color: 'var(--vp-c-accent-purple)'
  },
  {
    id: 2,
    short: '3. Seal',
    title: 'Seal the proof-carrying OrgBundle and contracts',
    command: 'aorg build org.aorg --backend tlc  |  aorg contracts org.aorg --lang python',
    artifact: '*.orgir.json (contract_sha256 + law_sha256) + I*Tool / TypedDict contracts',
    summary:
      'Compile verified law into a portable OrgBundle carrying cryptographic hashes and proof attestation, plus optional zero-logic C# (Roslyn) or Python contracts for tool adapters.',
    color: 'var(--vp-c-accent-emerald)'
  },
  {
    id: 3,
    short: '4. Bind',
    title: 'Bind runtimes, models, memory, and tools in TOML',
    command: 'bindings/aorg.dev.toml  |  bindings/aorg.copilot.toml  |  bindings/aorg.deepagents.toml',
    artifact: 'Validated bindings (Foundry, Copilot SDK, Orleans, LangGraph, Deep Agents)',
    summary:
      'Map abstract model tiers, System-1 judges, memory backends, thread compaction, and MCP or CLI tools in environment-specific TOML without editing .aorg or re-proving invariants.',
    color: 'var(--aorg-amber)'
  },
  {
    id: 4,
    short: '5. Execute',
    title: 'Run jailed agents, deterministic actors, and live viz',
    command: 'dotnet run / python app.py  |  aorg viz org.aorg --port 5180',
    artifact: 'Two-phase outbox effects, hash-pinned human approvals, live SSE topology',
    summary:
      'Inbound events enter deterministic actors (OrgStepKernel), wake capability-jailed agents and System-1 judges, pause on hash-pinned human role gates, and flush idempotent post-commit side effects.',
    color: 'var(--vp-c-brand-1)'
  }
]

const activeStage = ref(0)
const isPlaying = ref(true)
let timer: ReturnType<typeof setInterval> | null = null

function startAutoTour() {
  stopAutoTour()
  timer = setInterval(() => {
    if (isPlaying.value) {
      activeStage.value = (activeStage.value + 1) % stages.length
    }
  }, 3600)
}

function stopAutoTour() {
  if (timer) {
    clearInterval(timer)
    timer = null
  }
}

function selectStage(idx: number) {
  activeStage.value = idx
  isPlaying.value = false
}

function togglePlay() {
  isPlaying.value = !isPlaying.value
}

onMounted(startAutoTour)
onBeforeUnmount(stopAutoTour)
</script>

<template>
  <div class="aorg-flow-shell">
    <div class="aorg-flow-toolbar">
      <div class="aorg-flow-pills" role="tablist" aria-label="Workflow stages">
        <button
          v-for="s in stages"
          :key="s.id"
          type="button"
          class="aorg-flow-pill"
          :class="[`pill-${s.id}`, { active: activeStage === s.id }]"
          @click="selectStage(s.id)"
        >
          {{ s.short }}
        </button>
      </div>
      <button type="button" class="aorg-flow-play" @click="togglePlay">
        {{ isPlaying ? 'Pause tour' : 'Play tour' }}
      </button>
    </div>

    <div class="aorg-flow-canvas">
      <svg viewBox="0 0 1080 500" width="100%" role="img" aria-label="End-to-end auto-org workflow diagram">
        <defs>
          <linearGradient id="aorgGradCyan" x1="0%" y1="0%" x2="100%" y2="0%">
            <stop offset="0%" stop-color="var(--vp-c-brand-1)" />
            <stop offset="100%" stop-color="var(--vp-c-accent-indigo)" />
          </linearGradient>
          <linearGradient id="aorgGradGreen" x1="0%" y1="0%" x2="100%" y2="0%">
            <stop offset="0%" stop-color="var(--vp-c-accent-emerald)" />
            <stop offset="100%" stop-color="var(--vp-c-brand-1)" />
          </linearGradient>
          <filter id="aorgGlow" x="-30%" y="-30%" width="160%" height="160%">
            <feGaussianBlur stdDeviation="3.5" result="blur" />
            <feMerge>
              <feMergeNode in="blur" />
              <feMergeNode in="SourceGraphic" />
            </feMerge>
          </filter>
          <marker id="arrCyan" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
            <path d="M 0 1 L 10 5 L 0 9 z" fill="var(--vp-c-brand-1)" />
          </marker>
          <marker id="arrPurple" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
            <path d="M 0 1 L 10 5 L 0 9 z" fill="var(--vp-c-accent-purple)" />
          </marker>
          <marker id="arrGreen" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
            <path d="M 0 1 L 10 5 L 0 9 z" fill="var(--vp-c-accent-emerald)" />
          </marker>
          <marker id="arrAmber" viewBox="0 0 10 10" refX="8" refY="5" markerWidth="6" markerHeight="6" orient="auto-start-reverse">
            <path d="M 0 1 L 10 5 L 0 9 z" fill="var(--aorg-amber)" />
          </marker>
        </defs>

        <!-- Section band: Build & Verify Pipeline -->
        <rect x="16" y="14" width="1048" height="148" rx="14" class="band" />
        <text x="34" y="37" class="band-label">BUILD, VERIFY, AND BIND PIPELINE (OFFLINE)</text>

        <!-- Pipeline connecting paths -->
        <path id="p12" d="M 206 96 L 236 96" class="wire" :class="{ lit: activeStage >= 1 }" marker-end="url(#arrPurple)" />
        <path id="p23" d="M 412 96 L 442 96" class="wire" :class="{ lit: activeStage >= 2 }" marker-end="url(#arrGreen)" />
        <path id="p34" d="M 618 96 L 648 96" class="wire" :class="{ lit: activeStage >= 3 }" marker-end="url(#arrAmber)" />
        <path id="p45" d="M 824 96 L 854 96" class="wire" :class="{ lit: activeStage >= 4 }" marker-end="url(#arrCyan)" />

        <!-- Animated packets along top pipeline -->
        <circle r="4.5" fill="var(--vp-c-brand-1)" filter="url(#aorgGlow)">
          <animateMotion dur="1.8s" repeatCount="indefinite" path="M 206 96 L 236 96" />
        </circle>
        <circle r="4.5" fill="var(--vp-c-accent-purple)" filter="url(#aorgGlow)" opacity="0">
          <set attributeName="opacity" to="1" begin="0.4s" />
          <animateMotion dur="1.8s" begin="0.4s" repeatCount="indefinite" path="M 412 96 L 442 96" />
        </circle>
        <circle r="4.5" fill="var(--vp-c-accent-emerald)" filter="url(#aorgGlow)" opacity="0">
          <set attributeName="opacity" to="1" begin="0.8s" />
          <animateMotion dur="1.8s" begin="0.8s" repeatCount="indefinite" path="M 618 96 L 648 96" />
        </circle>
        <circle r="4.5" fill="var(--aorg-amber)" filter="url(#aorgGlow)" opacity="0">
          <set attributeName="opacity" to="1" begin="1.2s" />
          <animateMotion dur="1.8s" begin="1.2s" repeatCount="indefinite" path="M 824 96 L 854 96" />
        </circle>

        <!-- Top Stage 1: Author -->
        <g class="stage-node" :class="{ active: activeStage === 0 }" @click="selectStage(0)">
          <rect x="30" y="54" width="176" height="84" rx="11" class="node-box cyan" />
          <text x="46" y="77" class="node-step cyan-txt">1. AUTHOR</text>
          <text x="46" y="98" class="node-title">org.aorg + libs</text>
          <text x="46" y="116" class="node-sub">actors, agents, roles</text>
          <text x="46" y="130" class="node-sub">aorg.lock remote skills</text>
        </g>

        <!-- Top Stage 2: Verify -->
        <g class="stage-node" :class="{ active: activeStage === 1 }" @click="selectStage(1)">
          <rect x="236" y="54" width="176" height="84" rx="11" class="node-box purple" />
          <text x="252" y="77" class="node-step purple-txt">2. VERIFY</text>
          <text x="252" y="98" class="node-title">Formal proofs</text>
          <text x="252" y="116" class="node-sub">Static taint + Z3 SMT</text>
          <text x="252" y="130" class="node-sub">BFS + TLA+ TLC</text>
        </g>

        <!-- Top Stage 3: Seal -->
        <g class="stage-node" :class="{ active: activeStage === 2 }" @click="selectStage(2)">
          <rect x="442" y="54" width="176" height="84" rx="11" class="node-box green" />
          <text x="458" y="77" class="node-step green-txt">3. SEAL</text>
          <text x="458" y="98" class="node-title">OrgBundle IR</text>
          <text x="458" y="116" class="node-sub">contract + law SHA-256</text>
          <text x="458" y="130" class="node-sub">Plane 2 C# / Py DTOs</text>
        </g>

        <!-- Top Stage 4: Bind -->
        <g class="stage-node" :class="{ active: activeStage === 3 }" @click="selectStage(3)">
          <rect x="648" y="54" width="176" height="84" rx="11" class="node-box amber" />
          <text x="664" y="77" class="node-step amber-txt">4. BIND</text>
          <text x="664" y="98" class="node-title">aorg.&lt;env&gt;.toml</text>
          <text x="664" y="116" class="node-sub">Foundry / Copilot / Deep</text>
          <text x="664" y="130" class="node-sub">MCP / CLI + compaction</text>
        </g>

        <!-- Top Stage 5: Execute -->
        <g class="stage-node" :class="{ active: activeStage === 4 }" @click="selectStage(4)">
          <rect x="854" y="54" width="194" height="84" rx="11" class="node-box cyan" />
          <text x="870" y="77" class="node-step cyan-txt">5. EXECUTE</text>
          <text x="870" y="98" class="node-title">Runtime + aorg viz</text>
          <text x="870" y="116" class="node-sub">.NET 10 MAF / Orleans</text>
          <text x="870" y="130" class="node-sub">Python 3.12 LangGraph</text>
        </g>

        <!-- Handoff wires down from Seal & Bind into Runtime Execution -->
        <path d="M 530 138 C 530 176, 446 174, 446 218" class="wire-down" :class="{ lit: activeStage >= 2 }" marker-end="url(#arrGreen)" />
        <path d="M 736 138 C 736 176, 645 174, 645 218" class="wire-down" :class="{ lit: activeStage >= 3 }" marker-end="url(#arrAmber)" />
        <circle r="4" fill="var(--vp-c-accent-emerald)" filter="url(#aorgGlow)">
          <animateMotion dur="2.6s" repeatCount="indefinite" path="M 530 138 C 530 176, 446 174, 446 218" />
        </circle>
        <circle r="4" fill="var(--aorg-amber)" filter="url(#aorgGlow)" opacity="0">
          <set attributeName="opacity" to="1" begin="0.7s" />
          <animateMotion dur="2.6s" begin="0.7s" repeatCount="indefinite" path="M 736 138 C 736 176, 645 174, 645 218" />
        </circle>

        <!-- Section band: Live Execution Loop -->
        <rect x="16" y="184" width="1048" height="302" rx="14" class="band runtime-band" :class="{ lit: activeStage === 4 }" />
        <text x="34" y="206" class="band-label">LIVE EXECUTION LOOP (MAF .NET 10 OR LANGGRAPH PYTHON 3.12)</text>

        <!-- Runtime Node A: World & Ingress -->
        <g class="rt-node">
          <rect x="34" y="248" width="166" height="92" rx="10" class="node-box slate" />
          <text x="48" y="270" class="node-step cyan-txt">WORLD / INGRESS</text>
          <text x="48" y="291" class="node-title">External Events</text>
          <text x="48" y="309" class="node-sub">HTTP, Webhooks, CLI</text>
          <text x="48" y="324" class="node-sub">GitHub Issues, Chat</text>
        </g>

        <!-- Runtime Node B: Deterministic Actors (OrgStepKernel) -->
        <g class="rt-node">
          <rect x="248" y="220" width="230" height="146" rx="10" class="node-box green" />
          <text x="264" y="243" class="node-step green-txt">PLANE 1 · SANS-I/O KERNEL</text>
          <text x="264" y="264" class="node-title">Deterministic Actors</text>
          <text x="264" y="284" class="node-sub">System-1 neural judges</text>
          <text x="264" y="300" class="node-sub">Decision tables + tunable bounds</text>
          <text x="264" y="316" class="node-sub">stash_until + envelope dedup</text>
          <text x="264" y="332" class="node-sub">Two-phase post-commit Outbox</text>
          <text x="264" y="350" class="node-badge-txt">ENFORCES PROVED INVARIANTS</text>
        </g>

        <!-- Runtime Node C: Capability-Jailed AI Agents -->
        <g class="rt-node">
          <rect x="528" y="220" width="234" height="118" rx="10" class="node-box purple" />
          <text x="544" y="243" class="node-step purple-txt">JAILED AI AGENTS</text>
          <text x="544" y="264" class="node-title">Multi-Harness LLMs</text>
          <text x="544" y="284" class="node-sub">Foundry · Copilot SDK · Deep Agents</text>
          <text x="544" y="300" class="node-sub">Hard max_turns + max_tokens caps</text>
          <text x="544" y="316" class="node-sub">Pinned SKILL.md + typed emit_*</text>
        </g>

        <!-- Runtime Node D: Memory & Thread Compaction -->
        <g class="rt-node">
          <rect x="528" y="360" width="234" height="92" rx="10" class="node-box cyan" />
          <text x="544" y="382" class="node-step cyan-txt">SCOPED MEMORY &amp; THREADS</text>
          <text x="544" y="402" class="node-title">Compartmentalized State</text>
          <text x="544" y="420" class="node-sub">private_memory · group</text>
          <text x="544" y="436" class="node-sub">SHA-256 log · [threads.compaction]</text>
        </g>

        <!-- Runtime Node E: Human Roles -->
        <g class="rt-node">
          <rect x="816" y="220" width="230" height="104" rx="10" class="node-box amber" />
          <text x="832" y="243" class="node-step amber-txt">HUMAN GOVERNANCE</text>
          <text x="832" y="264" class="node-title">Hash-Pinned Roles</text>
          <text x="832" y="284" class="node-sub">Manager · TechLead · Producer</text>
          <text x="832" y="300" class="node-sub">Approve / Reject on exact hash</text>
          <text x="832" y="314" class="node-sub">SLA timeout -> reject or escalate</text>
        </g>

        <!-- Runtime Node F: Plane 3 Tools & Outbox -->
        <g class="rt-node">
          <rect x="816" y="346" width="230" height="106" rx="10" class="node-box green" />
          <text x="832" y="369" class="node-step green-txt">PLANE 3 · SIDE EFFECTS</text>
          <text x="832" y="390" class="node-title">Tools, MCP, CLI &amp; Outbox</text>
          <text x="832" y="410" class="node-sub">Native I*Tool · MCP · Safe CLI</text>
          <text x="832" y="426" class="node-sub">IdempotencyKey deduplication</text>
          <text x="832" y="440" class="node-sub">PRs, Stripe, Email, MP4 render</text>
        </g>

        <!-- Runtime wires + live animated packets -->
        <!-- World -> Actors -->
        <path d="M 200 294 L 248 294" class="rt-wire" marker-end="url(#arrCyan)" />
        <circle r="4.5" fill="var(--vp-c-brand-1)" filter="url(#aorgGlow)">
          <animateMotion dur="1.9s" repeatCount="indefinite" path="M 200 294 L 248 294" />
        </circle>

        <!-- Actors -> Agents (top) and Agents -> Actors (return) -->
        <path d="M 478 262 L 528 262" class="rt-wire" marker-end="url(#arrPurple)" />
        <path d="M 528 296 L 478 296" class="rt-wire dashed" marker-end="url(#arrGreen)" />
        <circle r="4.2" fill="var(--vp-c-accent-purple)" filter="url(#aorgGlow)">
          <animateMotion dur="2.1s" repeatCount="indefinite" path="M 478 262 L 528 262" />
        </circle>
        <circle r="4.2" fill="var(--vp-c-accent-emerald)" filter="url(#aorgGlow)" opacity="0">
          <set attributeName="opacity" to="1" begin="1.05s" />
          <animateMotion dur="2.1s" begin="1.05s" repeatCount="indefinite" path="M 528 296 L 478 296" />
        </circle>

        <!-- Agents <-> Memory -->
        <path d="M 645 338 L 645 360" class="rt-wire" marker-end="url(#arrCyan)" />
        <circle r="3.8" fill="var(--vp-c-brand-1)" filter="url(#aorgGlow)">
          <animateMotion dur="1.7s" repeatCount="indefinite" path="M 645 338 L 645 360" />
        </circle>

        <!-- Actors -> Human Role (curved above agents or clean route) -->
        <path d="M 762 256 L 816 256" class="rt-wire" marker-end="url(#arrAmber)" />
        <circle r="4.2" fill="var(--aorg-amber)" filter="url(#aorgGlow)">
          <animateMotion dur="2.3s" repeatCount="indefinite" path="M 762 256 L 816 256" />
        </circle>

        <!-- Actors -> Plane 3 Outbox -->
        <path d="M 363 366 C 363 458, 510 472, 790 472 C 804 472, 810 454, 816 426" class="rt-wire" marker-end="url(#arrGreen)" />
        <circle r="4.5" fill="var(--vp-c-accent-emerald)" filter="url(#aorgGlow)">
          <animateMotion dur="3.4s" repeatCount="indefinite" path="M 363 366 C 363 458, 510 472, 790 472 C 804 472, 810 454, 816 426" />
        </circle>

        <!-- Agents -> Safe Tools (MCP/CLI) -->
        <path d="M 762 310 C 788 310, 788 378, 816 378" class="rt-wire dashed" marker-end="url(#arrPurple)" />
        <circle r="3.8" fill="var(--vp-c-accent-purple)" filter="url(#aorgGlow)" opacity="0">
          <set attributeName="opacity" to="1" begin="0.5s" />
          <animateMotion dur="2.5s" begin="0.5s" repeatCount="indefinite" path="M 762 310 C 788 310, 788 378, 816 378" />
        </circle>

        <!-- Legend note on bottom left -->
        <text x="34" y="420" class="legend-title">Security boundary</text>
        <text x="34" y="438" class="legend-sub">Agents never call denied</text>
        <text x="34" y="453" class="legend-sub">irreversible tools.</text>
      </svg>
    </div>

    <div class="aorg-flow-detail" :style="{ borderLeftColor: stages[activeStage].color }">
      <div class="aorg-flow-detail-top">
        <strong>{{ stages[activeStage].title }}</strong>
        <span class="aorg-flow-artifact">{{ stages[activeStage].artifact }}</span>
      </div>
      <p class="aorg-flow-summary">{{ stages[activeStage].summary }}</p>
      <code class="aorg-flow-cmd">{{ stages[activeStage].command }}</code>
    </div>
  </div>
</template>

<style scoped>
.aorg-flow-shell {
  margin: 20px 0 8px;
  border: 1px solid var(--vp-c-divider);
  border-radius: 14px;
  background: var(--vp-c-bg-soft);
  padding: 16px;
  display: flex;
  flex-direction: column;
  gap: 14px;
}

.aorg-flow-toolbar {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 10px;
}

.aorg-flow-pills {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
}

.aorg-flow-pill,
.aorg-flow-play {
  font-size: 12.5px;
  font-weight: 600;
  padding: 6px 12px;
  border-radius: 999px;
  border: 1px solid var(--vp-c-divider);
  background: var(--vp-c-bg);
  color: var(--vp-c-text-2);
  cursor: pointer;
  transition: border-color 0.2s, color 0.2s, background 0.2s;
}

.aorg-flow-pill:hover,
.aorg-flow-play:hover {
  border-color: var(--vp-c-brand-1);
  color: var(--vp-c-text-1);
}

.aorg-flow-pill.active {
  background: rgba(var(--aorg-highlight-rgb), 0.1);
}
.aorg-flow-pill.pill-0.active,
.aorg-flow-pill.pill-4.active {
  border-color: var(--vp-c-brand-1);
  color: var(--vp-c-brand-1);
}
.aorg-flow-pill.pill-1.active {
  border-color: var(--vp-c-accent-purple);
  color: var(--vp-c-accent-purple);
}
.aorg-flow-pill.pill-2.active {
  border-color: var(--vp-c-accent-emerald);
  color: var(--vp-c-accent-emerald);
}
.aorg-flow-pill.pill-3.active {
  border-color: var(--aorg-amber);
  color: var(--aorg-amber);
}

.aorg-flow-canvas {
  width: 100%;
  overflow-x: auto;
  border-radius: 10px;
  background: var(--vp-c-bg);
  border: 1px solid var(--vp-c-border);
  padding: 6px;
}

.aorg-flow-canvas svg {
  display: block;
  min-width: 720px;
  height: auto;
}

.band {
  fill: var(--vp-c-bg-soft);
  stroke: var(--vp-c-border);
  stroke-width: 1.2;
}

.runtime-band.lit {
  stroke: rgba(var(--aorg-highlight-rgb), 0.55);
}

.band-label {
  font-size: 11px;
  font-weight: 700;
  letter-spacing: 0.08em;
  fill: var(--vp-c-text-2);
  font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
}

.stage-node {
  cursor: pointer;
}

.node-box {
  fill: var(--vp-c-bg);
  stroke-width: 1.6;
  transition: fill 0.25s, stroke-width 0.25s, filter 0.25s;
}

.node-box.cyan { stroke: rgba(var(--aorg-highlight-rgb), 0.55); }
.node-box.purple { stroke: rgba(167, 139, 250, 0.55); }
.node-box.green { stroke: rgba(52, 211, 153, 0.55); }
.node-box.amber { stroke: rgba(251, 191, 36, 0.55); }
.node-box.slate { stroke: rgba(148, 163, 184, 0.45); }

.stage-node.active .node-box {
  fill: var(--vp-c-brand-soft);
  stroke-width: 2.6;
  filter: url(#aorgGlow);
}

.node-step {
  font-size: 10.5px;
  font-weight: 700;
  letter-spacing: 0.07em;
  font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
}
.cyan-txt { fill: var(--vp-c-brand-1); }
.purple-txt { fill: var(--vp-c-accent-purple); }
.green-txt { fill: var(--vp-c-accent-emerald); }
.amber-txt { fill: var(--aorg-amber); }

.node-title {
  font-size: 14px;
  font-weight: 700;
  fill: var(--vp-c-text-1);
  font-family: -apple-system, BlinkMacSystemFont, "Inter", "Segoe UI", sans-serif;
}

.node-sub {
  font-size: 11.5px;
  fill: var(--vp-c-text-2);
  font-family: -apple-system, BlinkMacSystemFont, "Inter", "Segoe UI", sans-serif;
}

.node-badge-txt {
  font-size: 9.5px;
  font-weight: 700;
  letter-spacing: 0.06em;
  fill: var(--vp-c-accent-emerald);
  font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
}

.wire,
.wire-down,
.rt-wire {
  fill: none;
  stroke: #334155;
  stroke-width: 2;
}

.wire.lit,
.wire-down.lit {
  stroke: #475569;
}

.rt-wire {
  stroke: #3b4f6e;
}

.rt-wire.dashed {
  stroke-dasharray: 5 4;
}

.legend-title {
  font-size: 11px;
  font-weight: 700;
  fill: var(--vp-c-text-2);
  font-family: -apple-system, BlinkMacSystemFont, "Inter", "Segoe UI", sans-serif;
}

.legend-sub {
  font-size: 11px;
  fill: var(--vp-c-text-2);
  font-family: -apple-system, BlinkMacSystemFont, "Inter", "Segoe UI", sans-serif;
}

.aorg-flow-detail {
  border-left: 3px solid var(--vp-c-brand-1);
  background: var(--vp-c-bg);
  border-radius: 8px;
  padding: 12px 14px;
  display: flex;
  flex-direction: column;
  gap: 6px;
}

.aorg-flow-detail-top {
  display: flex;
  flex-wrap: wrap;
  align-items: center;
  justify-content: space-between;
  gap: 8px;
  font-size: 14px;
}

.aorg-flow-artifact {
  font-size: 11.5px;
  font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
  color: var(--vp-c-text-2);
  background: var(--vp-c-bg-soft);
  border: 1px solid var(--vp-c-divider);
  padding: 2px 8px;
  border-radius: 6px;
}

.aorg-flow-summary {
  margin: 0;
  font-size: 13.5px;
  line-height: 1.55;
  color: var(--vp-c-text-2);
}

.aorg-flow-cmd {
  font-size: 12px;
  color: var(--vp-c-brand-1);
  background: var(--vp-c-bg-soft);
  padding: 6px 10px;
  border-radius: 6px;
  overflow-x: auto;
  display: block;
}
</style>
