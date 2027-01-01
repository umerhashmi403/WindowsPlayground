# CTEnforcer

Self-binding enforcement for two Windows standard accounts (`UserA` and `UserB` in the example policy).

**It can sign accounts out and power the PC off.** Keep an administrator account that isn't in `BlockedUsers`, and keep its password within reach.

- **CTEnforcer.exe**: a LocalSystem service. It runs the sign-in schedule, per-account Edge site blocking, Saturday forfeits, temporary blocks, blocksets, the timed download restriction and the timed pause, and it launches the title agent.
- **CTTitleAgent.exe**: runs at High integrity in the signed-in session and closes windows whose titles match the rules.
- **CTRequest.exe**: the request window, and the only way to make requests. It talks to the service over a local pipe.
- **CTBlocksets.cs**: the blockset rules, compiled into all three programs.

**Version:** 25 December 2026. This is the 3 December build with blocksets, plus the 4 and 13 December fixes, the "Shorten..." button for a running pause, and the 25 December audit fixes. Audit results are in [`docs/audits/`](docs/audits/README.md).

## Layout

| Path | What |
|---|---|
| `src/` | The four C# sources and `policy.example.json` (the rules, with placeholder sites and hours) |
| `tests/` | `run_all.sh`, the Mono test suites (T, T3, T4, T6–T16) and screenshot harnesses |
| [`docs/install.md`](docs/install.md) | Prerequisites, build, install, update, verify and uninstall |
| [`docs/audits/`](docs/audits/README.md) | Every audit and code review (October to December 2026): findings, fixes, known limitations, test results |
| `docs/ctenforcer-*-feature.md` | Design notes: blocksets, temporary blocks, download restriction |
| `docs/screenshots/` | The Blocksets tab, the blockset editor and the Pause tab (rendered on Linux) |

## Build (Windows, administrator Command Prompt)

The sources are C# 5 only, for the compiler built into .NET Framework 4.8. Copy the four sources into one folder, copy `policy.example.json` there as `policy.json`, and put your own accounts, sites and hours in it. `src/policy.json` is git-ignored, so a real one can't be committed by accident. Then, from that folder:

```
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe
"%CSC%" /nologo /target:exe /platform:x64 /out:CTEnforcer.exe /reference:System.ServiceProcess.dll /reference:System.Web.Extensions.dll CTEnforcerService.cs CTBlocksets.cs
"%CSC%" /nologo /target:winexe /platform:x64 /out:CTTitleAgent.exe /reference:System.Web.Extensions.dll CTTitleAgent.cs CTBlocksets.cs
"%CSC%" /nologo /target:winexe /platform:x64 /out:CTRequest.exe /reference:System.Windows.Forms.dll /reference:System.Drawing.dll /reference:System.Web.Extensions.dll CTRequest.cs CTBlocksets.cs
```

For prerequisites, install, update, verification and uninstall, see the [install guide](docs/install.md).

## Tests

```
bash CTEnforcer/tests/run_all.sh            # every suite, about 5 minutes
bash CTEnforcer/tests/run_all.sh T6 T10     # only these
```

The tests run on Linux under Mono, with `policy.example.json`. On Ubuntu 24.04 they need `mono-mcs mono-runtime libmono-system-serviceprocess4.0-cil libmono-system-web-extensions4.0-cil libmono-system-windows-forms4.0-cil xvfb`. The script compiles everything as C# 5 in a temporary folder.

Each suite is a standalone C# 5 program that loads the built programs by reflection and uses `MONO_REGISTRY_PATH` in place of the Windows registry.

**Last run:** 31 December 2026: 564 of 564 checks pass, and 400 random policy changes (T13) gave no findings. For more of them, give T13 a seed and a number of rounds.

**On Windows:** earlier builds have run on a PC, but no Windows results are recorded for the builds from 3 December 2026 on (O-53 in the [audits index](docs/audits/README.md#known-limitations-current)). [Step 6 of the install guide](docs/install.md#step-6-verify) is the Windows checklist.
