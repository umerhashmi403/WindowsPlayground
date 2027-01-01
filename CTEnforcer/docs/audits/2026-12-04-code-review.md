# Code review, 2026-12-04

| | |
|---|---|
| **Scope** | The whole code base, after the 2026-12-03 blocksets build |
| **Method** | Two independent reviewers (service core; blocksets, title agent and request window), two rounds, plus new kinds of tests that run off Windows |
| **Result** | Nothing found that lets a standard account loosen a recorded rule through the request window. It did find several ways a program could slip past enforcement, or enforcement could be held up; all fixed. |
| **Follow-up** | The fixes were checked again in the [2026-12-13 audit](2026-12-13-full-audit.md), which completed four of them. |

Threat model and severity scale: see the [audits index](README.md).

## Round 1 findings (all fixed)

| Area | Finding | Fix |
|---|---|---|
| Program matching | Matching depended on the form in which Windows reported a program's path, so a program could avoid a path rule. | Short 8.3 names are expanded to the file's real long name, read through an attribute-only handle. |
| Program matching | A program run under the other account escaped per-account rules. | Blockset programs also match by the account of the session they run in. |
| Title agent | The agent could be slowed down by its own patterns and titles. | A time budget per pass, a cache of windows already checked, and bounded matching of very long titles. |
| Budgets | Blockset budgets could be used as a lever against the other account. | Unique names, and a per-creator share of every per-account limit. |
| Unlock | The administrator's approval box could be ambiguous about what was being unlocked. | The unlock names the revision, and the box shows the name, Id, revision, accounts, creator, lock, schedule and items. |
| Text handling | Case folding was inconsistent between storing, comparing and matching. | One folding rule everywhere: titles lowercase-invariant, programs and accounts case-insensitive, websites compared the way Edge compares them. |
| Logging | The title agent's logging could hold it up. | Logging moved to its own thread, with escaping and a size cap. |
| Files users can open | Files a standard account can also open (the rules file, the hosts file, the agent program) could stall the enforcement pass and service start-up. | Work on those files moved off the pass (a policy loader thread, a hosts writer thread, a launch thread), plus a watchdog that restarts the service if a pass hangs for 2 minutes. |
| Request pipe | The request pipe could be wedged. | Disconnect before dispose, more instances, and handles released if creating the stream fails. |
| Edge | Edge was closed only in the console session. | The account's Edge is closed in every session. |
| Sign-in schedule | Disconnected sessions of a blocked account were ignored. | They are signed out too. |
| Agent environment | The agent's environment was filtered with a denylist. | It is now an allowlist. |
| Time zone | The time zone was cached until the service restarted. | The cache is cleared every minute. |

## Round 2 findings (all fixed)

| Area | Finding | Fix |
|---|---|---|
| Budgets | Per-creator shares counted the blockset's creator, not the account that added each item. | Per-item attribution. (It was extended to "per account and per item" on 2026-12-13.) |
| Title agent | The agent could still be starved. | A skip cache for unchanged windows, shortest title first. (It was replaced on 2026-12-13.) |
| Websites | Path case was ignored when comparing websites. | Websites compared like Edge: scheme and host ignore case, path and query don't. |
| Text handling | Some leftover case-folding inconsistencies. | Fixed. |
| Locked blocksets | A locked blockset could be renamed. | The name is frozen while locked. |
| Program matching | The short-name cache kept failures, and the lookup read folders. | A final-path lookup with no folder listing; failures aren't cached. |
| Title agent | The title-agent program file could be locked by a user. | The service holds it open. (Made restart-proof on 2026-12-13.) |
| Watchdog | It could fire after sleep or resume. | Awake-time clock, a pass-sequence check and resume handling. |
| Start-up | The last-known-good copy could overwrite a freshly loaded rules file. | Fixed. It also moved to the admin-only logs folder. |
| Hosts file | A failed write wasn't retried, and stop didn't clear the region reliably. | Fixed. |
| Kill logging | Kills that didn't happen were logged as done. | The verified kill reports whether it happened. |
| Owner lookups | File-owner lookups weren't cached. | Cached. (Moved off the enforcement pass on 2026-12-13.) |

## New tests

- **T12:** random request sequences from two accounts with invariants (nothing gets weaker), fuzzing of requests and of the pipe reader, reference models of the schedule grid, the stricter-only check and title matching, and requests racing the enforcement pass.
- **T13:** random changes to `policy.json` run through every enforcement step and request handler.
- **T14:** checks for the round 1 and 2 fixes.

All suites passed. The setup prerequisites this review added (Secondary Logon disabled, automatic time zone off) are in the [install guide](../install.md#prerequisites-once-per-computer-as-administrator).
