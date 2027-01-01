# Title agent, launch path and policy loading, 2026-10-11 to 2026-10-14

| | |
|---|---|
| **Scope** | The first versions of the service and the title agent: how the agent is launched and recognised, its environment, the per-account Edge lists, and how the service loads `policy.json` |
| **Method** | Several review passes, including one after a real incident |
| **Result** | Launch-path and injection issues fixed. A field incident led to the last-known-good copy of the rules. |

Threat model and severity scale: see the [audits index](README.md).

## Incident (2026-10-14): a typo in `policy.json` switched enforcement off

**What happened:**

1. A hand edit left `policy.json` invalid (a trailing comma). The running service kept its previous rules.
2. After the next shutdown, the service started up with the still-broken file and came up with **no rules at all**: it failed open.
3. The error message also repeated the whole file every second, filling the log in minutes and pushing out earlier history.

**Fixes:**

- A last-known-good copy of the rules is saved on every successful load and used at start-up whenever the live file is missing or invalid.
- A file known to be bad isn't parsed again until it changes.
- The logged error is truncated.

**Lesson:** after editing `policy.json`, confirm that the log says "Policy loaded", not "Policy load error". The [install guide](../install.md#step-5-update-an-existing-install) includes this check.

## Findings (fixed)

| ID | Finding | Fix |
|---|---|---|
| A1 | The agent relied on a name that a standard account could claim first, stopping the agent from running. | The agent no longer relies on it; the service is the single authority on whether the agent is running. |
| E1 | A program merely named like the agent could be mistaken for it. | The service requires the kernel-reported image path to be the admin-only install path. |
| V2 | A copy of the real agent, started by the user at normal integrity, could be mistaken for the real one. | The service also requires High integrity, which only the service can grant. |
| V1 | Settings in the user's own environment could make the High-integrity agent load the user's code at start-up. | The environment is filtered; since 2026-12-04 it is an allowlist. |
| E3 | The user could change his own per-account Edge block list in the gap between the service's re-checks. | The service locks those registry keys so the user can only read them. |
| E7 | An account name that couldn't be resolved was silently skipped. | Logged once per episode. |
| Build | A call that the in-box compiler rejects had slipped through static checks. | Fixed; every build since is compile-checked at C# 5. |

## Left open at the time

- **V3 / E2 (by design):** website blocking works through Edge's own policies and so depends on Edge, which runs as the user. Only a kernel-level network filter would remove that dependency. See the [audits index](README.md#known-limitations-current).
- **E4 (open):** blocking of `edge://` pages depends on the Edge version; check it at `edge://policy`.
- **E5 (verified):** the shutdown action did fire in the field.
- **E6 (now a prerequisite):** standard accounts must not be able to change the time zone.
- **FUS (fixed 2026-12-04):** the sign-in schedule acted on the console session only; disconnected sessions are now signed out too.
- **V4, A3, A2 (title ceiling):** window titles belong to the user's own programs, and closing a window is a request the program can refuse.
