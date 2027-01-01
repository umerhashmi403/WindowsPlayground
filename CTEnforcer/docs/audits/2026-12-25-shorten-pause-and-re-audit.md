# Shorten-a-pause feature and re-audit, 2026-12-25

| | |
|---|---|
| **Scope** | The new "Shorten..." request for a running pause, and a second look at everything changed since the 2026-12-03 build: [`CTEnforcerService.cs`](../../src/CTEnforcerService.cs), [`CTTitleAgent.cs`](../../src/CTTitleAgent.cs), [`CTRequest.cs`](../../src/CTRequest.cs) and [`CTBlocksets.cs`](../../src/CTBlocksets.cs) |
| **Version audited** | The [2026-12-13](2026-12-13-full-audit.md) version plus the new feature |
| **Method** | Self-review by the author of the changes, not by independent reviewers as on 2026-12-13. Read-through, tests, and ten deliberate faults to check that the new tests notice them. |
| **Result** | Nothing found that lets a standard account loosen, cancel, shorten or delete a recorded rule, or start, lengthen or widen a pause. **1 medium, 4 low** and several nits, all fixed. |
| **Tests** | All 16 suites pass under Mono (564 checks, plus 1,500 random policy changes with no findings). Not yet tested on Windows. |

Threat model and severity scale: see the [audits index](README.md).

## The new feature

Any account can make a running pause end sooner, without the administrator password and without ending it on the spot. On the Pause tab, set "End it in" and press **Shorten...**. Making a pause longer still needs the administrator password.

| Property | How it is kept |
|---|---|
| A pause can only get shorter | The service refuses any end that isn't earlier than the current one. The pause ends at the earliest of the administrator's end, the `Pause.MaxMinutes` cap and the shortened end. |
| The administrator's record isn't changed | The shortened end is a separate value, `EndBy`, next to `State` in `HKLM\SOFTWARE\CTEnforcer\Pause`. Only administrators and the service can write there. |
| A new pause isn't affected by an old shortening | `EndBy` names the exact pause it was made for and is ignored for any other. |
| Damage fails to enforcement | An `EndBy` for the current pause that can't be read ends the pause. |
| The clock guard still works | Its mark belongs to the same pause and carries on, so turning the clock back still ends a shortened pause. |
| The window and the service agree | Both use the same code to work out the end, so every tab and the "All rules" report show the shortened time. |

The request is `SHORTENPAUSE-<n>`: end the pause in `n` minutes, from 1 to 99,999. Each accepted request is logged with the account, the new end and the old end.

## Findings

### Medium

| ID | Finding | Fix |
|---|---|---|
| M1 | The timer that stops the title agent from being restarted too often misread gaps of about 25 to 50 days as "just now". After a gap that long, the agent might not be started again for weeks, so window titles wouldn't be closed. The [2026-12-13 fixes](2026-12-13-full-audit.md) introduced this; earlier versions aren't affected. | One shared helper works out the age of a timer reading and treats such gaps as "long ago". Every timer of this kind in the service uses it. |

### Low

| ID | Finding | Fix |
|---|---|---|
| L1 | If writing the whole-PC Edge block list failed, it wasn't tried again until the list next changed. | Retried every 30 s. |
| L2 | If Edge couldn't be fully closed when a download restriction rose, the close wasn't tried again. | Retried on the next pass, until no Edge of that account is left. |
| L3 | Edge's account was checked and Edge was stopped in two separate lookups, which left a very small window in which a reused process ID could be hit. | Both use one handle to the same process. |
| L4 | Website entries were compared with full Unicode lowercasing, so a look-alike letter could count as the same entry. | Only A to Z are folded. |

### Nits (fixed)

- **Hosts errors:** a hosts file that can't be written is logged once, and once more when it works again, instead of every 30 s.
- **Administrator approval box:** when a blockset changed after the unlock was asked for, the box now says which revision was asked for.
- **Agent-rules message:** the log now says that the agent may close nothing until its rules are published.
- **Clean-up:** one unused function removed and two outdated comments corrected.

## Notes left as they are

- **Protected programs in a blockset:** naming a program that Windows won't let the service open logs a line once a minute.
- **Config guard:** if it is ever turned on, its file reads run on the enforcement pass. It's unused today.

The known limitations in the [audits index](README.md#known-limitations-current) are unchanged.

## Install changes

Rebuild and copy all three programs. `policy.json` doesn't change. The [install guide](../install.md#step-6-verify) has a Windows check for the new button (check 11).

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
| T12 (random request sequences, fuzzing, reference models, concurrency) | 18/18 |
| T13 (1,500 random policy changes) | No findings |
| T14 | 33/33 |
| T15 | 34/34 |
| **T16 (new: shortening a pause, and this audit's fixes)** | 39/39 |

- **T12** now sends shorten requests too. It checks that no request ever makes a pause later or rewrites the administrator's record. Two more seeds also passed.
- **Deliberate faults:** ten faults were put into copies of the code. T16 failed for nine at once. The tenth (L4) needed one more check, which now catches it.
- **Not covered by a test:** closing Edge (L2, L3) and the retry of a failed Edge block-list write (L1) were checked by reading only.
