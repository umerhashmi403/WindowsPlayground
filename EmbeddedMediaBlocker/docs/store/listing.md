# Edge Add-ons listing text

Written for version 3.1. If the rules change, change this with them.

**Name** (from the manifest): Personal Embedded Media Blocker

**Short description** (from the manifest, 132 characters at most): Blocks YouTube embeds outside youtube.com, Drive-hosted media outside drive.google.com, images in Gmail, and Picture-in-Picture.

**Category:** Productivity

**Visibility:** Hidden

**Mature content:** No

## Description

Blocks a fixed set of embedded media:

- YouTube players embedded in other sites. Videos on youtube.com itself play normally.
- Video and files hosted on Google Drive but shown on other sites. They open normally on drive.google.com.
- Images in Gmail messages, and previews of attached images.
- Picture-in-Picture, on every site.

There is no button and nothing to set up. It works while it is installed. To stop it, turn it off or remove it on the browser's extensions page.

It is made for the author's own use, as one part of a self-control setup, and is published so that it can be installed by policy. It collects no data and makes no network requests of its own.

YouTube, Gmail and Google Drive are trademarks of Google LLC. This extension is not made by, affiliated with or endorsed by Google.

## Privacy page

**Single purpose:** Block embedded media and Picture-in-Picture.

**`declarativeNetRequest`:** Blocks a fixed list of media addresses and adds one response header. The rules ship in the package and can't change at run time.

**Host permission, `<all_urls>`:** Needed by one rule, which adds `Permissions-Policy: picture-in-picture=()` to pages to turn off Picture-in-Picture. The browser requires host access for rules that change headers. The package has no scripts, so nothing in it can read a page or a request.

**Remote code:** No.

**Data usage:** None of the listed types.

**Privacy statement, if a URL is asked for:** This extension does not collect, store, sell or send any data. It contains no scripts. Its rules are applied by the browser, which does not pass pages or requests to the extension.

## Notes for certification (private to reviewers)

The extension has no popup or options page. All of its behavior comes from the static rules in `rules.json`.

1. Open any page with an embedded YouTube player. The player doesn't load. Open youtube.com: videos play.
2. Right-click a playing video twice and choose Picture in picture, if it is offered. It doesn't start.
3. In Gmail, open a message with images. The images and attachment previews don't show.
4. Open a Google Slides presentation that contains a video from Drive. It doesn't play. The same video plays on drive.google.com.

Steps 3 and 4 need a Google account; any account shows the same result.

Package validation may warn about `excludedTopDomains`. It is a documented `declarativeNetRequest` condition, added in Chromium 145, and `minimum_chrome_version` is set to match. Earlier versions were approved with the same warnings.
