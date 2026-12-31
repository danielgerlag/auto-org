---
layout: home
title: Autonomous Organization Language
titleTemplate: auto-org
description: Build organizations where AI agents, stateful actors, and people work together. Verify their behavior offline and follow each request in Mission Control.

hero:
  name: auto-org
  text: Program an autonomous organization.
  tagline: >-
    Build entire teams, departments, and companies that collaborate, operate autonomously, and learn from experience.
    <strong>A declarative language and distributed runtime with built-in formal verification and simulation.</strong>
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

## What is an autonomous organization?

An autonomous organization is a team of AI agents and software components that work toward a shared goal without waiting for a person to direct every step. Each participant has a job, tools it can use, and decisions it can make.

**Autonomy is a spectrum, not a switch.** In a semi-autonomous team, you choose where people step in. A software team might handle a bug report all the way through testing, then wait for a person to approve the release.

<div class="home-features-grid">
  <a class="home-feature-card" href="/github-factory-tutorial">
    <h3>A software factory</h3>
    <p>Triage GitHub issues, write and test patches, and open pull requests after review.</p>
    <span class="home-feature-link">Explore the software factory →</span>
  </a>
  <a class="home-feature-card" href="/live-treasury-bank">
    <h3>A finance department</h3>
    <p>Settle routine transfers automatically and bring unusual requests to a controller.</p>
    <span class="home-feature-link">Explore the treasury desk →</span>
  </a>
  <a class="home-feature-card" href="/micro-saas-company">
    <h3>An entire company</h3>
    <p>Coordinate support, engineering, marketing, finance, and operations to launch a product.</p>
    <span class="home-feature-link">Explore PulseMetrics →</span>
  </a>
</div>

<div class="home-showcase-card">
<span class="home-badge">PulseMetrics · Software company demo</span>

## Five departments, one product launch {#company}

<picture>
  <source media="(prefers-reduced-motion: reduce)" srcset="/demos/whole-company.png" />
  <img src="/demos/whole-company.gif" width="960" height="540" alt="PulseMetrics activity replay showing messages between agents, actors, people, and tools across Support, Engineering, Growth Marketing, Finance, and Operations." style="width: 100%; height: auto; border-radius: 10px;" />
</picture>

Follow a feature request from **Support Desk** to Engineering's **Release Gate**. Once the feature ships, Marketing proposes a campaign, Finance checks the budget, and Operations tracks whether the ads pay off.

Play the customer or the tech lead. The demo uses seven local services and scripted AI replies, so you don't need an API key.

[Run PulseMetrics](/micro-saas-company) · [Read company.live.aorg](https://github.com/danielgerlag/auto-org/blob/main/examples/MicroSaaSCompany/company.live.aorg)
</div>

<div class="home-features-grid">
  <a class="home-feature-card" href="/core-concepts">
    <h3>Decide who does what</h3>
    <p>See how an agent prepares a patch, an actor tracks each build, and a tech lead reviews it.</p>
    <span class="home-feature-link">Core concepts →</span>
  </a>
  <a class="home-feature-card" href="/language-tutorial">
    <h3>Build a support desk</h3>
    <p>Write your first .aorg file. Send two tickets and see why only one needs your approval.</p>
    <span class="home-feature-link">Language Basics →</span>
  </a>
  <a class="home-feature-card" href="/observability">
    <h3>Trace a request</h3>
    <p>Inspect each message and tool call. Replay the request to see what a different rule would change.</p>
    <span class="home-feature-link">Mission Control →</span>
  </a>
</div>

<div class="home-showcase-card">
<span class="home-badge">From source to production</span>

## One organization, three ways to run it

Run the same compiled bundle with `aorg-server` or embed it in a .NET or Python app. Select a stage to see the commands and files it uses.

<OrgWorkflowDiagram />
</div>

<div class="home-showcase-card">
<span class="home-badge">Interactive playground · No install</span>

## What happens if you raise the refund limit? {#try-it}

Finance must approve refunds over $1,000. Let the desk pay up to $10,000 automatically and see which refund the verifier catches first. The playground uses recorded `aorg verify` and `aorg replay` results.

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

<div class="home-strip">
  <div class="home-strip-meta">
    <strong>Join the community.</strong> Ask questions, share your <code>.aorg</code> organizations, and follow walkthroughs.
  </div>
  <div class="home-cta-row">
    <a class="home-cta-link" href="https://discord.gg/5Qbu98WUcS" target="_blank" rel="noopener">Discord →</a>
    <a class="home-cta-link" href="https://github.com/danielgerlag/auto-org/discussions" target="_blank" rel="noopener">GitHub Discussions →</a>
    <a class="home-cta-link" href="https://www.youtube.com/@auto-org" target="_blank" rel="noopener">YouTube →</a>
  </div>
</div>

</div>

