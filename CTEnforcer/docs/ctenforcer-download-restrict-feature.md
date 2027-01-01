# CTEnforcer: timed, self-imposed Edge DownloadRestrictions (built 2026-11-21, updated 2026-11-30)

A tighten-only commitment device: a listed account can impose a stricter Edge `DownloadRestrictions` for a time they choose, now or after a wait; CTEnforcer holds it and force-closes Edge to make it bite.

## Verified: how the existing Edge force-close works (read from CTEnforcerService.cs, 2026-11-21)
- **What `EnforceUserWeb` does** for each user on each tick (about 1 s):
  1. If the hive's URLBlocklist or URLAllowlist differs from the wanted set, rewrite it (plus the ACL lock).
  2. Compare the wanted BLOCK set with `_userWebPrev[user]`. If any domain is newly present, call `KillEdgeInConsoleIfUser(user)`.

  The registry write happens before the kill, in the same tick.
- **`KillEdgeInConsoleIfUser`** acts only if the active console session belongs to that user. It then calls `Process.Kill()` on every `msedge` process in that session. This is a hard kill and includes background and PWA msedge.exe processes.
- **Limits:**
  - Console session only; a background session is not killed.
  - Fires on additions only. Removals, Allow-list changes and allowed windows opening (which remove a block) do not trigger it.
  - Fires on every service (re)start for the console user, because `_userWebPrev` starts empty.
  - It is keyed off a set comparison, not off "a write happened". If the user isn't signed in when the set is computed, `_userWebPrev` is still updated, so the write at a later sign-in doesn't trigger a kill.
- **Belt and braces.** Microsoft lists "Dynamic Policy Refresh: Yes" for URLBlocklist and DownloadRestrictions, so Edge should pick up changes without the kill.

## Edge facts (Microsoft Learn)
- **DownloadRestrictions** is a REG_DWORD under `SOFTWARE\Policies\Microsoft\Edge`. Values: 0 default, 1 block dangerous, 2 block potentially dangerous, 3 block ALL, 4 block malicious. It does not cover saving the displayed page or Save as PDF. https://learn.microsoft.com/en-us/deployedge/microsoft-edge-browser-policies/downloadrestrictions
- **Microsoft-account profiles.** The DownloadRestrictions and URLBlocklist pages both say "Applies to a profile that is signed in with a Microsoft account: No". URLBlocklist has been seen working on a PC with such a profile, so DownloadRestrictions should behave the same, but verify with `edge://policy`. https://learn.microsoft.com/en-us/deployedge/microsoft-edge-browser-policies/urlblocklist
- **Strictness order** used in code, derived from the value descriptions: 4 < 1 < 2 < 3.

## Design
- **Request (since 2026-11-30).** Requests come only from the request window, over the local pipe:
  - `DOWNLOADS-<level 1-4>-<n>[m|h|d]` applies now;
  - `DOWNLOADS-<level 1-4>-<n>[m|h|d]-IN-<x>` starts in x minutes (0..99999).

  The parser is strict and rejects decimals such as "6.5h". Until 11/29 a request was an empty file in a drop folder; the drop folders are gone.
- **Requester.** The user in the requesting process's token, which must resolve to a user in `DownloadRestrict.Users`. The service serves only `C:\Program Files\CTEnforcer\CTRequest.exe`.
- **Ledger.** `HKLM\SOFTWARE\CTEnforcer\DownloadRestrict\<SID>`, values `L1..L4` = expiry (FILETIME UTC, QWORD).
  - A request only RAISES an expiry (max).
  - The effective level is the strictest level still active (the union).
  - A standard account can't shorten or cancel anything.
  - Expired values are pruned.
- **Scheduled restrictions (2026-11-30).** `...-IN-<x>` with x > 0 is stored next to L1..L4 as `P<level>-<startFt>` = endFt.
  - When the start comes, the tick promotes it: L<level> is raised to max(L, end), then the P value is deleted, so there is never a gap. Edge is then closed by the normal rise logic.
  - Per level, scheduled entries are kept merged. Overlaps become their union; past 12, the two closest are joined, which only adds time.
  - There is no cancel request.
  - `MaxDelayMinutes` is the latest start (default 1440, ceiling 99999). x = 0 is the same as an immediate request.
  - While self-set commitments are paused, promotion waits; ends are absolute times, so the result is still right.
  - An entry that ended while the service was off is simply dropped.
- **Enforcement on each tick.**
  - `HKU\<SID>\...\Edge\DownloadRestrictions` is made equal to the effective level (absent when there is none).
  - When the service has to RAISE the live value, it kills that user's Edge in the console session, but only after the write is verified, and at most once per 3 s per user. A raise happens on a new or stronger request, a promotion, a service restart, or a tampered or deleted value.
  - Expiry and de-escalation never kill Edge. A failed write never kills.
- **Edge key ACL lock.** A protected DACL is set on `...\Policies\Microsoft\Edge` itself, because the value lives on that key:
  - SYSTEM and Admins get full control; the user and OWNER RIGHTS get ReadKey;
  - the SYSTEM, Admin and user entries are inherited by new subkeys.

  It is gated by `LockUserPolicyAcl` and by `DownloadRestrict.NoEdgeKeyLock` being off. UNTESTED ON WINDOWS.
- **Clamp.** `MaxMinutes` caps a request's length (default 10080).
- **Service stop.** Stopping releases the value, as with web blocks. The ledger survives, so a restart re-imposes the remaining time. `OnStop` waits up to 3 s for an in-flight tick so it can't re-write after the clear; this also fixes the same race for web blocks.
- **Policy block.** `DownloadRestrict {Enabled, Users[], AllowedLevels[], MaxMinutes, MaxDelayMinutes, NoEdgeKeyLock}`. If the block is absent the feature is off; old policy files still load.

## Verification status
- **Done (Linux, Mono mcs `-langversion:5`).**
  - Clean compile.
  - 80 unit checks run on the real code via reflection: request parsing, strictness order, union and de-escalation, AllowedLevels, the tighten decision table, and the ledger's raise-only rule with pruning.
  - policy.json deserialises with JavaScriptSerializer.
- **2026-11-30: T9 adds 28 checks for scheduled restrictions:**
  - parsing, plus a round-trip of the window's request line;
  - scheduling;
  - promotion at the start, never shortening a longer restriction, dropping an entry missed while the service was off, and the strictest level winning;
  - per-level merging, a full queue merging, and every scheduled minute staying in force;
  - limits, delay 0 = immediate, and the window's status lines.
- **Not verified (Windows only):** the hive writes, the Edge-key ACL lock, the request pipe, the console-session kill, and Edge's actual runtime behaviour.
- **On-box checklist:**
  1. As UserA, in **My requests**, choose All downloads, Starts in 0, For 2 minutes.
  2. Check that Edge closes, `edge://policy` shows DownloadRestrictions=3, and a download is blocked.
  3. After 2 minutes, check that the value disappears.
  4. Repeat with Starts in 1 minute: nothing should change until the minute is up, then Edge closes.

## Residual / honest limits
- Edge only, not Chrome or Firefox.
- Doesn't cover Save page as or Save as PDF.
- Stopping the service (admin) releases it.
- A sub-second tamper window remains if the Edge-key lock is off or fails.
- A clock moved forward past an end erases that entry for good. This is existing L-value behaviour, and it needs clock control, which standard accounts don't have.
