# Edge Add-ons listing text

**Name** (from the manifest): Inserted Image Blocker for Google Docs™

**Short description** (from the manifest): Hides images and drawings inserted in Google Docs™ documents. Menus and icons stay visible. Not affiliated with Google.

**Category:** Productivity

**Visibility:** Hidden

**Mature content:** No

## Description

Inserted Image Blocker hides the pictures in Google Docs™ documents so you can work with the text alone. A grey box takes each picture's place, so the layout doesn't move.

What it hides: images, drawings, charts and diagrams placed in a document, in the editor and in the preview, published and mobile views.

What stays visible: menus, toolbar icons, smart chips, equations, tables and comment photos. Google Slides™ presentations are not changed.

Limitations: pictures can still appear in the Insert > Image search panels, in the drawing editor, in document thumbnails, in print preview and in downloaded files.

There is no button and nothing to set up. It works on every Google Docs document while it is installed. To stop it, turn it off or remove it on the browser's extensions page.

It collects no data and makes no network requests of its own.

Google Docs and Google Slides are trademarks of Google LLC. This extension is not made by, affiliated with or endorsed by Google.

## Privacy page

**Single purpose:** Hide images and drawings inserted in Google Docs documents.

**`declarativeNetRequest`:** Blocks the addresses that Google Docs loads inserted images from, or answers them with a blank pixel. The rules are fixed and ship in the package.

**Host permission, `https://docs.google.com/*`:** Needed to swap an image for a blank pixel, and to run on document pages the script and stylesheet that cover pasted images and drawings.

**Remote code:** No.

**Data usage:** None of the listed types.

**Privacy statement, if a URL is asked for** (link this page on GitHub): This extension does not collect, store, sell or send any data. It runs only on docs.google.com. To decide what to cover, it looks at the addresses of images on the page, inside the browser, and keeps no record of them.

## Notes for certification (private to reviewers)

The extension has no popup or options page. It acts on Google Docs pages.

1. Open this document, which needs no sign-in: `<LINK TO YOUR TEST DOCUMENT>`
2. The image in it is replaced by a grey box, which may carry a warning triangle that Google Docs draws itself. The text, toolbar and menus look normal.
3. Turn the extension off and reload: the image appears.

`rules.json` contains one base64 string. It is a 1×1 transparent PNG, shown in place of blocked images. No code is obfuscated or loaded remotely.
