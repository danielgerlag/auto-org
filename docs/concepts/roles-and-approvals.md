---
title: Human Roles & Approvals
description: First-class human authorities, SLAs, timeout behavior, hash-pinned approvals, and deferred inboxes.
---

# Human Roles & Approvals

Semi-autonomous organizations keep humans in the loop at high-stakes boundaries. In `.aorg`, humans are modeled explicitly as `role` and `approval` declarations.

## Roles and SLAs

A `role` declares who can approve or receive escalations, plus how long the system waits before timing out:

```aorg
role Manager sla 4h timeout expire
role TechLead sla 8h timeout escalate(Manager)
```

`timeout escalate` names the role that receives the task when the SLA expires. Because timeouts are part of the specification, the model checker explores the approved path, the declined path, and the timeout path.

## Hash-pinned and effect-bound approvals

An `approval` defines the structured decision prompt shown to a human approver. Actors issue it with `assign` and can bind the grant to an exact artifact hash (`on_hash`) or exact irreversible tool call (`for Tool.op(...)`). Use one binding form on each `assign`:

```aorg
msg ReleaseCandidate(ticket_id: Id, build_hash: Hash, feature_name: Str)
role TechLead sla 8h timeout expire
approval ApproveRelease(ticket_id: Id, build_hash: Hash) {
  prompt "Deploy the tested build to production"
}
irreversible tool DeployApi {
  deploy_release(ticket_id: Id, feature_name: Str, build_hash: Hash) -> Str
}

actor ReleaseGateActor[ticket_id: Id] {
  state {
    pending = false
    deployed = false
    build_hash: Hash = ""
    feature_name: Str = ""
    approvals: Set<Role> = {}
  }

  on rc: ReleaseCandidate from ReleaseAgent {
    require !deployed
    pending = true
    build_hash = rc.build_hash
    feature_name = rc.feature_name
    assign ApproveRelease(ticket_id, rc.build_hash) -> TechLead
      for DeployApi.deploy_release(ticket_id, rc.feature_name, rc.build_hash)
  }

  on sig: ApproveRelease from TechLead {
    require pending && !deployed && sig.approved && sig.build_hash == build_hash
    approvals += sig.role
    pending = false
    deployed = true
    call DeployApi.deploy_release(ticket_id, feature_name, build_hash)
  }
}
```

The `for` clause binds the approval to the evaluated operation and every argument, including the build hash. The response cannot authorize a deployment with a different patch, and effect contracts in `verify` can prove that `DeployApi.deploy_release` never fires without a matching `approved_by(TechLead)` record.

## Deferred approval inboxes

In production (`aorg-server` with `role_task_mode = "deferred"`, or LangGraph `interrupt()`), an actor pauses cleanly without holding threads or memory while waiting for a human. Approvers review and sign pending tasks in **Mission Control (`/mission`)**, via REST webhooks, or in custom UIs.

## Related

- [Running with `aorg-server`](/server-tutorial)
- [Verification Walkthrough](/verification-walkthrough)
