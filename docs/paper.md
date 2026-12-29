---
title: Working Paper
description: Working paper by Daniel Gerlag on proving policy invariants in autonomous agent organizations before deployment.
---

# Proving Policy Invariants in Autonomous Agent Organizations Before Deployment

<p class="paper-meta">Daniel Gerlag · Working Paper, December 2026</p>

<div class="paper-hero">
  <a class="paper-thumb" href="/papers/auto-org-working-paper.pdf" target="_blank" rel="noreferrer">
    <img src="/papers/auto-org-working-paper-page1.png" alt="First page of the working paper" width="220" height="285">
  </a>
  <div class="paper-hero-copy">
    <p>Four-page working paper on checking organizational policy before deployment. Open or download the PDF for the full text, listings, and figures.</p>
    <div class="paper-actions">
      <a class="paper-button paper-button-brand" href="/papers/auto-org-working-paper.pdf" target="_blank" rel="noreferrer">Open PDF</a>
      <a class="paper-button paper-button-alt" href="/papers/auto-org-working-paper.pdf" download="auto-org-working-paper.pdf">Download PDF</a>
    </div>
  </div>
</div>

::: info CLI version
CLI output in the paper was produced with `aorg` 0.1.0-preview.12.
:::

## Abstract

Guardrails written into a prompt are instructions to a probabilistic model, not constraints on what the surrounding system will execute. Prompt injection or a misreading can change what a model proposes, and in a multi-agent pipeline that output becomes the next agent's input. auto-org separates organizational policy from model reasoning: a declarative `.aorg` specification names the agents, deterministic stateful actors, typed tools, and human roles, together with the invariants the organization must satisfy. Agents are modeled as able to emit anything their declared routes allow, so a safety invariant that holds under that model cannot be broken by prompt injection, hallucination, or a model swap within the verified scope. The bounded model checker `aorg verify` and the unbounded inductive prover `aorg prove` check these invariants before deployment. When `aorg verify` finds a violation, it prints a counterexample trace that `aorg replay` can reproduce on the runtime. We illustrate with two open-source specifications: a refund desk for which raising the automatic-refund limit from $1,000 to $10,000 yields a $1,001 counterexample, and a GitHub software factory that drops issues flagged as prompt injection at triage and opens a pull request only when tests and review attest to the same diff hash.
