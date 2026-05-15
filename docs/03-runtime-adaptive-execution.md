# Ant Queen — Runtime Adaptive Execution Layer Spec v1

> Workflow orchestration vs runtime agent behavior, execution contracts, local loops and adaptive execution.

Ported verbatim from `Ant_Queen_Runtime_Adaptive_Execution_Layer_Spec_v1.docx` (2026-05-12). Corrupted em-dash in the title repaired; structure preserved.

---

## 1. Purpose

This document defines the Runtime Adaptive Execution Layer as a first-class layer in Ant Queen. Its purpose is to separate workflow orchestration from runtime decision-making. A workflow controls the lifecycle of work. A runtime agent controls behavior inside an execution step when the environment is dynamic, uncertain, or interactive.

## 2. Core Architecture Decision

**AI workflow is not the same as AI agent.**

Planner + Generator + Healer is a self-improving workflow, not a runtime agent. Autonomy appears only when the system can make bounded decisions during execution, before failure, based on observed environment state.

## 3. Architectural Principle

Ant Queen must use a three-layer execution model:

- **Deliberation Layer** — thinking, planning, decomposition, generation, critique.
- **Runtime Adaptive Layer** — local observe-decide-act-verify loop inside execution steps.
- **Repair & Learning Layer** — failure analysis, evaluation, memory update and process improvement.

## 4. Layer Model

```
Deliberation Layer
  Queen -> Planner -> Critic -> TaskGraph

Runtime Adaptive Execution Layer
  Execution Ant -> Environment
  observe -> interpret -> decide -> act -> verify -> repeat

Repair & Learning Layer
  Execution Ledger -> Critic -> Healer -> Memory / Process Improvement
```

## 5. Layer Responsibilities

### 5.1 Deliberation Layer

Responsible for high-level thinking and lifecycle design.

- goal interpretation
- task decomposition
- plan generation
- risk analysis
- critic review
- success criteria definition
- selection of workflow vs runtime-agent execution mode

### 5.2 Runtime Adaptive Execution Layer

Responsible for behavior while executing inside a live environment.

- observing current environment state
- interpreting whether the current state matches expectations
- choosing the next allowed action
- acting through a bounded tool interface
- verifying local result
- adapting without round-tripping every micro-step through orchestration
- writing execution ledger entries

### 5.3 Repair & Learning Layer

Responsible for after-action analysis and improvement, not live micro-decisions.

- failure analysis
- healing recommendations
- evaluation pipeline
- lessons learned
- skill / template improvement proposals
- process update candidates

## 6. Key Rule

**Workflow controls the process. Agent controls behavior inside a step.**

A workflow decides what phase the system is in. A runtime agent decides how to navigate the live environment within the allowed execution contract.

## 7. When Runtime Agent Is Mandatory

- UI / browser automation
- IDE interaction
- debugging with changing runtime state
- long-running tasks with environmental uncertainty
- ops tasks where current system state matters
- interactive tools where the next action depends on observed state
- external systems with flaky or changing behavior

## 8. When Workflow Is Enough

- document generation
- static code generation
- batch transformations
- CI/CD orchestration at stage level
- deterministic validation
- schema-driven ingestion
- planned refactoring where inputs are stable

## 9. Execution Ant Types

Execution Ants are specialized runtime agents. They are not generic planners.

## 10. Execution Contract

Every runtime adaptive task must have an explicit Execution Contract before execution begins.

```
ExecutionContract {
  contractId,
  taskId,
  goal,
  environment,
  successCriteria[],
  allowedActions[],
  forbiddenActions[],
  failureConditions[],
  observationSchema,
  verificationRules[],
  maxSteps,
  timeout,
  autonomyLevel,
  runtimePolicyRef,
  tracePolicyRef
}
```

The Execution Contract is the boundary between planning and live behavior. It allows the agent to adapt locally without becoming uncontrolled.

## 11. Runtime Loop

```
while not done:
    observed_state = observe(environment)
    interpretation = interpret(observed_state, goal, success_criteria)
    action = decide(interpretation, allowed_actions, forbidden_actions)
    result = act(action)
    verification = verify(result, success_criteria)
    write_ledger(observed_state, interpretation, action, result, verification)

    if verification.success:
        done = True
    elif failure_condition_hit:
        escalate_or_stop()
    elif max_steps_exceeded:
        escalate_or_stop()
```

## 12. Execution Ledger

The runtime agent must record execution truth. This is not optional.

```
ExecutionLedgerEntry {
  entryId,
  taskId,
  contractId,
  stepNumber,
  observedState,
  interpretation,
  chosenAction,
  rejectedActions[],
  expectedResult,
  actualResult,
  verificationResult,
  confidence,
  timestamp,
  actorId
}
```

- Ledger is used by Critic after execution.
- Ledger is used by Healer after failure.
- Ledger is used by Learning / Evolution only after validation.
- Ledger does not replace TraceRecord; it is a runtime execution-specific trace.

## 13. Event-Driven Rule

Orchestration is event-driven. Runtime loop is local.

- Use events for task lifecycle, stage transitions, claims, outcomes and escalations.
- Do not send every click, cursor movement, page observation or shell command through a global bus.
- Runtime agents must operate locally and quickly within the execution contract.
- Only meaningful checkpoints, failures, transitions and outcomes are emitted to orchestration.

## 14. Integration with Queen / King / Ants

### 14.1 Queen

- sets autonomy level
- approves policy and risk envelope
- does not micromanage runtime micro-actions

### 14.2 King

- decides whether a task step uses workflow execution or runtime adaptive execution
- creates the Execution Contract
- assigns appropriate Execution Ant
- receives checkpoint events and final outcome

### 14.3 Execution Ant

- runs the local observe-decide-act-verify loop
- cannot exceed allowed actions
- cannot modify governance or process policy
- must write execution ledger

### 14.4 Critic

- reviews the Execution Contract before execution when required
- reviews ledger and outcome after execution
- does not control runtime micro-actions directly

### 14.5 Healer

- uses ledger and trace after failure
- proposes improvements
- does not silently rewrite runtime behavior without approval

## 15. Safety Rules

- No runtime adaptive execution without Execution Contract.
- No local runtime action outside allowed actions.
- No automatic escalation to dangerous action without Queen-approved autonomy level.
- No hidden actions; all meaningful steps must be ledgered.
- No direct secret access by Execution Ant.
- No direct model access; Model Gateway remains mandatory.
- No runtime agent may rewrite its own contract during execution.

## 16. Failure Handling

Runtime failures are not just errors; they are structured learning inputs.

```
FailureHandling {
  stopCondition,
  capturedObservedState,
  lastActions[],
  verificationFailure,
  environmentSnapshotRef,
  ledgerRefs[],
  escalationTarget,
  healerCandidate
}
```

- If failure is local and recoverable, Execution Ant may retry within contract.
- If failure violates contract, stop and escalate.
- If failure suggests plan is wrong, send back to King for replan.
- If failure suggests process weakness, create learning/evolution candidate.

## 17. Decision: Workflow vs Agent

> Summarized by sections 7 and 8. Pick **runtime agent** when the environment is interactive, uncertain, or changes during execution. Pick **workflow** when inputs are stable and steps are deterministic.

## 18. MVP v1

- Queen
- Planner
- Execution Ant: Browser Ant or IDE Ant
- Critic
- Execution Ledger
- Human checkpoints
- Simple Healer

## 19. What This Spec Changes in the Canon

- Adds Runtime Adaptive Execution Layer as a first-class architectural layer.
- Clarifies that workflow orchestration is not runtime agency.
- Makes Execution Contract mandatory for runtime agents.
- Adds Execution Ledger as runtime-specific trace.
- Protects Queen from the false assumption that Planner + Healer equals agent.

## 20. Final Takeaway

Autonomy appears when the system makes bounded decisions during execution based on observed state, not merely when it repairs after a failed workflow. Ant Queen must therefore support both workflow orchestration and runtime adaptive agents, each with clear boundaries.
