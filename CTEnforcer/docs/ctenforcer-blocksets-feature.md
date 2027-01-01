# CTEnforcer blocksets (2026-12-03)

Any account can block lists of programs, window titles and websites for `UserA` and/or `UserB`. A blockset is either weekly (a 7 × 48 half-hour grid in local time, plus an optional lock-until date) or one time ("starts in x minutes, lasts y minutes", locked until it ends). While locked it can only be made stricter. An administrator can unlock it early from an elevated request window.

## Requirements

- Block chosen programs, window titles and websites, for either account or both.
- Two kinds: a weekly 7-day schedule of blocked and free slots, and a one-time block that starts in x minutes and lasts y minutes.
- Any account can make a blockset, for either account, and any account can make one stricter.
- Until a date set when it is made, nobody can loosen it without the administrator password.
- Never block programs at High integrity or above, or system-critical processes.

## Research
- Cold Turkey's user guide doesn't describe protecting system processes. It even suggests blocking some System32 programs (applicationframehost.exe, wwahost.exe) to block Store apps. Source: https://getcoldturkey.com/support/user-guide/
- Most Windows binaries are catalog-signed, so the file carries no signature that X509Certificate.CreateFromSignedFile could read. Verifying them needs WinVerifyTrust with a catalog lookup. Sources: https://learn.microsoft.com/en-us/windows/win32/secbp/understanding-pe-signatures and the WinVerifyTrust/catalog post on the Microsoft archive.
- Decision: protect by location and file owner, not by publisher.

## Design
- **Shared file `CTBlocksets.cs`.** It is built into CTEnforcer.exe, CTRequest.exe and CTTitleAgent.exe, and holds:
  - the week grid, ActiveAt, Normalize, CheckStricter, AppMatches, GlobMatch;
  - IsProtected and FileOwnerSid;
  - Sanitize.
  - Each exe has its own copy of the types, so tests reference the window assembly through an `extern alias`.
- **Ledger.** `HKLM\SOFTWARE\CTEnforcer\Blocksets`: one JSON string value per blockset (the value name is the Id, `B<FILETIME>`). Admins can write it; Users can read it.
- **Requests (pipe).**
  - `BLOCKSET-SAVE <base64 JSON of BlocksetEdit>`
  - `BLOCKSET-DELETE <id> <rev>`
  - `BLOCKSET-UNLOCK <id>`: admin only. Served only if both the held client process handle and the pipe's impersonated connection token are High integrity with an enabled Administrators group, and not SYSTEM.
  - The request line limit is 262144.
- **Rules while locked.** Users, Apps, Titles and Sites must be supersets of the old lists. The week bits must be a superset. The lock can't end sooner. Kind and one-time times are fixed. Delete is refused.
- **Limits.**
  - Per policy: MaxLockDays 365, MaxBlocksets 50 (each creating account may own at most half), MaxOnceDelayMinutes 1440, MaxOnceMinutes 10080.
  - Per blockset: 100 items per list, 40,000 characters, stored JSON up to 250,000.
  - Per account, across all blocksets: 1000 programs, 1000 titles, and websites up to 1000 minus the policy's own domains for that account (Edge reads only the first 1000 URLBlocklist entries). Ended one-time blocksets don't count. A change is refused only if it raises a total that is already over its limit.
- **Enforcement.**
  - Programs: the service stops a listed program when it runs as a listed account, checked every 1 s and logged at most once a minute. The service enables SeDebugPrivilege. If a token can't be read, the process is attributed to its session's user at Medium.
  - Websites: synthetic per-user web rules go into EnforceUserWeb. They are written in priority order (policy entries first, then locked blocksets, then the rest), capped at 1000 with a log line, and compared ignoring order.
  - Titles: published to `HKLM\SOFTWARE\CTEnforcer\LiveTitles\<account>` (REG_MULTI_SZ). The agent reads this each second. The service launches the agent when TitleBlocks or live titles exist for the console user.
- **Protection (IsProtected).** A blockset leaves a process alone if any of these hold:
  - it runs at High integrity or above, or its integrity can't be read;
  - its path can't be read;
  - it is under `%SystemRoot%` and the file owner is TrustedInstaller, SYSTEM or Administrators. Known user-writable Windows subfolders don't count, and an owner that can't be read counts as a user's file;
  - it is a CTEnforcer or Cold Turkey program name, but only under Program Files;
  - it is in CTEnforcer's or Cold Turkey's install folders, or in `Blocksets.ProtectedFolders`.
  - 8.3 short paths are expanded first.
  - The agent follows ApplicationFrameHost frames to the hosted Store app's process.
- **Pause.** PauseApps (16), PauseWeb (1) and PauseTitle (4) each pause their part of every blockset; PauseSelf (8) pauses all parts. The blockset's own clock keeps running.
- **Pruning.** One-time blocksets are removed 30 days after they end. Weekly ones are never pruned.
- **UI.**
  - Blocksets tab: a list (Now / Name / For / When / Locked until), a details box, and New / Edit (shown as "Make stricter..." when locked) / Delete / Unlock (admin).
  - BlocksetEditor:
    - name, account checkboxes, three multi-line lists;
    - weekly WeekGrid (click/drag; fixed cells drawn darker when locked) with Block/Free by time range and days;
    - lock DateTimePicker, or one time x/y.
    - It runs the same Normalize/CheckStricter checks before sending.
  - The elevated `--blockset-unlock <id>` copy shows an approval box built from the ledger, then sends the request.
  - The All-rules report has a BLOCKSETS section with [PAUSED: parts].

## Audit (independent, 12/03) and re-check
Weaknesses are described by property.
- **High:**
  - The early-unlock admin check could be satisfied by a different process than the requester. Fixed: the client handle is held, the connection token is checked as well, and SYSTEM is rejected.
  - Blockset sites could push the policy's own entries past Edge's 1000-entry limit. Fixed: priority order, a save-time budget, and the cap.
- **Medium:**
  - Tick and agent slowdowns from many large blocksets. Fixed: hash sets, change keys, incremental parsing.
  - Several "protected" conditions could be produced on purpose. Fixed: W API with a 32K buffer, the debug privilege, location-bound names, the owner check, 8.3 expansion.
  - A blockset could have stopped Cold Turkey's user-side programs. Fixed: always protected. Latent while Cold Turkey is uninstalled.
- **Low:**
  - A hand-edited bad value could break the tick. Fixed: values are sanitized, and each step has its own try/catch.
  - Store-app titles were never closed. Fixed: frame → hosted process.
  - Budgets could be used as a lever. Mitigated: limits are 1000, ended one-time blocksets aren't counted, and refusals are logged.
- **Re-check:** all fixes confirmed.
- **Still open, documented:**
  - O-50: a program that refuses inspection by the agent keeps its windows (within the title ceiling).
  - O-51: locked junk can fill the per-account budgets until its lock date.
  - O-52: renamed copies aren't matched; AppLocker is what stops them.
  - O-53: needs a Windows test ([install guide](install.md#step-6-verify), check 9).

## Tests
- T10: 103 checks (grid, validation, stricter-only, matching and protection, building, the pipe requests and ledger, enforcement helpers, limits, robustness, report).
- T11: 24 checks (the editor under Xvfb, and the window → service round-trip).
- All earlier suites pass: T 81, T3 84, T4 8, T6 15, T7 53, T8 37, T9 32.
- C# 5 compile check passes for all three exes.
