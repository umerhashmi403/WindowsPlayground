#!/bin/sh
# Builds the zip to upload to Microsoft Partner Center (Edge Add-ons).
#   sh tools/package.sh
# Writes dist/docs-image-blocker-<version>.zip with manifest.json at the root.
# Leaves out _metadata, which the browser adds when the folder is loaded unpacked.
set -eu
root=$(cd "$(dirname "$0")/.." && pwd)
version=$(node -p "require('$root/extension/manifest.json').version")
if node -e "process.exit('key' in require('$root/extension/manifest.json') ? 0 : 1)"; then
  echo 'manifest.json has a "key" field; remove it before uploading.' >&2
  exit 1
fi
mkdir -p "$root/dist"
out="$root/dist/docs-image-blocker-$version.zip"
rm -f "$out"
(cd "$root/extension" && zip -q -r -X "$out" . -x '.*' '_metadata/*')
echo "Wrote $out"
