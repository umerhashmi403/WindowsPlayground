# Full audit, 2026-12-13

| | |
|---|---|
| **Scope** | The whole code base: [`CTEnforcerService.cs`](../../src/CTEnforcerService.cs), [`CTTitleAgent.cs`](../../src/CTTitleAgent.cs), [`CTRequest.cs`](../../src/CTRequest.cs) and [`CTBlocksets.cs`](../../src/CTBlocksets.cs) |
| **Version audited** | The 2026-12-03 blocksets build with the [2026-12-04 review](2026-12-04-code-review.md) fixes |
| **Method** | Two independent reviewers (one for the service, one for blocksets, the title agent and the request window), plus a check of the 2026-12-04 fixes. All findings were fixed and tested, then both reviewers re-checked the fixes. |
| **Result** | Nothing found that lets a standard account loosen, cancel, shorten or delete a recorded rule. **1 high, 5 medium, 8 low** and several nits, all fixed. |
| **Tests** | All 15 suites pass under Mono (524 checks, plus 1,500 random policy changes with no findings). Not yet tested on Windows. |

Threat model and severity scale: see the [audits index](README.md).

## Summary

- **Rules can't be loosened.** The request parsing, the ledgers (forfeits, temporary blocks, download restrictions, pause) and the rule that a locked blockset can only get stricter all held up.
- **The one high finding** was a way to hold up enforcement as a whole.
- **The medium findings** concerned the title agent (four) and closing Edge (one).

## The 2026-12-04 fixes

Most were confirmed as working. Four needed more work, and all four are fixed below (H1, M2–M4 and the low findings):

- **The agent-program hold** didn't survive a restart.
- **Per-account budget shares** didn't account for adding an account to someone else's blockset.
- **The title agent's skip cache and time budget** could be defeated.
- **Website comparison and the invisible-character check** each had a narrow gap.

## Findings

### High

| ID | Finding | Fix |
|---|---|---|
| H1 | A standard account could hold up the service's 1-second enforcement pass indefinitely, using a file that standard accounts are allowed to open. While held, no rule was enforced, the sign-in schedule included, and an automatic restart didn't cure it. | The pass no longer opens any file a standard account can hold. File-owner lookups run on their own thread, and a program whose owner isn't known yet is left alone. The sign-in schedule now runs first in every pass. |

### Medium

| ID | Finding | Fix |
|---|---|---|
| M1 | The title agent could be frozen the same way, by a file it opened while judging a window. | Its owner lookups no longer wait. It reads a program's full path name through a handle that can't be made to wait, and leaves the window open if that fails. |
| M2 | A change to the blockset title patterns could go unseen by the agent, which kept matching the old list. | Changes are detected exactly, and the matching list is always rebuilt together with the stored one. |
| M3 | With enough windows whose titles kept changing, or that kept being re-created, a window that should have been closed might never be checked. | The window in front is always checked, even past the time budget. The others are checked in the order they started waiting, so every window is reached within a few passes. |
| M4 | If `policy.json` couldn't be read, the agent ran without the administrator's title rules and without the protected-folder list. | The agent no longer reads `policy.json` at all. The service publishes those rules under `HKLM\SOFTWARE\CTEnforcer\AgentRules`, which only administrators can write, and the agent closes nothing until they are there. |
| M5 | An Edge window whose process details couldn't be read wasn't closed when a block began, and the close wasn't tried again. | Such an Edge counts as belonging to its session's account. The new block isn't recorded until no Edge of that account is left running, so the close is retried. |

### Low

| ID | Finding | Fix |
|---|---|---|
| L1 | The service took its hold on the title-agent program only once, at start, with an open that could wait. | The hold is taken in the background and retried, and the watchdog starts first. |
| L2 | The watchdog's resume timer wrapped around after about 25 days without sleep, which could switch the watchdog off. | 64-bit timer in awake time. |
| L3 | A blockset could stop a different process that had reused the checked process's ID. | Checking and stopping use one handle to the same process. |
| L4 | Text from a request could add fake lines to the service log. | Control and invisible characters are escaped. |
| L5 | Adding an account to someone else's blockset charged its items to the other account's budget share. | Shares are counted per account and per item, charged to whoever added them. |
| L6 | A website entry containing `://` later in its path was compared without regard to the path's case. | A scheme is recognised only at the start of an entry. |
| L7 | Invisible or unassigned characters outside the basic Unicode plane were accepted in names and items. | Whole characters are checked. Invisible selectors are refused, except the emoji-style selector after a non-ASCII character. |
| L8 | Repeatedly re-saving a locked blockset could stop an administrator's unlock from ever matching the revision it approved. | An unlock applies to any revision saved since the current lock began; while locked, a blockset can only get stricter. |

### Nits (fixed)

- **Quotation marks:** names, titles and websites can no longer contain them, curly and full-width ones included.
- **Agent log:** it escapes all control characters.
- **Edge lists:** they are compared exactly, path case included.
- **Hosts-file retries:** at most every 30 s.
- **Signing in:** an account's Edge is closed once at sign-in if blocks are in force.
- **Rule updates:** the agent pauses while its rules are being replaced.

## Notes left as they are

- **Config guard:** if it is ever turned on, its file reads run on the enforcement pass. It's unused today.
- **Edge close retries:** after a download restriction rises, the Edge close isn't retried. Edge applies that policy live anyway.
- **Process ID reuse:** Edge and title-agent processes are stopped by process ID after separate lookups, which leaves a very small window in which a reused ID could be hit.
- **Larger stored blocksets:** per-account attribution roughly doubles the stored size of a two-account blockset, so near the size cap a stricter edit could be refused.
- **Admin approval box:** it shows the current revision, which can be newer than the one on the Windows prompt when only stricter changes happened in between.
- **Hosts errors:** while a hosts write keeps failing, the error is logged every 30 s.

New or changed known limitations (O-50, O-54, O-55) are in the [audits index](README.md#known-limitations-current).

## Install changes

Rebuild and copy all three programs. The [install guide](../install.md) has:

- a check that a new `policy.json` has loaded;
- a check that the title agent received its rules.

## Verification

All suites were run under Mono on Linux. See [`tests/`](../../tests/) and the [README](../../README.md#tests).

| Suite | Result |
|---|---|
| C# 5 compile, all three programs | OK |
| T | 81/81 |
| T3 | 84/84 |
| T4 | 8/8 |
| T6 | 15/15 |
| T7 | 53/53 |
| T8 | 37/37 |
| T9 | 32/32 |
| T10 | 106/106 |
| T11 | 24/24 |
| T12 (random request sequences, fuzzing, reference models, concurrency) | 17/17 |
| T13 (1,500 random policy changes) | No findings |
| T14 | 33/33 |
| **T15 (new, this audit's fixes)** | 34/34 |

- **T10:** updated for the new unlock rule.
- **T14:** lost two checks, because the agent no longer reads `policy.json`.
- **T12:** one concurrency check could fail under load because of a race in Mono's registry emulator, inside the test's own read; the older code shows it too. The test now retries that read.
