---
layout: home
title: Autonomous Organization Language
titleTemplate: auto-org
description: The .aorg language, formal verifier, and runtime for autonomous and semi-autonomous organizations. Rules enforced by math, not prompts.

hero:
  name: auto-org
  text: The language for autonomous organizations.
  tagline: Define autonomous and semi-autonomous organizations in .aorg, prove their rules offline, and run them anywhere.
  image:
    light: /auto-org-mark-light.svg
    dark: /auto-org-mark-dark.svg
    alt: auto-org Cobalt mark
  actions:
    - theme: brand
      text: Try it in your browser
      link: '#try-it'
    - theme: alt
      text: Get started
      link: /overview
---

<script setup>
import { data as refundDesk } from './playground.data'
</script>

<div class="home-showcase vp-doc">

<div class="home-showcase-card">
<span class="home-badge">Rules enforced by math, not prompts</span>

## One `.aorg` file defines the organization and proves its laws

Declare who can talk to whom, which tools agents cannot touch, and where humans must sign off. `aorg verify` treats every agent as adversarial and checks the invariants offline in milliseconds.

<div class="home-split">
<div>
<div class="home-split-label">1. Law · desk.aorg</div>

```aorg
policy FinancialControls {
  deny agent(*) -> tool(PaymentApi)
}

decision RefundTier(usd: Int) -> Str first {
  usd <= 100 => "AutoPay"
  else       => "NeedsManager"
}

verify SupportGuarantees {
  effect PaymentApi.issue_refund from RefundGateActor {
    invariant RefundRequiresApproval:
      amount_usd > 100 implies approved_by(Manager)
    at_most_once OneRefundPerTicket by ticket_id
  }
}
```
</div>
<div>
<div class="home-split-label">2. Offline proof · aorg verify desk.aorg</div>

```aorg-output
[PARSE]  SimpleSupportDesk v0.1.0 | law=9f4a21c8e301
[STATIC] PASS (0 warning(s))
[SMT]    RefundTier.UniversalCompleteness: PROVED
[MODEL]  SupportGuarantees: PASS (states=412, 18ms)
  [PROPERTY] RefundRequiresApproval: PROVED
  [PROPERTY] OneRefundPerTicket:     PROVED
[OK]     Verification completed.
```
</div>
</div>
</div>

<div class="home-showcase-card">
<span class="home-badge">Interactive playground · No install</span>

## Break the approval gate. Watch the verifier catch it. {#try-it}

Refunds over $1,000 require `FinanceLead` approval. Toggle the bug below to see `aorg verify` find the exact counterexample path before deployment.

<VerificationPlayground :trace="refundDesk" source-base="https://github.com/danielgerlag/auto-org/blob/main" />
</div>

<div class="home-features-grid">
  <a class="home-feature-card" href="/language">
    <h3>1. Define the organization</h3>
    <p>Model AI <code>agent</code>s, deterministic <code>actor</code> gates, human <code>role</code>s, System-1 <code>judge</code>s, pure <code>decision</code> tables, and compartmentalized <code>memory</code> in <code>.aorg</code>, or visually in the VS Code designer.</p>
    <span class="home-feature-link">Language reference →</span>
  </a>
  <a class="home-feature-card" href="/verification">
    <h3>2. Prove safety offline</h3>
    <p>Static capability firewalls, Z3 SMT decision proofs, bounded BFS model checking, and unbounded SMT induction run offline before a single LLM token is spent.</p>
    <span class="home-feature-link">Verification guide →</span>
  </a>
  <a class="home-feature-card" href="/runtimes">
    <h3>3. Run anywhere</h3>
    <p>Deploy the same sealed <code>OrgBundle</code> on <code>aorg-server</code> (with Mission Control), <code>.NET 10</code> MAF (with optional Orleans), or <code>Python 3.12</code> LangGraph (with optional Deep Agents) across Foundry, Bedrock, Vertex AI, Copilot, and OpenRouter.</p>
    <span class="home-feature-link">Runtimes & providers →</span>
  </a>
</div>

<div class="home-showcase-card">
<span class="home-badge">From spec to production</span>

## How an organization ships

Click any stage to inspect the command, artifact, and execution path.

<OrgWorkflowDiagram />
</div>

<div class="home-strip">
  <div class="home-strip-meta">
    <strong>Ready to explore?</strong> Run the live <strong>PulseMetrics MicroSaaS</strong> company in GitHub Codespaces or browse the 6-level learning curve.
  </div>
  <div class="home-cta-row">
    <a class="home-cta-link" href="/micro-saas-company">MicroSaaS Live Demo →</a>
    <a class="home-cta-link" href="/overview">Plain-English Overview →</a>
    <a class="home-cta-link" href="/examples">All Examples →</a>
  </div>
</div>

</div>

