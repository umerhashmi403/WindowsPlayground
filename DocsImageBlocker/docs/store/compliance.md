# Edge Add-ons compliance review

Version 1.0.1, reviewed 26 December 2026 against Microsoft's [developer policies](https://learn.microsoft.com/legal/microsoft-edge/extensions/developer-policies) (last updated 24 July 2026) and [publishing requirements](https://learn.microsoft.com/en-us/microsoft-edge/extensions-chromium/publish/publish-extension) (last updated 12 August 2026), both read from copies saved on 13 December 2026.

**Result:** no policy found that it breaks, after the three changes below. Two things are left for the publisher to do. This is a self-review: Microsoft's certification team decides, and the policies can change, so check the dates on both pages before submitting.

## Before submitting

1. **Make a test document.** Create a Google Doc with a few lines of text and one image, share it as "Anyone with the link: Viewer", and put its link in the certification notes in [`listing.md`](listing.md). Policy 1.3 asks for everything a reviewer needs, and a shared link saves them signing in to Google.
2. **Try it signed in, on Windows.** Load the folder unpacked, open a document you can edit, paste an image and insert one. Both should turn into grey boxes. Automated tests cover Edge on Linux, signed out, with pasting simulated.

## Changed because of this review

| Change | Reason |
|---|---|
| Name: "Docs Image Blocker" → "Inserted Image Blocker for Google Docs™" | Google allows its product names in a title only after "for" or similar, with ™ ([branding guidelines](https://developers.google.com/workspace/marketplace/terms/branding), written for its own marketplace and used here as the nearest guide). "Docs" alone at the front reads like a Google product. |
| Icon: page on blue → text lines and a solid box on teal | The first one resembled the Google Docs icon. Policy 1.1.2 rules out look-alikes, and Google rules out modified versions of its logos. |
| Host access to `*.googleusercontent.com` removed | Policies 1.2 and 1.6 allow only necessary permissions. It was needed only to leave a grey box, not to block. Images at that address are still blocked; in the published view they leave no box. |

## Policy by policy

Policies that can't apply (payments, ads, notifications, gambling, adult content and so on) are left out.

| Policy | Status | Basis |
|---|---|---|
| 1.1.1 Single purpose | Meets | Hides images inserted in Google Docs, nothing else |
| 1.1.2 Accurate description, distinct name and icon | Meets | The listing states what stays visible and that there is no on/off control. It names no other browser. |
| 1.1.3 Fully functional | Meets, pending step 2 | 29 of 29 tests pass in Edge 159 |
| 1.1.6 Stability | Meets | Docs tries a blocked image three times and stops. No page errors or dialogs. |
| 1.1.7 No obfuscation | Meets | Plain, commented source. The one encoded string, in `rules.json`, is a 1×1 transparent PNG; the certification notes say so. |
| 1.1.8 Browser settings | Meets | Changes none |
| 1.2, 1.6 Minimum permissions | Meets | Two, justified in `listing.md`. Network rules ship in the package and none are added at run time. |
| 1.2.1 Remote code | Meets | None. No network requests of its own. |
| 1.2.3 Dependencies disclosed | Meets | The name and description say it is for Google Docs |
| 1.2.4 Updates through the store only | Meets | No `update_url` in the manifest |
| 1.3 Testable | Needs step 1 | Notes are written; the link is missing |
| 1.4.1 Compatibility | Meets on desktop | Edge 111 or later. Not tested on Edge for Android. |
| 1.5 Personal information | Meets | Collects, stores and sends nothing, so no privacy policy is required. A statement is in `listing.md` in case Partner Center asks for one. |
| 1.7 Localization | Meets | English only, and declares no other language |
| 2.2 Names, logos, third-party content | Meets | Original artwork, Google's trademark attributed, no affiliation claimed |

## Package and listing requirements

| Item | Requirement | Here |
|---|---|---|
| Package | Zip with the manifest and its files | `tools/package.ps1`. Leaves out `_metadata`, which the browser adds to unpacked folders. |
| Description | 250 to 10,000 characters | In `listing.md` |
| Logo | Square, 300×300 recommended, 128×128 minimum | `logo300.png` |
| Screenshots, promotional tiles, search terms | Optional | Skipped: a Hidden listing isn't shown in search. If you add screenshots, use your own document, not someone else's. |
| Review time | Up to seven business days | |

Force-installing it through Edge policy is an administrator feature that the store doesn't restrict. It doesn't change anything in this review.
