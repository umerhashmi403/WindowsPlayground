# EdgeGuard

A Windows kernel driver that refuses to start Microsoft Edge (`msedge.exe`) when its command line carries a switch that turns off or sidesteps its extensions.

EdgeGuard is a self-binding tool: an administrator installs it so that the machine's standard accounts can't launch Edge in a way that leaves its extensions, and the controls they enforce, behind. It works alongside Edge's enterprise policies, acting at process creation, before Edge has read any policy.

**Version:** 1 September 2026 build (Debug | x64), built and tested by the author on Windows. `EdgeGuard.c` is byte-for-byte the shipped source.

## Layout

| Path | What |
|---|---|
| `EdgeGuard.c` | The whole driver, about 200 lines |
| `EdgeGuard.inf` | Install file. As shipped, except that the provider name is now generic |
| `EdgeGuard.vcxproj`, `EdgeGuard.vcxproj.filters`, `EdgeGuard.slnx` | Visual Studio / WDK project |
| `.gitignore` | Keeps build output, signing material and per-user settings out of the repo |

## How it works

1. At load, the driver registers a process-creation callback with `PsSetCreateProcessNotifyRoutineEx`. Windows calls it at `PASSIVE_LEVEL` for each new process, before the process runs.
2. Processes whose image path doesn't contain `msedge.exe` are left alone. This is the cheapest check, so almost every process stops here.
3. Edge's own child processes (renderer, GPU, utility and so on) are recognized by their process-type switch, matched only at the start of a command-line token, and left alone. They inherit the browser's switches, so refusing them would break Edge.
4. For a top-level Edge launch, the command line is checked, ignoring case, against the block list. On a match the driver sets the creation status to `STATUS_ACCESS_DENIED`: Windows ends the process before it runs, and the shell shows an access-denied message. The driver logs the switch and the full command line with `DbgPrint`.

### Block list

| Entry | What the switch does |
|---|---|
| `disable-extensions` | Starts Edge with extensions off (also covers `--disable-extensions-except=`) |
| `load-extension` | Loads an unpacked extension from disk |
| `remote-debugging` | Lets another program drive the browser |
| `headless` | Runs Edge without a window |
| `profile-directory` | Opens a different profile, which starts with default settings |
| `inprivate` | Opens an InPrivate window. Edge policy also turns this off; the entry is a second layer |

`--user-data-dir` is deliberately not on the list: Edge's `UserDataDir` policy overrides it on Windows.

Entries are matched as substrings of the whole command line, not as parsed switches. That catches every spelling (`-x`, `--x`, `--x=value`, quoted) at the cost of sometimes refusing a launch whose arguments merely contain one of the words. The comment above `gBlockedFlags` in the source explains the trade-off. The list is compiled in, so changing it means rebuilding.

## Kernel safety

The driver is kept small so that it has very little room to fail:

- **Clean unload.** `EgUnload` removes the callback before the driver leaves memory, and Windows waits for any callback still running before the removal returns. The callback never removes itself.
- **No resources.** No memory allocation, locks, threads, work items, or file or registry I/O. Each call does bounded string comparisons and at most one field write.
- **Bounded reads.** String checks read only within each `UNICODE_STRING`'s stated length and never assume a terminating NUL. A missing string counts as no match.
- **Clean load failure.** If registration fails, `DriverEntry` returns the error and nothing stays registered.
- **Not in the boot path.** The INF installs the service as demand-start (`StartType=3`), so a faulty build can't stop Windows from booting.

## Build

Visual Studio with the Windows Driver Kit. Open `EdgeGuard.slnx` and build **Debug | x64**, the configuration that was shipped and tested.

- `PsSetCreateProcessNotifyRoutineEx` only accepts a callback from an image linked with `/INTEGRITYCHECK`; without it, registration returns `STATUS_ACCESS_DENIED` and the driver doesn't load. The project sets this flag for **Debug | x64** and **Release | x64** (Release added 14 December 2026; that build hasn't been tested yet). The ARM64 configurations don't set it, so add it there before building them.
- The build signs the driver with a WDK test certificate that Visual Studio creates on each machine.
- Known build error: after the driver is built and signed, the WDK's ApiValidator step fails with `MSB3721`. The signed `.sys` is still produced. The cause is probably a call outside the Universal DDI set, most likely `DbgPrint`; this hasn't been confirmed.

## Run

All steps need an administrator.

1. Windows loads test-signed drivers only in test-signing mode: run `bcdedit /set testsigning on` and restart. Secure Boot has to be off for this (see [below](#secure-boot)).
2. Install the package from `EdgeGuard.inf` (for example, right-click it and choose **Install**). The INF copies `EdgeGuard.sys` into the Driver Store and creates a kernel service named `EdgeGuard`.
3. Start it with `sc start EdgeGuard` and check it with `sc query EdgeGuard`. `sc stop EdgeGuard` removes the callback and unloads the driver.

As shipped, the service is demand-start: it runs once started and isn't started at boot unless something starts it or its start type is changed.

The log is `DbgPrint` output, every line prefixed `EdgeGuard:`. It can be read with a kernel debugger, or with Sysinternals DebugView run as administrator with kernel capture on.

### Secure Boot

Test-signing mode [requires Secure Boot to be off](https://learn.microsoft.com/en-us/windows-hardware/drivers/install/preproduction-driver-signing-and-install), so a choice has to be made:

| Driver signature | Secure Boot | Works |
|---|---|---|
| WDK test certificate (what this project builds) | Off, with test-signing mode on | Yes. EdgeGuard has only been run this way. |
| WDK test certificate | On | No: Windows doesn't load the driver |
| Production signature from Microsoft's hardware program | On | It should, but this project hasn't been signed that way |

With Secure Boot off, protection against boot-time attacks rests on BitLocker and the firmware password. With test-signing mode on, Windows accepts drivers signed by any certificate, but installing one still needs an administrator.

## Threat model and limitations

EdgeGuard makes the same assumptions as the rest of the repo ([threat model](../docs/threat-model.md)): the adversary is a standard account with no administrator password, and anything that needs administrator rights, or physical or boot-time access, is out of scope.

Limitations are described by property. This document leaves out ways to exploit them.

| Limitation | Status |
|---|---|
| Only the `msedge.exe` image name is checked. A renamed copy of Edge, or another Chromium-based browser, isn't covered; keeping those from running is AppLocker's job. | By design |
| A launch whose arguments merely contain a blocked word, such as a link whose URL includes one, is refused too. | By design: a missed switch costs more than a refused launch |
| The block list is compiled in. Switches that Edge adds later aren't covered until the list is updated and the driver rebuilt. Chromium has also been removing some of these switches from branded builds, which may make entries redundant over time. | By design |
| The child-process check trusts Edge's process-type switch. Whether a top-level launch can pass as a child process hasn't been tested. | Untested |
| Whether these switches actually override policy-installed extensions in current Edge hasn't been checked. The driver refuses them either way. | Untested |

## References

- [`PsSetCreateProcessNotifyRoutineEx`](https://learn.microsoft.com/en-us/windows-hardware/drivers/ddi/ntddk/nf-ntddk-pssetcreateprocessnotifyroutineex) (Microsoft Learn): callback IRQL, removal before unload, waiting for running callbacks.
- [The TESTSIGNING boot option](https://learn.microsoft.com/windows-hardware/drivers/install/the-testsigning-boot-configuration-option) (Microsoft Learn): test-signing mode and Secure Boot.
- [Creating a primitive driver](https://learn.microsoft.com/en-us/windows-hardware/drivers/develop/creating-a-primitive-driver) (Microsoft Learn): the INF layout used here.
- [Removal of `--disable-extensions-except` and related switches](https://groups.google.com/a/chromium.org/g/chromium-extensions/c/FxMU1TvxWWg/m/daZVTYNlBQAJ) (Chromium Extensions group): switches dropped from Chrome-branded builds.
