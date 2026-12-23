<script setup lang="ts">
import { computed, nextTick, ref, watch } from 'vue'

interface Step {
  principal: string
  action: string
  line: number
  guards: { expression: string; passed: boolean; line: number }[]
  changes: { path: string; before: string | null; after: string }[]
}
interface Variant {
  id: string
  label: string
  description: string
  source: string
  lines: [string, string, string][][]
  changedLines: number[]
  requests: Record<string, { outcome: string; steps: Step[] }>
  verify: {
    passed: boolean
    states: number
    transitions: number
    steps: Step[]
    output: string
    runtimeReplay?: { verdict: string; output: string }
  }
}
interface Trace {
  scenario: {
    title: string
    spec: string
    agent: string
    guaranteeSummary: string
    requests: { id: string; label: string; message: string; agentNote: string }[]
    outcomes: { id: string; label: string }[]
  }
  specPath: string
  variants: Variant[]
}

const { trace, sourceBase } = defineProps<{ trace: Trace; sourceBase: string }>()
const { scenario, variants } = trace
const original = variants[0]
const stages = ['Request', 'Change', 'Verify', 'Repair']
const step = ref(0)
const request = ref(scenario.requests[0])
const edit = ref(variants[1])
const restored = ref(false)
const full = ref(false)
const heading = ref<HTMLElement>()
const codeBox = ref<HTMLElement>()
const variant = computed(() => step.value === 0 || restored.value ? original : edit.value)
const report = computed(() => variant.value.verify)
const title = computed(() => [
  'Choose a request',
  'Change the rule',
  'Inspect the counterexample',
  restored.value ? 'Guarantee restored' : 'Restore the approval gate'
][step.value])
const nextLabel = computed(() => [
  `Send to ${scenario.agent}`, 'Verify the edit', 'Review the fix',
  restored.value ? 'Try another request' : 'Restore and verify'
][step.value])

function outcome(v: Variant) {
  const id = v.requests[request.value.id].outcome
  return scenario.outcomes.find(o => o.id === id)!.label
}

const focusLine = computed(() => variant.value.changedLines[0] ??
  original.requests[request.value.id].steps.at(-1)!.guards.at(-1)!.line)
const excerpt = computed(() => {
  const lines = variant.value.source.split('\n')
  const start = lines.slice(0, focusLine.value).findLastIndex(s => /^\s*on /.test(s))
  const indent = lines[start]?.search(/\S/) ?? 0
  const end = lines.findIndex((s, i) => i > start && s.search(/\S/) === indent && s.trim() === '}')
  return { start: Math.max(0, start), end: end < 0 ? lines.length : end + 1 }
})
const visibleLines = computed(() => variant.value.lines
  .map((tokens, i) => ({ tokens, number: i + 1 }))
  .filter(({ number }) => full.value || (number > excerpt.value.start && number <= excerpt.value.end)))
const witness = computed(() => report.value.steps.find(s => s.principal === `Agent:${scenario.agent}`))

watch([full, focusLine, variant], async () => {
  await nextTick()
  const box = codeBox.value
  const active = box?.querySelector<HTMLElement>('.active-line')
  if (box && active) {
    box.scrollTop = Math.max(0, active.offsetTop - box.clientHeight / 3)
    box.scrollLeft = 0
  }
})

async function move(target: number) {
  restored.value = target === stages.length
  step.value = Math.min(target, stages.length - 1)
  full.value = false
  if (target === 0) edit.value = variants[1]
  await nextTick()
  heading.value?.focus({ preventScroll: true })
  heading.value?.scrollIntoView({ block: 'nearest' })
}

function reset() {
  request.value = scenario.requests[0]
  move(0)
}
</script>

<template>
  <section class="pg" :aria-label="scenario.title">
    <header>
      <ol aria-label="Progress">
        <li v-for="(label, i) in stages" :key="label" :class="{ done: i < step || restored }"
            :aria-current="step === i && !restored ? 'step' : undefined">
          <span>{{ i < step || restored ? '✓' : i + 1 }}</span>{{ label }}
        </li>
      </ol>
      <button type="button" class="link" @click="reset">Start over</button>
    </header>

    <div class="workspace">
      <div class="panel">
        <h3 ref="heading" tabindex="-1">{{ title }}</h3>
        <div v-if="step === 0" class="choices">
          <div class="requests">
            <button v-for="r in scenario.requests" :key="r.id" type="button" :aria-pressed="r.id === request.id"
                    @click="request = r">{{ r.label }}</button>
          </div>
          <p class="quote">“{{ request.message }}”</p>
          <p>{{ request.agentNote }}</p>
        </div>
        <div v-else-if="step === 1" class="choices">
          <p class="result">Original: {{ outcome(original) }}</p>
          <button v-for="v in variants.slice(1)" :key="v.id" type="button" :aria-pressed="edit.id === v.id"
                  @click="edit = v">
            <strong>{{ v.label }}</strong>
            <small>{{ v.description }}</small>
          </button>
          <p aria-live="polite">Edited: {{ outcome(edit) }}</p>
        </div>
        <div v-else-if="step === 2" class="choices">
          <p class="result failed">Violation on line {{ focusLine }} · {{ report.states.toLocaleString('en-US') }} states explored</p>
          <p>The verifier found a proposal that bypasses the gate, independently of your request:</p>
          <code v-if="witness">{{ witness.action.replace(/^nondet emit /, '') }}</code>
          <p>The runtime caught the violation and rolled back the turn before payment.</p>
          <details>
            <summary>Trace and replay · {{ report.steps.length }} steps</summary>
            <div v-for="s in report.steps" :key="s.line" class="turn">
              <strong>{{ s.principal }} · line {{ s.line }}</strong>
              <div>{{ s.action }}</div>
              <div v-for="g in s.guards" :key="g.line">{{ g.expression }} → {{ g.passed }}</div>
              <div v-for="c in s.changes" :key="c.path">{{ c.path }}: {{ c.before ?? '—' }} → {{ c.after }}</div>
            </div>
            <pre v-if="report.runtimeReplay">{{ report.runtimeReplay.output }}</pre>
          </details>
        </div>
        <div v-else-if="!restored" class="choices">
          <p>Undo “{{ edit.label }}” and check the original rule against the same guarantee.</p>
          <p class="quote">{{ scenario.guaranteeSummary }}</p>
          <p v-if="outcome(edit) !== outcome(original)">For your request: <strong>{{ outcome(edit) }}</strong> → <strong>{{ outcome(original) }}</strong></p>
          <p v-else>Your request takes the same route either way. Restoring the gate protects larger requests.</p>
        </div>
        <div v-else class="choices">
          <p class="result">Passed · {{ report.states.toLocaleString('en-US') }} states and {{ report.transitions.toLocaleString('en-US') }} transitions</p>
          <p>{{ scenario.guaranteeSummary }}</p>
          <p>This holds for the checked inputs and limits, not every possible input.</p>
        </div>
        <details v-if="step === 2 || restored" :key="variant.id">
          <summary>Full verification report</summary>
          <pre>{{ report.output }}</pre>
        </details>
        <footer>
          <button v-if="step > 0 && !restored" class="link" type="button" @click="move(step - 1)">← Back</button>
          <button class="primary" type="button" @click="move(restored ? 0 : step + 1)">{{ nextLabel }} →</button>
        </footer>
      </div>

      <div class="source">
        <div class="file">
          <strong>{{ scenario.spec }}</strong>
          <button type="button" class="link" :aria-expanded="full" @click="full = !full">{{ full ? 'Focus on rule' : 'Full source' }}</button>
        </div>
        <pre ref="codeBox" tabindex="0" :aria-label="scenario.spec"><code><span
          v-for="line in visibleLines" :key="line.number" class="line"
          :class="{ 'active-line': line.number === focusLine, broken: step === 2, fixed: restored }"
        ><span class="number" aria-hidden="true">{{ line.number }}</span><span
          v-for="([text, light, dark], i) in line.tokens" :key="i" class="token"
          :style="{ '--light': light, '--dark': dark }">{{ text }}</span></span></code></pre>
        <div class="caption">
          <span>{{ variant.id === original.id ? 'Original' : 'Edited' }} · line {{ focusLine }}</span>
          <a :href="`${sourceBase}/${trace.specPath}`" target="_blank" rel="noopener">Original on GitHub ↗</a>
        </div>
      </div>
    </div>
    <small>Scripted agent · Recorded verification and replay · No real payments</small>
  </section>
</template>

<style scoped>
.pg { display: grid; gap: 16px; grid-template-columns: minmax(0, 1fr); font-size: 14px; }
header, footer, .file, .caption, .requests, .pg ol, .pg li { display: flex; align-items: center; gap: 8px; flex-wrap: wrap; }
header, .file, .caption { justify-content: space-between; }
.pg ol, .pg li, .pg p, .pg h3, .pg pre { margin: 0; padding: 0; }
.pg li { color: var(--vp-c-text-2); font-size: 13px; gap: 6px; }
.pg li + li::before { content: ''; width: 18px; border-top: 1px solid var(--vp-c-divider); }
li span { display: grid; place-items: center; width: 22px; height: 22px; border-radius: 50%; background: var(--vp-c-default-soft); }
.pg li[aria-current] { font-weight: 650; color: var(--vp-c-text-1); }
li[aria-current] span, .primary { background: var(--vp-button-brand-bg); color: var(--vp-button-brand-text); }
.pg li.done { color: var(--vp-c-green-1); }
.workspace { display: grid; grid-template-columns: minmax(0, 4fr) minmax(0, 5fr); gap: 16px; align-items: start; }
.panel, .source { background: var(--vp-c-bg); border: 1px solid var(--vp-c-divider); border-radius: 12px; min-width: 0; }
.panel, .choices { display: grid; gap: 14px; grid-template-columns: minmax(0, 1fr); overflow-wrap: anywhere; }
.panel { padding: 20px; }
.pg h3 { font-size: 19px; scroll-margin-top: 90px; }
.pg p { line-height: 1.6; }
.pg small, .caption { color: var(--vp-c-text-2); font-size: 12px; line-height: 1.5; }
.pg small { display: block; }
.pg button, summary { cursor: pointer; font-size: 13px; font-weight: 550; }
.pg button:focus-visible, summary:focus-visible, pre:focus-visible { outline: 2px solid var(--vp-c-brand-1); outline-offset: 2px; }
.link, summary { color: var(--vp-c-brand-1); }
.choices button { text-align: left; border-radius: 8px; padding: 7px 10px; border: 1px solid var(--vp-c-divider); }
.choices button:hover, .choices button[aria-pressed=true] { border-color: var(--vp-c-brand-1); background: var(--vp-c-brand-soft); }
.pg .quote, .pg .result { border-radius: 8px; padding: 12px; background: var(--vp-c-bg-soft); }
.pg .result { color: var(--vp-c-green-1); background: var(--vp-c-green-soft); font-weight: 600; }
.pg .failed { color: var(--vp-c-red-1); background: var(--vp-c-red-soft); }
.primary { margin-left: auto; padding: 9px 15px; border-radius: 8px; }
.primary:hover { background: var(--vp-button-brand-hover-bg); }
.file, .caption { padding: 10px 14px; }
.file strong, .turn { font: 12px/1.7 var(--vp-font-family-mono); }
.turn { padding-top: 12px; }
.pg pre { overflow: auto; font: 12px/1.8 var(--vp-font-family-mono); max-height: 340px; }
details pre { margin-top: 10px; max-height: 220px; }
.source pre { position: relative; padding: 12px 0; background: #fafbfc; }
:global(.dark .pg .source pre) { background: #1a1b26; }
.source pre code { display: block; width: max-content; min-width: 100%; font: inherit; padding: 0; background: none; }
.line { display: block; min-height: 1.8em; border-left: 3px solid transparent; padding-right: 12px; }
.number { display: inline-block; text-align: right; width: 3em; margin-right: 1em; user-select: none; color: var(--vp-c-text-3); }
.token { color: var(--light); }
:global(.dark .pg .token) { color: var(--dark); }
.active-line { border-color: var(--vp-c-brand-1); background: var(--vp-c-brand-soft); }
.active-line.broken { border-color: var(--vp-c-red-1); background: var(--vp-c-red-soft); }
.active-line.fixed { border-color: var(--vp-c-green-1); background: var(--vp-c-green-soft); }
@media (max-width: 960px) {
  .workspace { grid-template-columns: minmax(0, 1fr); }
  .panel { padding: 14px; }
  .pg li + li::before { display: none; }
}
@media (max-width: 600px) {
  .source pre code { width: auto; }
  .line { white-space: pre-wrap; overflow-wrap: anywhere; padding-left: 3em; text-indent: -3em; }
  .number { width: 2.5em; margin-right: .5em; text-indent: 0; }
  .pg li:not([aria-current]) { font-size: 0; gap: 0; }
  .pg li span { font-size: 12px; }
}
</style>
