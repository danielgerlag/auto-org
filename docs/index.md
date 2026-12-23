---
layout: home
title: Autonomous Organization Language
titleTemplate: auto-org
description: Build organizations where AI agents, stateful actors, and people work together. Verify their behavior offline and follow each request in Mission Control.

hero:
  name: auto-org
  text: Program an autonomous organization.
  tagline: Define how AI agents, stateful actors, and people work together in .aorg. Give them tools and memory. Verify their behavior offline and watch them work in Mission Control.
  image:
    light: /auto-org-mark-light.svg
    dark: /auto-org-mark-dark.svg
    alt: auto-org Cobalt mark
  actions:
    - theme: brand
      text: Get started
      link: /overview
    - theme: alt
      text: See a company in action
      link: '#company'
---

<script setup>
import { data as refundDesk } from './playground.data'
</script>

<div class="home-showcase vp-doc">

<div class="home-showcase-card">
<span class="home-badge">PulseMetrics · Software company demo</span>

## Watch five departments work together {#company}

<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="/demos/whole-company.png" />
  <img src="/demos/whole-company.gif" width="960" height="540" alt="PulseMetrics activity replay showing messages between agents, actors, people, and tools across Support, Engineering, Growth Marketing, Finance, and Operations." style="width: 100%; height: auto; border-radius: 10px;" />
</picture>

Follow the lights from **Support Desk** to **Release Gate** as a customer request reaches Engineering. Once a release is live, Marketing can propose a campaign. Finance checks the budget, and Operations tracks whether the ads pay off.

The sandbox runs five departments against seven local services. The default demo scripts model replies, so you can play the customer or tech lead without an API key.

[Run PulseMetrics](/micro-saas-company) · [Read company.live.aorg](https://github.com/danielgerlag/auto-org/blob/main/examples/MicroSaaSCompany/company.live.aorg)
</div>

<div class="home-features-grid">
  <a class="home-feature-card" href="/core-concepts">
    <h3>Design the team</h3>
    <p>Give agents responsibilities, connect them with messages, and decide where people take part.</p>
    <span class="home-feature-link">Core concepts →</span>
  </a>
  <a class="home-feature-card" href="/language-tutorial">
    <h3>Build a working desk</h3>
    <p>Write your first .aorg file. Send two requests and see how the desk handles each one.</p>
    <span class="home-feature-link">Language Basics →</span>
  </a>
  <a class="home-feature-card" href="/observability">
    <h3>Follow a request</h3>
    <p>Inspect messages, state changes, and tool calls in Mission Control. Replay a recorded request under a different rule.</p>
    <span class="home-feature-link">Mission Control →</span>
  </a>
</div>

<div class="home-showcase-card">
<span class="home-badge">From source to production</span>

## Run the same organization on different hosts

Write the organization once. Compile it into a bundle that `aorg-server`, .NET, and Python can run. Select a stage to see the commands and files involved.

<OrgWorkflowDiagram />
</div>

<div class="home-showcase-card">
<span class="home-badge">Interactive playground · No install</span>

## Can an agent pay a refund without approval? {#try-it}

Try a smaller organization. Its agent proposes refunds, but a finance lead must approve anything over $1,000. Raise the automatic limit and see the verifier find a payment that would slip through. The playground uses recorded `aorg verify` and `aorg replay` results.

<VerificationPlayground :trace="refundDesk" source-base="https://github.com/danielgerlag/auto-org/blob/main" />

[Inspect the counterexample in the Verification Walkthrough →](/verification-walkthrough)
</div>

<div class="home-strip">
  <div class="home-strip-meta">
    <strong>What would you build?</strong> Explore a software company, a treasury desk, or a team that learns from past work.
  </div>
  <div class="home-cta-row">
    <a class="home-cta-link" href="/micro-saas-company">MicroSaaS Live Demo →</a>
    <a class="home-cta-link" href="/live-treasury-bank">Treasury desk →</a>
    <a class="home-cta-link" href="/self-learning-tutorial">Self-learning team →</a>
    <a class="home-cta-link" href="/examples">All Examples →</a>
  </div>
</div>

</div>

