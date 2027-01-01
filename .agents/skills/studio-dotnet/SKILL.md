---
name: studio-dotnet
description: Implement and verify Studio C# and .NET changes with feature-owned contracts, pure policy, and bounded side effects.
sentinel: TASKBOARD-SKILL-STUDIO-DOTNET
---

# Studio .NET

> Pickup probe sentinel `TASKBOARD-SKILL-STUDIO-DOTNET`. Echo it when the orchestrator asks whether this skill loaded.

Use the [.NET backend guide](../../../docs/quality/dotnet-backend.md) and
[feature folder guide](../../../docs/system/architecture/backend-structure/styleguide.md)
when changing backend behavior or adding feature files.

## Make ownership explicit

- Place the endpoint, coordination service, domain records and wire contracts
  with the owning domain under `backend/Features/<Domain>/`. Nest by subdomain.
  Use `Request` and `Response` for system-boundary types and domain names for
  internal types. Keep generic type folders such as `Services`, `Dtos` and
  `Helpers` out of a feature.
- Preserve route strings and serialized property names. On an intentional
  contract change, trace the caller through validation and serialization, and
  cover existing inputs, defaults and any migration in the authoritative
  contract.
- Keep orchestration transition rules in
  [orchestration-decisions](../../../orchestration-decisions/README.md).
  Hosts collect typed facts and apply returned decisions. Background deciders
  submit facts through `AiOperatorDecisionGateway` and respect the configured
  decision authority. Reuse an existing transition policy across callers.

## Keep the execution order visible

1. **Validate the boundary.** Parse HTTP or hosted-service input and reject
   malformed or unsupported values before mutation.
2. **Coordinate.** Resolve the owning project, task or repository and read the
   facts the decision needs. Use the same feature service when an endpoint
   and worker perform the same operation.
3. **Decide.** Evaluate branches over state, intent, configuration or facts in
   a deterministic policy with plain inputs and results. Keep I/O, process
   state, system time and dependency injection out of the policy. Look at
   `RunPlanner`, `WorktreeRunPolicy` and the settings resolvers for patterns.
4. **Apply bounded effects.** Persist through the owning service, report
   meaningful operational facts through the existing structured events, and
   return the boundary response after the required effects succeed.

Trace each changed durable effect through failure, retry and restart. Keep
partial writes from reporting success and preserve compatibility with
existing records. Exercise ordering and the failure boundary when a mutation
has multiple effects. Keep logging at the operational boundary.

## Verify the affected behavior

- Test each new policy branch directly, including invalid and failure cases.
  Use focused endpoint or service tests for changed input validation,
  persistence, response mapping and effect ordering.
- Use `scripts/agent-check.sh verify` with the integration base and the
  affected test classes. The wrapper builds, runs focused tests, runs the
  architecture guards and runs lint. Include `FeatureFolderBoundaryTests` when
  adding or moving backend feature files and the transition boundary tests
  when touching orchestration decisions.
