# Timed pause and request channel audits, 2026-11-29 and 2026-11-30

| | |
|---|---|
| **Scope** | The administrator-set timed pause (2026-11-29). On 2026-11-30: the switch from request drop folders to a local named pipe, and the website-pause change. |
| **Method** | An independent reviewer for each change, with fixes and a re-check |
| **Result** | A standard account can't start, extend or widen a pause, and pausing fails closed. No program other than the request window can make a request. One high issue in the request window was fixed. |

Threat model and severity scale: see the [audits index](README.md).

## How the pause works

- **Starting a pause.** The Pause tab relaunches the request window elevated, so Windows asks for the administrator password. Only that elevated copy writes `HKLM\SOFTWARE\CTEnforcer\Pause`, which standard accounts can read but not write.
- **Storage.** The pause is one string value: scope bits, the time it was set, and the time it ends.
- **Limits on a pause:**
  - the service honours it only while `Pause.Enabled` is on;
  - it never runs past the set time plus `Pause.MaxMinutes`;
  - it ends if the clock goes back more than 2 minutes.
- **Ending a pause.** Any account can end it early. Since 2026-12-25 any account can also [shorten it](2026-12-25-shorten-pause-and-re-audit.md#the-new-feature).

## 2026-11-29: pause

| ID | Severity | Finding | Fix |
|---|---|---|---|
| M1 | Medium | The approval box showed requester text that the requester supplied. | It shows the session's account name from Windows, sanitised. |
| M2 | Medium | A website pause lifted the entries that protect the browser's own settings, so changes made during the pause could outlast it. | First kept in place. On 2026-11-30 the owner chose to lift them too during a website pause (accepted trade-off). |
| L1 | Low | An expired pause could come back if the clock was turned back. | Expired records are removed. A running pause keeps the latest time seen (stored, so it survives a restart) and ends if the clock goes back. |
| L2 | Low | Replacing a pause deleted the old one first, leaving a gap. | One atomic value. |
| L3 | Low | A website pause missed accounts that signed in during it. | The paused mode runs every pass. |
| L4 | Low | Ending a pause was handled after other requests. | It is handled first. |
| L5 | Low | The end time shown could drift from the one written. | A 2-minute approval window, and the time shown is the time written. |
| L6 | Low | An unguarded process check. | Wrapped. |
| M3 | Medium (open) | The request window isn't code-signed, so the Windows prompt says "Unknown publisher" for it and for any other program. | Mitigated: the window tells the administrator what to check under "Show more details" (program location and command line). AppLocker limits what a standard account can start. Signing is optional. |

The re-check found no regressions.

## 2026-11-30: request pipe and website pause

**What changed:**

- **Requests:** the drop folders were removed. Requests (`FORFEIT`, `DOWNLOADS-…`, `ENDPAUSE`, and later the temporary-block and blockset requests) now go only through the local pipe `\\.\pipe\CTEnforcer.Requests`. Each request gets a one-line answer.
- **Pipe permissions:** network access is denied; SYSTEM and Administrators have full control; signed-in users can only read and write data on an existing instance.
- **Pipe name:** the service always keeps one instance listening, creates the first one with `FILE_FLAG_FIRST_PIPE_INSTANCE`, and rejects remote clients.
- **Who is served:** only a client whose program is `C:\Program Files\CTEnforcer\CTRequest.exe`. The account is taken from that process's token.
- **Who the window talks to:** only the process the Service Control Manager reports as the CTEnforcer service.

| Severity | Finding | Fix |
|---|---|---|
| High | The request window's check that it was talking to the real service needed a right standard accounts don't have, so every request would likely have been refused. | The window compares the pipe server's process ID with the service's, as reported by the Service Control Manager. This also closes a medium finding: being in session 0 doesn't prove the server is CTEnforcer. |
| Low | The service could join a pipe created by another program. | First-instance flag and remote clients rejected. |
| Nit | The window busy-waited while the service was stopped. | A pre-check, and the wait capped at about 13 s. |

**Accepted** (every request only tightens):

- the client is identified by process ID, so the check binds to the program file rather than the code running in it;
- one client can delay other requests.

## Tests

- **T7:** 53 checks of the pause record, the clock guard, approval-box text and the report.
- **T3:** 84 round-trip checks of every request line through the service's parser.
- **Not covered:** the pipe transport itself can't run under Mono; [Step 6 of the install guide](../install.md#step-6-verify) covers it on Windows.
