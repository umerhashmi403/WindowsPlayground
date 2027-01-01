# Classifier Gate audits

Every audit of Classifier Gate, newest first. Each report lists what was found, how it was fixed and what was left open.

| Date | Report | Scope | Headline result |
|---|---|---|---|
| 2026-12-26 | [First audit](2026-12-26-first-audit.md) | The whole of version 1.0.0, its tests and its documents | Self-review. 8 high, 7 medium, 8 low and several nits, all fixed in 1.1.0. Nothing found that lets the restricted account remove, shorten or edit a commitment. |

## Threat model

The one [shared by the whole repo](../../../docs/threat-model.md): a standard account with no administrator password. For this extension it also means:

- The account can't run code in claude.ai's page or in the extension. Edge policy turns off DevTools and `javascript:` addresses.
- The account can't edit or delete Edge's files in AppData. Folder Guard protects them.
- The account can use everything claude.ai's own page offers, in any order and at any speed. It can also reload, close the browser and cut the network.

## Severity scale

| Severity | Meaning |
|---|---|
| High | A message or reply that a restriction forbids gets through, or a commitment can be loosened. |
| Medium | One part of the gate can be weakened or held up, or the gate stops something it should allow and there is no way round it until the restriction ends. |
| Low | Narrow, unlikely or self-limiting problems, or robustness bugs with little effect on enforcement. |
| Nit | Cosmetic, logging or code-quality issues. |

## How findings are written

As in the CTEnforcer audits, weaknesses are described **by property**: what could go wrong and how it was fixed, never step by step how to use it.

## Known limitations (current)

Status as of 2026-12-31, version 1.1.0. This is the only list; other documents link here.

### Not tested yet

| ID | Limitation | What settles it |
|---|---|---|
| T1 | Never run on Windows. Edge results come from Edge 159 on Linux. | The [workflow](../../../.github/workflows/claudegate.yml), once this repository is public: Edge on Windows, with settings from the registry. A store install and the rest of the setup need the PC itself: [deployment, step 5](../deployment.md#5-check-the-install). |
| T2 | Never run against the real claude.ai. Its private API and page were mapped from public descriptions and tested against a mock. A wrong map breaks sending; it doesn't open a hole unless a "harmless" pattern is too broad. | [Endpoint mapping](../endpoint-mapping.md) |
| T3 | Never run against the real classifier. How well the model judges, and whether it resists messages that argue with it, is unknown. | `tests/live/classifier-live.mjs` with a test key |
| T4 | Family Safety might filter the extension's own calls to `api.anthropic.com`. If it does, every message is blocked while restricted. | Deployment, step 5 |
| T5 | The browser that claude.ai and chatgpt.com can work on their own servers isn't blocked. During a restriction, a message asking for it on claude.ai is judged like any other, but the picture may come from a host that 1.1.0 doesn't block. | [Plan for 1.2.0](../browser-blocking.md), once the sites are recorded |

### By design or accepted

| ID | Limitation | Status |
|---|---|---|
| L1 | A reply can be read while it streams. It is hidden once the check fails, a few seconds after it ends. | By design |
| L2 | A hidden reply is still in claude.ai's own memory until the page is reloaded, so claude.ai's Copy button may still copy it. | Accepted |
| L3 | Project instructions, project files and account-wide preferences saved before a restriction reach the model without being judged. The reply check covers what comes back. | Accepted |
| L4 | Conversations from before a restriction stay readable. | By design |
| L5 | A deny reason is written by the classifier and shown to the user, so restriction text could ask it to answer questions there. Reasons are cut to 200 characters. | Accepted |
| L6 | The cap counts every restriction, so it can be filled with weak ones, which leaves no room for a strict one until one of them ends. | Accepted; raise `MaxRestrictions` if it matters |
| L7 | Features the map doesn't know are blocked while restricted: agent-style sessions, starting a project, anything claude.ai adds. | By design (fail closed) |
| L8 | If `api.anthropic.com` can't be reached, every message is blocked, and a restriction that should have ended stays until the server confirms the time. | By design (fail closed) |
| L9 | After the extension updates, open claude.ai tabs send nothing and show no conversation until reloaded. | By design (fail closed) |
| L10 | A pass opens one approved address in one tab for at most 10 seconds. In that time the network rules alone couldn't tell the approved request from another to the same address. The page gate can, and so can the body check under a policy install. | Accepted |
| L11 | The gate only covers Edge. Other browsers, apps and devices are the job of AppLocker and Family Safety. | Out of scope |
| L12 | A draft restriction is lost if the popup closes before it is committed. | Accepted |
