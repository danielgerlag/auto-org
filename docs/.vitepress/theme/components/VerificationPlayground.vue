<script setup lang="ts">
import { computed, nextTick, onMounted, ref, watch } from 'vue'

interface Guard { kind: string; expression: string; passed: boolean; bindings: Record<string, string>; line: number | null }
interface Change { path: string; before: string | null; after: string | null; kind: string }
interface Step { principal: string; action: string; line: number | null; guards: Guard[]; changes: Change[] }
interface Replay { verdict: string; exitCode: number; output: string }
interface VerifyResult {
  exitCode: number
  output: string
  passed: boolean
  states?: number
  transitions?: number
  violatedProperty: string | null
  domains: Record<string, string[]>
  steps: Step[]
  runtimeReplay?: Replay
}
interface RequestResult { outcome: string; probe: string; steps: Step[]; runtimeReplay?: Replay }
interface Variant {
  id: string
  label: string
  description: string
  source: string
  changedLines: number[]
  verify: VerifyResult
  requests: Record<string, RequestResult>
}
interface Scenario {
  title: string
  requestHeading: string
  spec: string
  verify: string
  actor: string
  agent: string
  guarantee: string
  guaranteeSummary: string
  requests: { id: string; label: string; message: string; agentNote: string }[]
  outcomes: { id: string; label: string; kind: 'held' | 'executed' }[]
}
interface Trace {
  generatedBy: string
  fixture: string
  specPath: string
  scenario: Scenario
  guarantee: { name: string; line: number; text: string }
  variants: Variant[]
}

const props = defineProps<{ trace: Trace; sourceBase?: string }>()

const uid = `pg-${props.trace.scenario.spec.replace(/\W+/g, '-')}`
const scenario = computed(() => props.trace.scenario)
const original = computed(() => props.trace.variants[0])
const requestId = ref(props.trace.scenario.requests[0].id)
const variantId = ref(original.value.id)
const sent = ref(false)
const verified = ref(false)
const sawFailure = ref(false)
const repaired = ref(false)
const codeBox = ref<HTMLElement | null>(null)

const variant = computed(() => props.trace.variants.find((v) => v.id === variantId.value) ?? original.value)
const request = computed(() => scenario.value.requests.find((r) => r.id === requestId.value)!)
const requestResult = computed(() => variant.value.requests[requestId.value])
const outcome = computed(() => scenario.value.outcomes.find((o) => o.id === requestResult.value.outcome)!)
const changedOutcome = computed(() => requestResult.value.outcome !== original.value.requests[requestId.value].outcome)
const result = computed(() => variant.value.verify)
const isOriginal = computed(() => variant.value.id === original.value.id)

const agentStep = (steps: Step[]) => steps.find((s) => s.principal.startsWith('Agent:'))
const proposal = computed(() => describeProposal(agentStep(requestResult.value.steps)?.action ?? ''))

// The instruction the counterexample passed through: the deciding branch, or else the edited
// line inside the violating handler.
const risky = computed(() => {
  const steps = result.value.steps.filter(isActorStep)
  const guards = steps.flatMap((s) => s.guards)
  const guard = guards.find((g) => g.kind !== 'require') ?? null
  const handlerLine = steps[steps.length - 1]?.line ?? 0
  const line = guard?.line ?? variant.value.changedLines.find((l) => l >= handlerLine) ?? guards[guards.length - 1]?.line
  return line ? { line, guard, text: sourceLines.value[line - 1]?.trim() ?? '' } : null
})
const riskyGuard = computed(() => risky.value?.guard)
const riskyLines = computed(() => {
  const line = verified.value && !result.value.passed ? risky.value?.line : null
  return new Set<number>(line ? [line] : [])
})
const sourceLines = computed(() => variant.value.source.replace(/\n$/, '').split('\n'))
const guaranteeStart = computed(() => sourceLines.value.findIndex((line) => line.trim() === props.trace.guarantee.text.split('\n', 1)[0]))
const anchorLine = computed(() => sourceLines.value.findIndex((l) => l.startsWith(`actor ${scenario.value.actor}`)) + 1)

const scope = computed(() => {
  const lines = result.value.output.split('\n')
  return {
    assumptions: lines.filter((l) => l.includes('[ASSUME]')).map((l) => l.replace(/^\s*\[ASSUME\]\s*/, '')),
    limits: lines.filter((l) => l.includes('[WARN] Bound:')).map((l) => l.replace(/^\s*\[WARN\] Bound:\s*/, '')),
    domains: Object.entries(result.value.domains)
  }
})

const stage = computed(() => (repaired.value ? 4 : verified.value && !result.value.passed ? 3 : !isOriginal.value ? 2 : sent.value ? 1 : 0))
const stages = ['Send a request', 'Break the rule', 'Run the verifier', 'Repair it']

function isActorStep(step: Step) {
  return !step.principal.startsWith('World:') && !step.principal.startsWith('Agent:')
}
function describeAction(action: string) {
  return action.replace(/^nondet\s+/, '')
}
function describeProposal(action: string) {
  const m = describeAction(action).match(/^emit\s+(.*?)\s*->\s*(\S+)$/)
  return m ? `sent ${m[1]} to ${m[2]}` : describeAction(action)
}
function principalKind(step: Step) {
  if (step.principal.startsWith('World:')) return { label: step.principal.slice(6), tag: 'input' }
  if (step.principal.startsWith('Agent:')) return { label: step.principal.slice(6), tag: 'AI agent' }
  return { label: step.principal, tag: 'actor' }
}
function plural(n: number | undefined, word: string) {
  return `${(n ?? 0).toLocaleString('en-US')} ${word}${n === 1 ? '' : 's'}`
}

function chooseRequest(id: string) {
  requestId.value = id
  sent.value = false
}
function chooseVariant(id: string) {
  if (id === variantId.value) return
  variantId.value = id
  sent.value = false
  verified.value = false
  repaired.value = false
}
function send() {
  sent.value = true
}
function runVerifier() {
  verified.value = true
  if (!result.value.passed) sawFailure.value = true
  else if (sawFailure.value && isOriginal.value) repaired.value = true
}
function repair() {
  variantId.value = original.value.id
  sent.value = false
  verified.value = true
  repaired.value = true
}
function reset() {
  variantId.value = original.value.id
  requestId.value = scenario.value.requests[0].id
  sent.value = verified.value = sawFailure.value = repaired.value = false
}

async function scrollCode() {
  await nextTick()
  const box = codeBox.value
  const target = box?.querySelector<HTMLElement>('.risky') ?? box?.querySelector<HTMLElement>('.edited') ?? box?.querySelector<HTMLElement>('.anchor')
  if (box && target) box.scrollTop = Math.max(0, target.offsetTop - box.clientHeight / 3)
}
watch([variantId, verified], scrollCode, { flush: 'post' })
onMounted(scrollCode)

const specUrl = computed(() => (props.sourceBase ? `${props.sourceBase.replace(/\/$/, '')}/${props.trace.specPath}` : undefined))
</script>

<template>
  <section class="pg" :aria-labelledby="`${uid}-title`">
    <header class="pg-head">
      <h3 :id="`${uid}-title`" class="pg-sr">Interactive verification playground: {{ scenario.title }}</h3>
      <ol class="pg-stages" aria-label="Progress">
        <li v-for="(label, i) in stages" :key="label" :class="{ done: stage > i, current: stage === i }"
            :aria-current="stage === i ? 'step' : undefined">
          <span class="pg-stage-num" aria-hidden="true">{{ stage > i ? '✓' : i + 1 }}</span>{{ label }}
        </li>
      </ol>
      <button type="button" class="pg-link" @click="reset">Start over</button>
    </header>

    <div class="pg-grid">
      <!-- The spec -->
      <div class="pg-code-panel">
        <div class="pg-panel-title">
          <span><code>{{ scenario.spec }}</code><span v-if="!isOriginal" class="pg-pill warn">edited</span></span>
          <a v-if="specUrl" :href="specUrl" target="_blank" rel="noopener">View on GitHub ↗</a>
        </div>
        <div ref="codeBox" class="pg-code" tabindex="0" :aria-label="`${scenario.spec} source`">
          <pre><code><span v-for="(text, i) in sourceLines" :key="i" class="pg-line"
            :class="{ edited: variant.changedLines.includes(i + 1), risky: riskyLines.has(i + 1),
                      anchor: i + 1 === anchorLine, comment: text.trimStart().startsWith('//'),
                      guarantee: i >= guaranteeStart && i < guaranteeStart + trace.guarantee.text.split('\n').length }"
          ><span class="pg-ln" aria-hidden="true">{{ i + 1 }}</span>{{ text || ' ' }}
</span></code></pre>
        </div>
        <p class="pg-legend">
          <span class="key guarantee"></span> guarantee
          <span class="key edited"></span> your edit
          <span class="key risky"></span> instruction the counterexample went through
        </p>
      </div>

      <div class="pg-steps">
        <!-- 1. Request -->
        <fieldset class="pg-card">
          <legend><span class="pg-num">1</span> {{ scenario.requestHeading }}</legend>
          <div class="pg-chips" role="group" :aria-label="scenario.requestHeading">
            <button v-for="r in scenario.requests" :key="r.id" type="button"
                    :aria-pressed="r.id === requestId" :class="{ active: r.id === requestId }"
                    @click="chooseRequest(r.id)">{{ r.label }}</button>
          </div>
          <p class="pg-bubble input">“{{ request.message }}”</p>
          <p class="pg-bubble agent">
            <strong>{{ scenario.agent }}</strong> <span class="pg-pill">AI agent · can be wrong</span><br>
            {{ request.agentNote }}
          </p>
          <button type="button" class="pg-btn" @click="send">Send it to {{ scenario.agent }}</button>
          <div aria-live="polite">
            <div v-if="sent" class="pg-result" :class="changedOutcome ? 'executed' : 'held'">
              <p class="pg-result-title">
                <span aria-hidden="true">{{ outcome.kind === 'held' ? '⏸' : '💸' }}</span>
                {{ outcome.label }}
              </p>
              <p class="pg-small">
                {{ scenario.agent }} {{ proposal }}.
                <code>{{ scenario.actor }}</code> runs the <strong>{{ isOriginal ? 'original' : 'edited' }}</strong> rule.
              </p>
              <p v-if="changedOutcome" class="pg-small">
                This path bypasses the original approval gate. The unchanged guarantee still prevents the turn from committing.
              </p>
              <p v-if="requestResult.runtimeReplay" class="pg-small muted">
                Recorded route check: <strong>{{ requestResult.runtimeReplay.verdict }}</strong> with a scripted proposal.
              </p>
            </div>
          </div>
        </fieldset>

        <!-- 2. Edit -->
        <fieldset class="pg-card">
          <legend><span class="pg-num">2</span> Change the rule, keep the guarantee</legend>
          <div class="pg-options" role="group" aria-label="Rule version">
            <button v-for="v in trace.variants" :key="v.id" type="button"
                    :aria-pressed="v.id === variantId" :class="{ active: v.id === variantId }"
                    @click="chooseVariant(v.id)">
              <strong>{{ v.label }}</strong>
              <span v-if="v.description">{{ v.description }}</span>
              <span v-else>The rule as shipped.</span>
            </button>
          </div>
          <div class="pg-guarantee">
            <span class="pg-pill ok">guarantee · unchanged</span>
            <p>{{ scenario.guaranteeSummary }}</p>
            <pre><code>{{ trace.guarantee.text }}</code></pre>
          </div>
        </fieldset>

        <!-- 3. Verify -->
        <fieldset class="pg-card">
          <legend><span class="pg-num">3</span> Check it before anything runs</legend>
          <button type="button" class="pg-btn" @click="runVerifier">
            Show <code>aorg verify {{ scenario.spec }}</code> result
          </button>
          <div aria-live="polite">
            <div v-if="verified && result.passed" class="pg-result held">
              <p class="pg-result-title"><span aria-hidden="true">✓</span>
                {{ repaired ? 'Guarantee restored' : 'Guarantee holds' }}: <code>{{ trace.guarantee.name }}</code></p>
              <p class="pg-small">
                Checked every reachable state within the bounds below
                ({{ plural(result.states, 'state') }}, {{ plural(result.transitions, 'transition') }}),
                treating {{ scenario.agent }} as an adversary that may send any value listed.
              </p>
            </div>
            <div v-else-if="verified" class="pg-result executed">
              <p class="pg-result-title"><span aria-hidden="true">✗</span>
                Counterexample: <code>{{ result.violatedProperty }}</code> is violated</p>
              <p class="pg-small">
                Found after exploring {{ plural(result.states, 'state') }}. The verifier picked every input
                itself, including what {{ scenario.agent }} says; no prompt or real model was involved.
              </p>
              <ol class="pg-trace">
                <li v-for="(s, i) in result.steps" :key="i">
                  <span class="pg-who"><span class="pg-pill" :class="{ warn: principalKind(s).tag === 'AI agent' }">{{ principalKind(s).tag }}</span>
                    {{ principalKind(s).label }}</span>
                  <code class="pg-action">{{ describeAction(s.action) }}</code>
                  <ul v-if="s.guards.length || s.changes.length" class="pg-detail">
                    <li v-for="(g, j) in s.guards" :key="'g' + j" :class="{ risky: g === riskyGuard }">
                      line {{ g.line }}: <code>{{ g.kind }} {{ g.expression }}</code>
                      → {{ g.passed ? 'true' : 'false' }}
                      <span class="muted">({{ Object.entries(g.bindings).map(([k, v]) => `${k}=${v}`).join(', ') }})</span>
                    </li>
                    <li v-for="(c, j) in s.changes" :key="'c' + j">
                      <code>{{ c.path }}</code>: {{ c.before }} → <strong>{{ c.after }}</strong>
                    </li>
                  </ul>
                </li>
              </ol>
              <p v-if="risky" class="pg-risky">
                <span class="pg-pill bad">risky instruction</span> line {{ risky.line }}:
                <code>{{ risky.text }}</code>
                <span class="muted">— the counterexample went through {{ risky.guard ? 'this branch' : 'this line' }}.</span>
              </p>
              <p v-if="result.runtimeReplay" class="pg-small muted">
                <code>aorg replay</code> of this counterexample on the real runtime:
                <strong>{{ result.runtimeReplay.verdict }}</strong>.
                The runtime detected the violation and rolled back the turn before dispatching the tool.
              </p>
              <button type="button" class="pg-btn" @click="repair">Repair: restore the original rule</button>
            </div>
          </div>
          <details v-if="verified && result.passed" class="pg-scope" open>
            <summary>What this check covers</summary>
            <p class="pg-small">Every order and combination of these message values was explored. Whatever its input says, {{ scenario.agent }} may send any value listed for its messages.</p>
            <ul>
              <li v-for="[name, values] in scope.domains" :key="name"><code>{{ name }}</code> ∈ {{ '{' }}{{ values.join(', ') }}{{ '}' }}</li>
              <li v-for="a in scope.assumptions" :key="a">Assumes {{ a }}</li>
              <li v-for="l in scope.limits" :key="l">Bound: {{ l }}</li>
              <li>It is bounded: exhaustive for these values and limits, not every possible input.
                <code>aorg prove</code> attempts an unbounded proof with an SMT solver.</li>
            </ul>
          </details>
          <details v-if="verified" class="pg-raw">
            <summary>Full <code>aorg verify</code> output</summary>
            <pre><code>{{ result.output }}</code></pre>
          </details>
        </fieldset>
      </div>
    </div>

    <p class="pg-foot">
      The request examples show reachable routes using recorded probes. The verification results come from
      <code>aorg verify</code> and <code>aorg replay</code>, checked in CI (<code>{{ trace.generatedBy }}</code>). Run it yourself:
      <code>aorg verify {{ trace.specPath }}</code>
    </p>
  </section>
</template>

<style scoped>
.pg { display: flex; flex-direction: column; gap: 16px; margin-top: 8px; }
.pg-sr { position: absolute; width: 1px; height: 1px; overflow: hidden; clip: rect(0 0 0 0); white-space: nowrap; }
.pg-head { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: 8px; }
.pg-stages { display: flex; flex-wrap: wrap; gap: 6px; margin: 0 !important; padding: 0 !important; list-style: none; }
.pg-stages li { display: inline-flex; align-items: center; gap: 6px; margin: 0 !important; padding: 4px 10px; border: 1px solid var(--vp-c-divider); border-radius: 999px; font-size: 13px; color: var(--vp-c-text-2); }
.pg-stages li.current { border-color: var(--vp-c-brand-1); color: var(--vp-c-brand-1); }
.pg-stages li.done { color: var(--vp-c-green-1); border-color: var(--vp-c-green-soft); }
.pg-stage-num { display: inline-grid; place-items: center; width: 18px; height: 18px; border-radius: 50%; background: var(--vp-c-default-soft); font-size: 11px; font-weight: 700; }
.pg-grid { display: grid; gap: 16px; grid-template-columns: 1fr; }
@media (min-width: 960px) { .pg-grid { grid-template-columns: minmax(0, 1.05fr) minmax(0, 1fr); align-items: start; } .pg-code-panel { position: sticky; top: calc(var(--vp-nav-height) + 16px); } }
.pg-code-panel, .pg-card { border: 1px solid var(--vp-c-divider); border-radius: 12px; background: var(--vp-c-bg); min-width: 0; }
.pg-panel-title { display: flex; justify-content: space-between; align-items: center; gap: 8px; padding: 8px 12px; border-bottom: 1px solid var(--vp-c-divider); font-size: 13px; }
.pg-code { max-height: 460px; overflow: auto; position: relative; }
.pg-code:focus-visible { outline: 2px solid var(--vp-c-brand-1); outline-offset: -2px; }
.pg-code pre { margin: 0; padding: 8px 0; font-size: 12.5px; line-height: 1.55; background: transparent; }
.pg-code code { background: none !important; padding: 0 !important; font-size: inherit; }
.pg-line { display: block; padding: 0 12px 0 0; white-space: pre; border-left: 3px solid transparent; }
.pg-ln { display: inline-block; width: 3.2em; padding-right: 1em; text-align: right; color: var(--vp-c-text-3); user-select: none; }
.pg-line.comment { color: var(--vp-c-text-3); font-style: italic; }
.pg-line.guarantee { background: var(--vp-c-green-soft); border-left-color: var(--vp-c-green-1); }
.pg-line.edited { background: var(--vp-c-yellow-soft); border-left-color: var(--vp-c-yellow-1); }
.pg-line.risky { background: var(--vp-c-red-soft); border-left-color: var(--vp-c-red-1); }
.pg-legend { display: flex; flex-wrap: wrap; align-items: center; gap: 6px 10px; margin: 0 !important; padding: 8px 12px; font-size: 12px; color: var(--vp-c-text-2); border-top: 1px solid var(--vp-c-divider); }
.key { display: inline-block; width: 12px; height: 12px; border-radius: 3px; vertical-align: middle; }
.key.guarantee { background: var(--vp-c-green-soft); border: 1px solid var(--vp-c-green-1); }
.key.edited { background: var(--vp-c-yellow-soft); border: 1px solid var(--vp-c-yellow-1); }
.key.risky { background: var(--vp-c-red-soft); border: 1px solid var(--vp-c-red-1); }
.pg-steps { display: flex; flex-direction: column; gap: 16px; min-width: 0; }
.pg-card { margin: 0; padding: 12px 16px 16px; display: flex; flex-direction: column; gap: 10px; }
.pg-card legend { padding: 0 6px; font-weight: 700; font-size: 15px; }
.pg-num { display: inline-grid; place-items: center; width: 22px; height: 22px; margin-right: 4px; border-radius: 50%; background: var(--vp-c-brand-soft); color: var(--vp-c-brand-1); font-size: 12px; }
.pg-chips, .pg-options { display: flex; flex-wrap: wrap; gap: 8px; }
.pg-options { flex-direction: column; }
.pg-chips button, .pg-options button { border: 1px solid var(--vp-c-divider); border-radius: 8px; padding: 6px 12px; font-size: 13px; text-align: left; color: var(--vp-c-text-1); background: var(--vp-c-bg-soft); transition: border-color .15s, background .15s; }
.pg-options button { display: flex; flex-direction: column; gap: 2px; padding: 8px 12px; }
.pg-options button span { color: var(--vp-c-text-2); font-size: 12.5px; }
.pg-chips button:hover, .pg-options button:hover { border-color: var(--vp-c-brand-2); }
.pg-chips button.active, .pg-options button.active { border-color: var(--vp-c-brand-1); background: var(--vp-c-brand-soft); }
.pg-bubble { margin: 0 !important; padding: 8px 12px; border-radius: 10px; font-size: 13.5px; line-height: 1.5; }
.pg-bubble.input { background: var(--vp-c-bg-soft); border: 1px solid var(--vp-c-divider); }
.pg-bubble.agent { background: var(--vp-c-yellow-soft); }
.pg-btn { align-self: flex-start; padding: 7px 14px; border-radius: 8px; background: var(--vp-c-brand-1); color: var(--vp-c-white); font-weight: 600; font-size: 14px; transition: background .15s; }
.pg-btn:hover { background: var(--vp-c-brand-2); }
.pg-btn code { background: rgba(255, 255, 255, .18) !important; color: inherit !important; }
.pg-btn:focus-visible, .pg-chips button:focus-visible, .pg-options button:focus-visible, .pg-link:focus-visible { outline: 2px solid var(--vp-c-brand-1); outline-offset: 2px; }
.pg-link { font-size: 13px; color: var(--vp-c-brand-1); text-decoration: underline; }
.pg-pill { display: inline-block; margin-left: 6px; padding: 1px 8px; border-radius: 999px; font-size: 11px; font-weight: 600; background: var(--vp-c-default-soft); color: var(--vp-c-text-2); vertical-align: middle; }
.pg-pill.warn { background: var(--vp-c-yellow-soft); color: var(--vp-c-yellow-1); }
.pg-pill.ok { margin-left: 0; background: var(--vp-c-green-soft); color: var(--vp-c-green-1); }
.pg-pill.bad { margin-left: 0; background: var(--vp-c-red-1); color: var(--vp-c-white); }
.pg-risky { margin: 8px 0 !important; padding: 8px 10px; border-radius: 8px; border-left: 3px solid var(--vp-c-red-1); background: var(--vp-c-bg); font-size: 13px; line-height: 1.6; }
.pg-result { padding: 10px 12px; border-radius: 10px; border: 1px solid; animation: pg-in .25s ease-out; }
.pg-result.held { border-color: var(--vp-c-green-1); background: var(--vp-c-green-soft); }
.pg-result.executed { border-color: var(--vp-c-red-1); background: var(--vp-c-red-soft); }
.pg-result-title { margin: 0 0 4px !important; font-weight: 700; font-size: 15px; }
.pg-small { margin: 4px 0 !important; font-size: 13px; line-height: 1.5; }
.muted { color: var(--vp-c-text-2); }
.pg-guarantee { padding: 8px 12px; border-radius: 10px; border: 1px dashed var(--vp-c-green-1); }
.pg-guarantee p { margin: 6px 0 !important; font-size: 13.5px; }
.pg-guarantee pre, .pg-raw pre { margin: 0; padding: 8px 10px; border-radius: 8px; background: var(--vp-code-block-bg); font-size: 12px; overflow-x: auto; }
.pg-guarantee pre code, .pg-raw pre code { background: none !important; padding: 0 !important; }
.pg-trace { margin: 8px 0 !important; padding-left: 20px !important; font-size: 13px; }
.pg-trace > li { margin: 6px 0 !important; }
.pg-who { font-weight: 600; }
.pg-who .pg-pill { margin: 0 4px 0 0; }
.pg-action { display: block; margin-top: 2px; white-space: normal; word-break: break-word; }
.pg-detail { margin: 4px 0 0 !important; padding-left: 16px !important; font-size: 12.5px; }
.pg-detail li { margin: 2px 0 !important; }
.pg-detail li.risky { color: var(--vp-c-red-1); font-weight: 600; }
.pg-scope, .pg-raw { font-size: 13px; }
.pg-scope summary, .pg-raw summary { cursor: pointer; font-weight: 600; }
.pg-scope ul { margin: 6px 0 0 !important; padding-left: 18px !important; }
.pg-scope li { margin: 3px 0 !important; word-break: break-word; }
.pg-raw pre { max-height: 320px; margin-top: 6px; }
.pg-foot { margin: 0 !important; font-size: 13px; color: var(--vp-c-text-2); }
@keyframes pg-in { from { opacity: 0; transform: translateY(4px); } to { opacity: 1; transform: none; } }
@media (prefers-reduced-motion: reduce) { .pg-result { animation: none; } .pg-chips button, .pg-options button, .pg-btn { transition: none; } }
@media (max-width: 639px) { .pg-card { padding: 10px 12px 12px; } .pg-code { max-height: 300px; } .pg-code pre { font-size: 12px; } .pg-ln { width: 2.6em; padding-right: .6em; } }
</style>
