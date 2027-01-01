# CTEnforcer security audits

Every audit and code review of CTEnforcer, newest first. Each report lists what was found, how it was fixed, and what was left open, so the current state of the code can be traced back to the review that shaped it.

## Audits

| Date | Report | Scope | Headline result |
|---|---|---|---|
| 2026-12-25 | [Shorten-a-pause feature and re-audit](2026-12-25-shorten-pause-and-re-audit.md) | New feature, and everything changed since 2026-12-03 | Self-review. 1 medium, 4 low and several nits, all fixed. Nothing found that loosens a recorded rule or lengthens a pause. |
| 2026-12-13 | [Full audit](2026-12-13-full-audit.md) | Whole code base | 1 high, 5 medium, 8 low and several nits found; all fixed and re-checked. Nothing found that loosens a recorded rule. |
| 2026-12-04 | [Code review](2026-12-04-code-review.md) | Whole code base | Many ways a program could slip past enforcement, or enforcement could be held up; all fixed. Nothing found that loosens a recorded rule. |
| 2026-12-03 | [Blocksets](2026-12-03-blocksets.md) | Blocksets feature | 2 high, 3 medium, 3 low; fixed or mitigated. |
| 2026-11-29 / 11-30 | [Timed pause and request channel](2026-11-29-pause-and-request-channel.md) | Pause, request pipe | A standard account can't start, extend or widen a pause. One high issue in the request window fixed. |
| 2026-11-21 | [Request files, logging and Edge downloads](2026-11-21-request-files-and-logging.md) | Request drop folders (since removed), logging, download restriction | 4 high issues fixed; the drop folders were removed entirely on 2026-11-30. |
| 2026-10-11 to 10-14 | [Title agent, launch path and policy loading](2026-10-14-title-agent-and-policy-loading.md) | Title agent, service start-up | A field incident (a typo in `policy.json` switched enforcement off) led to the last-known-good copy. |

Two feature notes also record smaller reviews:

- [Scheduled download restrictions](../ctenforcer-download-restrict-feature.md) (2026-11-30): no standard account can cancel, shorten or delay a scheduled restriction. The review led to keeping ended restrictions for 30 days, to guard against clock changes.
- [Temporary sign-in block](../ctenforcer-temp-block-feature.md) (2026-11-30).

## Threat model

Shared by the whole repo: see [`docs/threat-model.md`](../../../docs/threat-model.md). In short, the adversary is a standard account with no administrator password. Findings are described by property, never as steps.

## Severity scale

| Severity | Meaning |
|---|---|
| High | A standard account can stop, loosen or bypass enforcement of a recorded rule, or make the service act against something it must protect. |
| Medium | A standard account can weaken one part of enforcement, such as title blocking or closing Edge, or hold it up for a while. |
| Low | Narrow, unlikely or self-limiting problems, or robustness bugs with little security impact. |
| Nit | Cosmetic, logging or code-quality issues. |

## Known limitations (current)

Status as of the 25 December 2026 build. IDs match the reports that raised them.

| ID | Limitation | Status |
|---|---|---|
| Title ceiling | Window titles belong to the user's own programs, and closing a window is a request the program can refuse. Title blocking is a strong enforcer on a weak signal; where possible, block the capability (a website, a program) instead. | By design |
| O-50 | A program that refuses inspection by the title agent keeps its windows open, and Edge is no exception. A possible fix: the service tells the agent which processes to leave alone. | Open (within the title ceiling) |
| O-55 | The title agent can be kept from starting, which stops title blocking. Other rules are unaffected. A frozen agent isn't reported in the log yet either. | Open (within the title ceiling) |
| O-54 | A standard account can delay a new `policy.json` from loading until it signs out or the PC restarts. The rules already loaded stay in force, and the log says so after 2 minutes, so always check that new rules have loaded ([install guide, Step 5](../install.md#step-5-update-an-existing-install)). | Open |
| File owners | The service looks up the owners of files one at a time. While one lookup is held up, programs under the Windows folder whose owner isn't known yet are left running, and the log says so. | Open |
| Web | Website blocking works through Edge's own policies, so it depends on Edge, which runs as the user. Other browsers are kept out by AppLocker. Only a kernel-level network filter would remove the dependency. | By design |
| O-52 | A renamed copy of a blocked program isn't matched; AppLocker is what stops it from running. | By design |
| O-40 to O-42 | Edge download hardening is outside this code. Windows' own virtual printers aren't covered by Edge's printing restriction, three further Edge settings are recommended, and dragging files out of Edge is untested. See the [2026-11-21 report](2026-11-21-request-files-and-logging.md). | Setup recommendation |
| M3 | The programs aren't code-signed, so the Windows elevation prompt says "Unknown publisher". The guide says what to check in "Show more details" before typing the password. | Open (signing optional) |
| Pause | A website pause lifts every website entry, browser pages included, so changes made on those pages during a pause can outlast it. | Accepted by design |
| Channel | A program that keeps the request connection busy can delay other requests (never enforcement). | Accepted |
| O-53 | No Windows results are recorded for the builds from 3 December 2026 on; their results come from Mono on Linux. Earlier builds did run on a Windows PC: the [October report](2026-10-14-title-agent-and-policy-loading.md) covers an incident there, and website blocking and the shutdown action were seen working. [Step 6 of the install guide](../install.md#step-6-verify) lists the Windows checks. | Pending |
