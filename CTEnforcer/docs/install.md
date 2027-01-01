# CTEnforcer: build, install and update

For any Windows 11 PC whose Windows is on drive C:. Current for the 25 December 2026 build.

**Before you start:**

- CTEnforcer can sign accounts out and power the PC off. Keep an administrator account that isn't in `BlockedUsers`, and keep its password within reach.
- The account names in `policy.json` must match the PC's. The service looks accounts up by name at run time, so nothing else is tied to one machine.

## What you're building

| File | Runs as | Job | Built from |
|---|---|---|---|
| `CTEnforcer.exe` | LocalSystem service | Enforces every rule, keeps the ledgers, answers the request window and launches the title agent | `CTEnforcerService.cs`, `CTBlocksets.cs` |
| `CTRequest.exe` | The signed-in standard account, at normal integrity. You start it. | The request window, and the only way to make requests | `CTRequest.cs`, `CTBlocksets.cs` |
| `CTTitleAgent.exe` | High integrity, in the signed-in user's session. The service launches it; you never install it. | Closes windows whose titles match the rules | `CTTitleAgent.cs`, `CTBlocksets.cs` |

The request window has five tabs:

| Tab | What it does |
|---|---|
| My requests | Gives up next Saturday's extra time, or restricts Edge downloads for a set time |
| Block UserB (the tab is named after the accounts in `BlockedUsers`) | Blocks those accounts from x minutes from now, for y minutes. Can't be undone. |
| Blocksets | Weekly or one-time blocks of programs, window titles and websites. A locked one can only get stricter; **Unlock (admin)...** needs the administrator password. |
| Pause | An administrator pauses chosen parts for a set time. Any account can shorten or end a pause. |
| All rules | A read-only list of every rule for every account |

Run normally, the window can only tighten. A pause or an early unlock happens only in a copy that Windows elevates with the administrator password.

## Prerequisites (once per computer, as administrator)

1. **Windows on drive C:** and .NET Framework 4.8, which is built into Windows 11. The compiler ships with it.
2. **Two standard accounts** named exactly as in `policy.json` (`UserA` and `UserB` in the example): Settings → Accounts → Other users → Add account → "I don't have this person's sign-in information" → local account. Leave them as Standard users.
3. **Take the time zone away from standard users**, so that they can't shift the clock into an allowed window: `secpol.msc` → Local Policies → User Rights Assignment → "Change the time zone" → if Users is listed, select it → Remove → OK.
4. **No machine-wide Edge block list.** This build uses per-account lists. Check that `HKLM\SOFTWARE\Policies\Microsoft\Edge\URLBlocklist` is empty or absent.
5. **Turn off "Set time zone automatically"** (Settings → Time & language → Date & time). Then the time zone that the schedules use changes only when you change it.
6. **Disable Secondary Logon.** Every program then runs under the name of the account that is signed in, which matters because the rules are per account. In an administrator Command Prompt:

   ```
   sc config seclogon start= disabled
   sc stop seclogon
   ```

   Elevating with the administrator password still works, because it doesn't use this service.

AppLocker should allow programs only from Program Files and the Windows folder. The [threat model](../../docs/threat-model.md) assumes it.

## Step 1: put the files in one folder

Any folder works; this guide uses `C:\build`. Copy in, keeping the names exactly:

- `CTEnforcerService.cs`, `CTTitleAgent.cs`, `CTRequest.cs` and `CTBlocksets.cs`
- `policy.example.json`, **renamed to `policy.json`**. Then edit it: your account names, sites and hours. See [The rules](#the-rules-policyjson).

Validate the JSON after every edit (no trailing commas).

## Step 2: open an administrator Command Prompt

Start → type `cmd` → right-click Command Prompt → Run as administrator → Yes. Use the same window for the remaining steps.

## Step 3: build

Paste the whole block and press Enter:

```
cd /d C:\build
set CSC=%WINDIR%\Microsoft.NET\Framework64\v4.0.30319\csc.exe

"%CSC%" /nologo /target:exe /platform:x64 /out:CTEnforcer.exe ^
  /reference:System.ServiceProcess.dll ^
  /reference:System.Web.Extensions.dll ^
  CTEnforcerService.cs CTBlocksets.cs

"%CSC%" /nologo /target:winexe /platform:x64 /out:CTTitleAgent.exe ^
  /reference:System.Web.Extensions.dll ^
  CTTitleAgent.cs CTBlocksets.cs

"%CSC%" /nologo /target:winexe /platform:x64 /out:CTRequest.exe ^
  /reference:System.Windows.Forms.dll ^
  /reference:System.Drawing.dll ^
  /reference:System.Web.Extensions.dll ^
  CTRequest.cs CTBlocksets.cs
```

- No red error text means success; the compiler normally prints nothing.
- The compiler is always in the `v4.0.30319` folder, whichever 4.x version is installed. No SDK or NuGet is needed.
- The sources are C# 5 only, which is all that this compiler accepts.
- `CTBlocksets.cs` goes into all three programs, so rebuild all three when it changes.

## Step 4: fresh install

```
mkdir "C:\Program Files\CTEnforcer"
copy /y C:\build\CTEnforcer.exe   "C:\Program Files\CTEnforcer\"
copy /y C:\build\CTTitleAgent.exe "C:\Program Files\CTEnforcer\"
copy /y C:\build\CTRequest.exe    "C:\Program Files\CTEnforcer\"
copy /y C:\build\policy.json      "C:\Program Files\CTEnforcer\"

sc create CTEnforcer binPath= "C:\Program Files\CTEnforcer\CTEnforcer.exe" start= auto obj= LocalSystem DisplayName= "CT Enforcer"
sc description CTEnforcer "Self-binding enforcement (SYSTEM)."
sc failure CTEnforcer reset= 86400 actions= restart/5000/restart/5000/restart/60000
sc start CTEnforcer
```

- The spaces after `binPath=`, `start=`, `obj=`, `DisplayName=`, `reset=` and `actions=` are required.
- The last line should report RUNNING.
- **The `sc failure` line matters.** It makes Windows restart the service if it crashes, and also if an enforcement pass hangs for 2 minutes, when the service ends itself. It doesn't restart the service after an administrator stops it.
- **Leave `C:\Program Files\CTEnforcer\` writable by administrators only** (the default), so that a standard account can't replace the programs or edit `policy.json`.
- **Requests come only from the request window.** The service ignores every other program, and there are no drop folders.
- **Don't register `CTTitleAgent.exe` or `CTRequest.exe`** as a service or scheduled task. CTEnforcer launches the agent itself.
- **Optional Start menu shortcut** for the request window (run once, in the same window):

  ```
  powershell -NoProfile -Command "$s=(New-Object -ComObject WScript.Shell).CreateShortcut('C:\ProgramData\Microsoft\Windows\Start Menu\Programs\CTEnforcer requests.lnk'); $s.TargetPath='C:\Program Files\CTEnforcer\CTRequest.exe'; $s.Save()"
  ```

  Without it, start `C:\Program Files\CTEnforcer\CTRequest.exe` from File Explorer. AppLocker's Program Files rule already allows it.

## Step 5: update an existing install

Build as in Steps 1 to 3, then:

```
sc stop CTEnforcer
copy /y C:\build\CTEnforcer.exe   "C:\Program Files\CTEnforcer\"
copy /y C:\build\CTTitleAgent.exe "C:\Program Files\CTEnforcer\"
copy /y C:\build\CTRequest.exe    "C:\Program Files\CTEnforcer\"
copy /y C:\build\policy.json      "C:\Program Files\CTEnforcer\"
del /q "C:\Program Files\CTEnforcer\policy.lkg.json" 2>nul
sc failure CTEnforcer reset= 86400 actions= restart/5000/restart/5000/restart/60000
sc start CTEnforcer
rmdir /s /q "C:\ProgramData\CTEnforcer"
```

- The `del` and `rmdir` lines remove files that only earlier builds used. If Windows says that the folder can't be found, it was already gone.
- Stopping the service lifts the website and download blocks and closes the title agent until it starts again, a few seconds later. On start, the signed-in account's Edge is closed once, so that the blocks take effect at once.
- After a manual stop, `sc start CTEnforcer` or a restart brings everything back, including any download-restriction time that is left.

**To change only the rules,** copy just `policy.json`. The service reads it again within about a second. An older `CTEnforcer.exe` ignores settings it doesn't know, so a new `policy.json` is safe to copy before or after the program.

**After copying a new `policy.json`, always check that it loaded:**

```
powershell -NoProfile -Command "Get-Content 'C:\Program Files\CTEnforcer\logs\ctenforcer.log' -Tail 20"
```

| The log says | Meaning |
|---|---|
| A fresh `Policy loaded` line | The new rules are in force |
| `Policy load error` | The file is invalid. The last good rules stay in force; fix the file and copy it again. |
| `policy.json hasn't been readable` | The new rules aren't loaded yet, and the old ones are still in force. Restart the PC. |

## Step 6: verify

Sign in as `UserA` (or your own first account). Example names and sites are those of `policy.example.json`.

1. **Website block.** In Edge, open a site from the always-blocked list, such as `example.com`. Edge shows its "blocked" page.
2. **Title agent.**
   - In Task Manager → Details, `CTTitleAgent.exe` runs as `UserA`. A "Steam Browser" window closes within a second or two.
   - Open `%LOCALAPPDATA%\CTTitleAgent\agent.log`. Its newest lines should include `rules for UserA: 1 title pattern(s) (*Steam*Browser*)`, or whatever your `TitleBlocks` list, with no `rules not published yet` after it.
3. **Download restriction.** Open CTEnforcer requests, choose "All downloads", 2 minutes, **Apply restriction**, and confirm.
   - At once the window says "Block ALL downloads until …", and within a few seconds Edge closes. If it says "CTEnforcer isn't answering", the service isn't running.
   - Open Edge again: `edge://policy` shows `DownloadRestrictions` = 3, and any download is blocked. After 2 minutes the policy is gone.
4. **No drop folders.** `C:\ProgramData\CTEnforcer` doesn't exist, and the service doesn't create it.
5. **Can't be stopped.** In a standard account's Command Prompt, `taskkill /F /IM CTEnforcer.exe` and `sc stop CTEnforcer` both answer "Access is denied".
6. **Log.** Only administrators can read it. Show its last 30 lines with the command from Step 5 (`-Tail 30`). Look for `DownloadRestrict: UserA requested level 3`. No line should say `Requests: pipe error`.
7. **Download restriction with a wait.** In My requests, set "Starts in" to 1 minute and "For" to 2 minutes, then apply. The window says "Block ALL downloads from … to … This can't be undone." and lists it under "Scheduled". About a minute later, Edge closes and downloads are blocked.
8. **Temporary block.** On the Block UserB tab, set "Starts in" 1 minute and "Lasts" 2 minutes, press **Block UserB…** and confirm. The window says "UserB is blocked from … This can't be undone." The tab and All rules list the block, and there is no way to remove it. Signing in as `UserB` during those 2 minutes would power the PC off, so skip that part or do it last.
9. **Blocksets.** Open Blocksets → **New...**. Name it `Test`, tick `UserA`, type `CalculatorApp.exe` under Programs and `*Wikipedia*` under Window titles, choose One time, Starts in 0 minutes, Lasts 5 minutes, then **Save...** and confirm.
   - Calculator closes as soon as it opens, and an Edge window showing a Wikipedia page closes within a second or two.
   - Delete stays greyed out, and **Make stricter...** refuses to remove anything.
   - Add `cmd.exe` with **Make stricter...**: Command Prompt keeps running, because programs under `C:\Windows` are never blocked. The log says "left … running".
   - Select it and press **Unlock (admin)...**. "Show more details" in the Windows prompt must read `--blockset-unlock B… <revision>`, and the approval box that follows names the same Id and revision. Approve only if both match the blockset you selected. Delete then works.
10. **All rules.** The tab lists both accounts' rules, including the schedule of `UserB`.
11. **Pause.** On the Pause tab, tick only "Website blocks", choose 30 minutes and press **Pause... (admin password)**.
    - Before typing the password, press "Show more details". Program location must be `C:\Program Files\CTEnforcer\CTRequest.exe` and the command line `--set-pause 30min web`, followed by the name of the account that asked. The program isn't code-signed, so the prompt says "Unknown publisher" either way.
    - An approval box lists what will be paused, until when, and the account whose session asked. Answer within 2 minutes and press Yes. A blocked site now opens, and so does `edge://extensions`.
    - As a standard account, set "End it in" to 5 minutes and press **Shorten...**. No password prompt appears, and the tab shows the earlier end. Try to shorten it to 20 minutes: the window refuses.
    - Press **End pause now** (no password). Within a few seconds Edge closes and the site is blocked again. A pause that runs out ends the same way.
    - Check that a standard account can't start a pause without the password: cancel the Windows prompt, and nothing is paused.
12. **Sign-in schedule.** Do this last; it powers the PC off. Sign in as `UserB` outside its allowed windows. The PC shuts down within seconds.

## Step 7: uninstall (administrator)

```
sc stop CTEnforcer
sc delete CTEnforcer
rmdir /s /q "C:\Program Files\CTEnforcer"
rmdir /s /q "C:\ProgramData\CTEnforcer"
reg delete "HKLM\SOFTWARE\CTEnforcer" /f
del "C:\ProgramData\Microsoft\Windows\Start Menu\Programs\CTEnforcer requests.lnk"
```

Stopping the service removes the Edge lists and the download restriction it set. The `reg` line removes the ledgers and the published rules. The emptied Edge policy keys left in each account are harmless.

If you turned off Secondary Logon only for CTEnforcer, turn it back on with `sc config seclogon start= demand`.

## Moving to another computer

Repeat the prerequisites and Steps 1 to 4. `policy.json` doesn't change as long as the new PC has standard accounts with the same names.

## The rules (`policy.json`)

Only administrators can change the installed file, and the service reads it again within about a second. The comments in [`policy.example.json`](../src/policy.example.json) explain each setting in full.

| To change | Edit |
|---|---|
| Always-blocked sites, timed blocks per account | `UserWebRules` (`Domains`, `AllowWindows`) |
| Allowed pages on a blocked site | `Allow` on a web rule. Keep it more specific than the block. |
| Allowed sign-in times, and what happens outside them | `AllowWindows`, `FrozenAction`, `BlockedUsers` |
| Saturday forfeit | `EnableSaturdayForfeit`; mark a window `"Forfeitable": true`. The cut-off, 03:00 on Saturday, is fixed in the code. |
| Temporary block | `TempBlock`: `Enabled`, `MaxDelayMinutes` (latest start, default 1440 = 1 day), `MaxMinutes` (longest block, default 10080 = 7 days). It applies to the `BlockedUsers` accounts. A pause of the sign-in schedule or of self-set commitments suspends it while the pause lasts. |
| Timed download restriction | `DownloadRestrict`: `Enabled`, `Users`, `AllowedLevels`, `MaxMinutes`, `MaxDelayMinutes` (latest start, default 1440), `NoEdgeKeyLock` |
| Window titles to close | `TitleBlocks` |
| Blocksets | `Blocksets`: `Enabled`, `Users` (accounts a blockset may name), `MaxLockDays` (default 365), `MaxBlocksets` (default 50; each account can own at most half), `MaxOnceDelayMinutes` (default 1440), `MaxOnceMinutes` (default 10080), `ProtectedFolders` (folders whose programs a blockset never touches; add any other self-control tool that runs as the user) |
| Timed pauses | `Pause`: `Enabled` (false or missing means pauses are ignored), `MaxMinutes` (longest pause, default 1440 = 1 day). A website pause lifts every website block, browser pages included, until it ends. |
| Locking the per-account Edge keys | `LockUserPolicyAcl` (keep `true`) |

Per account, all blocksets together can list at most 1,000 programs, 1,000 window titles, and as many websites as fit beside the rules' own entries in Edge's list of 1,000.

**To end something early (administrator only):**

| What | How |
|---|---|
| Download restriction | Delete the whole key `HKLM\SOFTWARE\CTEnforcer\DownloadRestrict\<account SID>`: its `L1` to `L4` values and any scheduled `P…` values |
| Temporary block | Delete its value under `HKLM\SOFTWARE\CTEnforcer\TempBlocks` |
| Blockset | Use **Unlock (admin)...** in the request window, or delete its value under `HKLM\SOFTWARE\CTEnforcer\Blocksets` |
