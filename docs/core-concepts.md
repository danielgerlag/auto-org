# Core concepts

In [PulseMetrics](/micro-saas-company), the engineering team needs to turn a customer request into a working CSV export. Start with the message that gives the engineer a job.

## Messages carry work between teammates

`WorkOrder` carries the ticket ID, a brief, and a revision number. The engineer replies with a `ReleaseCandidate` that identifies the build. The sender and receiver agree on the shape of each message, but each decides how to do its own work.

## Agents use tools and memory

Here's the engineering agent from [company.live.aorg](https://github.com/danielgerlag/auto-org/blob/main/examples/MicroSaaSCompany/company.live.aorg):

```aorg
agent EngineerAgent {
  model "org-llm" turns 7
  tools Roadmap, Signal, CodeWorkspace
  memory Product
  receives WorkOrder
  emits ReleaseCandidate -> ReleaseGateActor
  escalates TechLead
    """
      Call Roadmap_read_issue and Signal_diagnose for this ticket. Consider the failing test on retries.
      Call CodeWorkspace_prepare_patch with the exact ticket_id, revision and a one-sentence implementation
      summary. Invoke emit_ReleaseCandidate_to_ReleaseGateActor once, copying the build_hash returned by
      that tool exactly. Never invent a hash. You cannot merge, approve or deploy.
    """
}
```

Read `receives` and `emits` first. They tell you where work comes in and where the result goes. `tools` gives the agent operations it can call, such as preparing a patch. `memory Product` gives it access to product knowledge across requests.

## Actors remember where each ticket stands

`ReleaseGateActor` keeps the current revision and build hash for each ticket. When a candidate arrives, the actor runs the tests. A failure sends a new work order to the engineer, up to three attempts in total. A passing build goes to `TechLead` for review.

That distinction matters: the agent chooses how to fix a bug. The actor decides whether to retry, stop, or ask for review.

## People participate through roles

`TechLead` is a role. A person can approve or reject a specific build in Mission Control. Approval lets the actor request deployment, but the team still needs confirmation that the build is live.

For an announced release, the actor sends `FeatureShipped` to Marketing. Marketing can propose a campaign and ask Finance for a budget without reading the customer's original message.

## What can you verify?

The company declares a guarantee called `TestedAndApproved`. Before running the team, the verifier checks whether a deployment could bypass testing or approval within the configured bounds. It can't tell you whether the tests cover every CSV edge case.

## Build a smaller team first

You can start with one actor, a person, and a tool. In Language Basics you'll build a refund desk, send it two tickets, and handle one yourself. No model key is needed.

[Install the CLI](/installing#aorg-cli) or [start Language Basics](/language-tutorial) if you already have `aorg`.
