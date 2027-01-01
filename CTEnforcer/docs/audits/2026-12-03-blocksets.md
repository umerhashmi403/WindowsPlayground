# Blocksets audit, 2026-12-03

| | |
|---|---|
| **Scope** | The blocksets feature: [`CTBlocksets.cs`](../../src/CTBlocksets.cs), the blockset parts of the service, the title agent and the request window |
| **Method** | An independent review, fixes, and a re-check by the same reviewer |
| **Result** | 2 high, 3 medium and 3 low findings, all fixed or mitigated. The re-check confirmed all fixes. |
| **Design notes** | [Blocksets feature note](../ctenforcer-blocksets-feature.md) |

Threat model and severity scale: see the [audits index](README.md).

## Findings

| Severity | Finding | Fix |
|---|---|---|
| High | The administrator check for an early unlock could be satisfied by a different process from the one that sent the request. | The service holds the requesting process open, also checks the token the client connected with, and rejects SYSTEM. |
| High | Blockset websites could push the rules' own entries past Edge's 1,000-entry limit, so Edge would ignore them. | The rules' entries always come first, saves that would overflow are refused, and the list is capped. |
| Medium | Many large blocksets could slow the enforcement pass and the title agent. | Hash sets, change detection and incremental parsing. |
| Medium | Several of the conditions that make a program "protected" (never stopped by a blockset) could be produced on purpose. | Wide-character path API with a long buffer, the debug privilege, protected names counted only where they are really installed, a file-owner check, and 8.3 name expansion. |
| Medium | A blockset could have stopped Cold Turkey's user-side programs. (Latent while Cold Turkey is uninstalled.) | They are always protected. |
| Low | A hand-edited bad value in the blockset ledger could break the enforcement pass. | Values are sanitised, and each step has its own error handling. |
| Low | Titles of Store apps were never closed. | The agent follows the app frame to the hosted app's process. |
| Low | Budgets could be used as a lever against the other account. | Mitigated: limits are 1,000 per account, ended one-time blocksets aren't counted, and refusals are logged. Strengthened further on 2026-12-04 and 2026-12-13. |

## Left open

O-50 (a program that refuses inspection keeps its windows), O-51 (junk in a locked blockset uses up its adder's share until the lock date), O-52 (renamed copies) and O-53 (a Windows test is needed). Their current status is in the [audits index](README.md#known-limitations-current).

## Tests

- **T10:** 103 checks of the blockset rules, requests, ledger, enforcement helpers, limits and report.
- **T11:** 24 checks of the editor and the request round trip, run under Xvfb.
- **Earlier suites:** all still pass.
