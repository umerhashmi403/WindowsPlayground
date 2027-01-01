#!/usr/bin/env bash
# Builds CTEnforcer and runs every Mono suite. Usage: bash CTEnforcer/tests/run_all.sh [suite...]
# Needs: mono-mcs, mono-runtime, the Mono ServiceProcess / Web.Extensions / Windows.Forms libraries, xvfb.
# Works in a temporary folder; never touches the repo. T12 takes about 3 minutes.
set -uo pipefail
root=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
cp "$root"/src/* "$root"/tests/*.cs "$work"/ && cd "$work" || exit 2
[ -f policy.example.json ] && cp policy.example.json policy.json   # tests never depend on the private file
cc() { mcs -langversion:5 -nologo -warn:0 -platform:x64 "$@"; }
web=-r:System.Web.Extensions.dll; svc=-r:System.ServiceProcess.dll
ui="-r:System.Windows.Forms.dll -r:System.Drawing.dll"
cc -target:exe -out:CTEnforcer.exe $svc $web CTEnforcerService.cs CTBlocksets.cs &&
cc -target:winexe -out:CTTitleAgent.exe $web CTTitleAgent.cs CTBlocksets.cs &&
cc -target:winexe -out:CTRequest.exe $ui $web CTRequest.cs CTBlocksets.cs || { echo "BUILD FAILED"; exit 2; }
echo "build ok (C# 5)"
suites=("$@"); [ $# -eq 0 ] && suites=(T T3 T4 T6 T7 T8 T9 T10 T11 T12 T13 T14 T15 T16)
bad=0
for t in "${suites[@]}"; do
  case $t in
    T10|T11|T12|T13|T16) ref="-r:ui=CTRequest.exe" ;;
    T14|T15)             ref="-r:ui=CTRequest.exe -r:agent=CTTitleAgent.exe" ;;
    *)                   ref="-r:CTRequest.exe" ;;
  esac
  cc -out:$t.exe -r:CTEnforcer.exe $svc $web $ui $ref $t.cs || { echo "$t: DOES NOT COMPILE"; bad=1; continue; }
  args="policy.json"; case $t in T6|T7|T8|T10) args="policy.json report.txt" ;; esac
  run="run-$t"; mkdir -p "$run/reg"; cp ./*.exe policy.json "$run"/
  if (cd "$run" && MONO_REGISTRY_PATH="$PWD/reg" xvfb-run -a mono $t.exe $args > out.txt 2>&1)
  then echo "$t: ok    $(grep -E 'RESULT|round-trip' "$run/out.txt" | tail -1)"
  else echo "$t: FAIL"; grep -E 'FAIL|Exception|RESULT' "$run/out.txt" | head -20; bad=1; fi
done
exit $bad
