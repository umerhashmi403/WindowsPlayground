# Request files, logging and Edge downloads audit, 2026-11-21

| | |
|---|---|
| **Scope** | The first request window, request drop folders, logging, and the new timed Edge download restriction |
| **Method** | Two independent reviewers, fixes, and a second round |
| **Result** | 4 high findings and 20+ lower ones fixed. The drop folders were later removed entirely (2026-11-30), so the drop-folder findings are now historical. |
| **Design notes** | [Download restriction feature note](../ctenforcer-download-restrict-feature.md) |

Threat model and severity scale: see the [audits index](README.md).

## High findings (fixed)

| ID | Finding | Fix |
|---|---|---|
| A-01 | Through the request drop folders, a standard account could gain write access to folders it shouldn't. Two reviewers found this independently. | Folders created admin-only, then opened to users in a narrow, non-inheriting way; unsafe folders set aside rather than deleted; the root checked on every pass. **Superseded:** the drop folders were removed on 2026-11-30. |
| A-02 | Request files a user created were opened on the single enforcement pass and could stall all enforcement. | A background request worker. (Requests now come only through the pipe, on their own thread.) |
| A-19 / A-20 | The first fix for A-01 still let SYSTEM act on a tree the user controlled. | Reworked as above; also superseded by the removal. |
| A-25 | Log writes shared a lock with the enforcement pass, and the log was readable by users, so the pass could be stalled again. | Queued logging on a dedicated thread, and an admin-only log folder. |

## Other findings (fixed)

| ID | Finding |
|---|---|
| A-03 | A registry value could be mistaken for an internal marker. |
| A-04 | A pass already running at service stop could re-apply blocks after they were cleared. |
| A-05 | Throttles used local time and could stall on a time-zone or daylight-saving change (now UTC). |
| A-06, A-24, A-26 | A flood of requests could fill the log; rejected and accepted requests now have separate hourly budgets. |
| A-08, A-22 | An account removed from the download-restriction list kept its restriction; a name that briefly failed to resolve could lift one. |
| A-11 | A folder whose name merely started like the Windows folder counted as part of Windows, exempting its programs from app blocking. |
| A-12 | The agent's log could grow without limit. |
| A-17 | Forfeit dates depended on the user's date format. |
| A-30 | Schedule windows that span midnight are now checked against the day they start. |
| A-31 | The request window could misreport a request's result. |
| A-07, A-10, A-15, A-23, A-27, A-28, A-29 | Drop-folder handling details (superseded by the removal). |
| A-14, A-18 | Comments. |

## Not changed at the time

All of these have since been dealt with:

- **O-43 (agent environment denylist):** replaced by an allowlist on 2026-12-04.
- **O-44 (no watchdog):** added on 2026-12-04.
- **O-01 (sign-in schedule acted on the console session only):** disconnected sessions are signed out since 2026-12-04.
- **Time-zone right:** now a setup prerequisite.
- **O-05 (unknown keys in `policy.json` are ignored silently)** and **O-06 (an empty policy replaces the last-known-good copy):** unchanged, both low.
- **A-09:** an administrator-set per-account `DownloadRestrictions` value is removed while no restriction is active; the service owns that value.
- **O-17:** website blocking covers Edge only.

## Edge download hardening (setup recommendations)

A download restriction covers downloads only. Edge has other ways to save a page or a file, and most have a policy of their own: file dialogs, Save as PDF, saving to OneDrive, Web Capture and DevTools. Three more things to know, all of them setup items rather than code:

- **O-40:** Windows' own virtual printers (Microsoft Print to PDF, the XPS writer) count as local printers, so Edge's PDF-printing restriction doesn't cover them. Remove those printers, or restrict local printing if it isn't needed.
- **O-41:** three further Edge settings are recommended: `DefaultFileSystemWriteGuardSetting = 2`, `EdgeEDropEnabled = 0` and `InternetExplorerIntegrationLevel = 0`.
- **O-42:** dragging images or links out of Edge hasn't been tested against the download restriction.

## Tests

- **Compile:** C# 5 compile of the service, agent and window.
- **Unit checks:** 81 + 7 + 84 + 8.
- **Policy loading:** `policy.json` deserialisation.
- **Window:** rendered under Xvfb.
