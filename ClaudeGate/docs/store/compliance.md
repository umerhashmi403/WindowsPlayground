# Edge Add-ons compliance review

Version 1.1.0, reviewed 26 December 2026 against Microsoft's [developer policies](https://learn.microsoft.com/en-us/legal/microsoft-edge/extensions/developer-policies) and [publishing requirements](https://learn.microsoft.com/en-us/microsoft-edge/extensions-chromium/publish/publish-extension). Policy numbers follow the fuller review of [DocsImageBlocker](../../../DocsImageBlocker/docs/store/compliance.md), done the same day; section 1.5 was looked up again for this extension, through search excerpts and not the full page.

**Result:** no policy found that it breaks, after the two changes below. Four things are left for the publisher. This is a self-review: Microsoft's certification team decides.

## Before submitting

1. **Give the privacy policy's public address** ([`privacy-policy.md`](../privacy-policy.md) on GitHub, once this repository is public). It is required, because message text leaves the device.
2. **Put a temporary API key** with a small spend limit in the certification notes in [`listing.md`](listing.md), and revoke it after review. Reviewers can't test without one. They also need their own claude.ai account; say so if Partner Center asks for sign-in details.
3. **Check the gate on the real claude.ai** ([endpoint mapping](../endpoint-mapping.md)). A reviewer whose messages can't be sent will fail it.

4. **Finish [blocking the browser](../browser-blocking.md) first.** It adds chatgpt.com to the extension's access and widens its single purpose, so this review has to be repeated for 1.2.0.

## Changed because of this review

| Change | Reason |
|---|---|
| The screen where a restriction is committed now says that messages, earlier turns and replies are sent to Anthropic's API, and that the log keeps them. Typing the phrase is the consent. | Policy 1.5: users' data may go to a third party only after they opt in, and only for a feature that says so prominently |
| Name: "Classifier Gate for claude.ai" → "Classifier Gate" | Anthropic has [trademark guidelines](https://www.anthropic.com/legal/trademark-guidelines), which couldn't be read for this review. Leaving its product out of the name avoids the question, and changing a name after publishing is harder. The description still says what it works with. |

## Policy by policy

Policies that can't apply (payments, ads, notifications and so on) are left out.

| Policy | Status | Basis |
|---|---|---|
| 1.1.1 Single purpose | Meets | Checks what is sent on claude.ai against the user's own restrictions |
| 1.1.2 Accurate description, distinct name and icon | Meets | Original icon. The listing says "not made by, affiliated with or endorsed by Anthropic". |
| 1.1.3 Fully functional | Pending step 3 | Passes every test against a mock |
| 1.1.7 No obfuscation | Meets | Plain, commented source, no build step |
| 1.1.8 Browser settings | Meets | Changes none |
| 1.2, 1.6 Minimum permissions | Likely | Each one is justified in `listing.md`. `webRequestBlocking` is the one that may be questioned, since it only works under a policy install. It can be removed without losing the gate ([deployment, step 3](../deployment.md#3-publish-to-edge-add-ons-as-hidden)). |
| 1.2.1 Remote code | Meets | None. The API's answers are read as data. |
| 1.2.3 Dependencies disclosed | Meets | The listing says that it needs an Anthropic API key |
| 1.2.4 Updates through the store only | Meets | No `update_url` in the manifest |
| 1.3 Testable | Needs step 2 | Notes and steps are written; the key is missing |
| 1.5 Personal information | Meets, with step 1 | Consent at commit, a privacy policy, HTTPS only, and nothing sent while no restriction is active |
| 1.7 Localization | Meets | English only, and declares no other language |
| 2.2 Names, logos, third-party content | Meets | Original artwork, no affiliation claimed |

A restriction can't be withdrawn once it is committed. That is the purpose of the extension, and the listing, the commit screen and the privacy policy all say it. The user can always remove the extension, unless an administrator has force-installed it.
