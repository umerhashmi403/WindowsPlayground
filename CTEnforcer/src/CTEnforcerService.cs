/*
 * CTEnforcer  --  LocalSystem app-block + Frozen + config-integrity service
 * ==========================================================================
 * Self-binding aid for the machine OWNER. Works alone, or next to Cold Turkey Blocker.
 *
 * WHY THIS EXISTS
 *   The service enforces the rules itself, from session 0 as LocalSystem, so they don't depend on a
 *   program that runs as the user. A standard account can't stop it (that needs an administrator) and
 *   can't send it window messages.
 *
 * SCOPE (honest)
 *   - APP-PATH blocking: kills processes whose image path/name matches the
 *     admin-owned policy, 1 s, as SYSTEM (reaches every session).
 *   - Frozen action: force logoff/shutdown when a blocked user is the active
 *     console user -- the SYSTEM analogue of Cold Turkey's Frozen Turkey.
 *   - AllowWindows: invert the Frozen rule -- the blocked user may stay signed
 *     in ONLY during these windows (e.g. UserB: 08:00-09:00 and 18:00-19:00);
 *     outside them the Frozen action fires.
 *   - ConfigGuard: optional integrity watch on one file, e.g. another tool's settings: restore it from a
 *     golden copy and/or force the Frozen action when it changes.
 *   - Window-TITLE blocking: a session-0 service cannot see other sessions'
 *     windows, so the service LAUNCHES CTTitleAgent.exe into the active console
 *     session at HIGH integrity and keeps it alive.
 *     The agent does the EnumWindows + WM_CLOSE in-session. Honest ceiling: a
 *     window title belongs to the program that shows it, so prefer a capability block
 *     (URLBlocklist) where one exists.
 *   - Timed PAUSE (2026-11-29): an administrator (via CTRequest's elevated step)
 *     can pause chosen parts for a capped time; any account can end it early, or shorten it (2026-12-25).
 *   - Temporary sign-in block (2026-11-30): any account can block UserB
 *     starting in x minutes for y minutes; it can't be undone once set.
 *   - A download restriction can also be scheduled to start in x minutes (2026-11-30).
 *   - Blocksets (2026-12-03): any account can block chosen programs, window titles and websites for
 *     UserA and/or UserB on a weekly half-hour grid or once (start in x, last y); locked until a date
 *     (once: until it ends), they can only be made stricter, except by an administrator.
 *   - Requests (forfeit, download restriction, temporary block, end pause) come ONLY from the
 *     request window CTRequest.exe over a local pipe; there are no drop folders.
 *
 * SELF-BINDING / SAFETY
 *   - Policy + golden copy live under %ProgramFiles%\CTEnforcer (admin-write
 *     only), so the standard user cannot edit the rules or the baseline.
 *   - A hard SAFETY DENYLIST means the service NEVER kills anything under
 *     %SystemRoot% or any known-critical process -- a bad policy can't brick
 *     the box.
 *   - Every tick and every per-process action is guarded so the service can
 *     never crash out of its timer.
 *   - Shutdown is re-armed (not a permanent one-shot): a failed/aborted
 *     shutdown is retried every FrozenRetrySeconds rather than silently
 *     abandoned. reboot=false => no boot loop; the login screen (no user) and
 *     admin/non-blocked users are never targeted => recovery is always possible.
 *
 * BUILD: .NET Framework 4.8, x64. C# 5 ONLY (the in-box
 * Framework64\v4.0.30319\csc.exe): no ?. , no $"" , no digit separators.
 * References: System.ServiceProcess, System.Web.Extensions (JavaScriptSerializer).
 * Compile together with CTBlocksets.cs (rules shared with CTRequest and CTTitleAgent).
 * SHA256 comes from System.Core via the default csc.rsp. See the build guide.
 */

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.ServiceProcess;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Security.Principal;
using System.Security.AccessControl;
using Microsoft.Win32;
using CTEnforcerShared;

namespace CTEnforcer
{
    public sealed class Policy
    {
        // Full image paths OR bare file names (e.g. "steam.exe"). Case-insensitive.
        public string[] BlockedPaths  { get; set; }
        public string[] BlockedNames  { get; set; }
        // Optional app-block schedule; if null/empty the block is always active.
        public ScheduleWindow[] Schedule { get; set; }

        // ---- Frozen action ----
        public string[] BlockedUsers    { get; set; }   // user names to force off
        public string   FrozenAction    { get; set; }   // "logoff" (default) | "shutdown"
        public ScheduleWindow[] FrozenSchedule { get; set; } // when Frozen may apply; empty = always
        // Invert: the blocked user may remain signed in ONLY inside these
        // windows. Empty/null => no allowance (Frozen governed solely by
        // FrozenSchedule). Non-empty => Frozen fires whenever NOT in a window.
        public ScheduleWindow[] AllowWindows { get; set; }

        // ---- ConfigGuard (optional; watches one file, e.g. another tool's settings) ----
        public string ConfigGuardFile      { get; set; } // the file to watch (full path)
        public string ConfigGuardGolden    { get; set; } // admin-only known-good copy
        public bool   ConfigGuardRestore   { get; set; } // copy golden over file on drift
        public bool   ConfigGuardFailClosed{ get; set; } // on drift, fire Frozen even inside AllowWindows

        // ---- Scheduled website blocking (SYSTEM-side, independent of Cold Turkey) ----
        // WebsiteBlocks are WHOLE-MACHINE (hosts and/or HKLM URLBlocklist apply to every user).
        public WebsiteBlock[] WebsiteBlocks { get; set; }
        public bool DisableEdgeDoH          { get; set; } // force Edge DnsOverHttpsMode=off so the hosts layer isn't bypassed

        // ---- PER-USER website blocking (discriminates by account; no hosts) ----
        // Each rule: for User, Domains are BLOCKED whenever NOT inside an AllowWindow.
        // Enforced by writing Edge URLBlocklist into HKU\<user SID>\...\Edge and
        // re-asserting every tick (SYSTEM), so the user can't keep it deleted.
        public UserWebRule[] UserWebRules { get; set; }

        // Optional: after writing a user's URLBlocklist, lock that key's ACL (SYSTEM) so the
        // Medium user cannot delete or alter it even in the sub-second gap between
        // re-assertions. Default false. See LockUserEdgeListAcl for exactly what it sets.
        public bool LockUserPolicyAcl { get; set; }

        // ---- Saturday-forfeit commitment device (opt-in) ----
        // When true, a standard user may voluntarily FORFEIT an upcoming Saturday's UserB
        // allowance from the request window (CTRequest.exe). The forfeit is one-way: the
        // user can only give up time, never restore it. Forfeits are specific dates kept in an
        // admin-only HKLM ledger, so they can't be undone from a standard account, and they
        // auto-expire (the following Saturday is a different date => unblocked as normal).
        public bool EnableSaturdayForfeit { get; set; }

        // ---- window-TITLE blocking (runs IN-SESSION via CTTitleAgent) ----
        // A session-0 service cannot enumerate another session's windows, so title
        // blocking is delegated to CTTitleAgent.exe, which this service launches into
        // the active console session at HIGH integrity (Medium user can't kill/inject
        // it). The agent reads these same TitleBlocks and filters by its own session's
        // user. Presence of any TitleBlock is what makes the service launch the agent.
        public TitleBlock[] TitleBlocks { get; set; }

        // ---- Timed Edge download restriction, self-imposed by the user (opt-in) ----
        // A listed user can TIGHTEN Edge's DownloadRestrictions policy for a period of their
        // choosing from the request window (CTRequest.exe). Tighten-only: nothing the user can do
        // from a standard account shortens or cancels it. null/absent => feature off.
        public DownloadRestrictPolicy DownloadRestrict { get; set; }

        // ---- Temporary sign-in block, self-imposed from the request window (opt-in) ----
        // Any account may block the BlockedUsers accounts (UserB) starting in x minutes for y minutes.
        // Tighten-only: once recorded it can't be cancelled or shortened, not even before it starts.
        // null/absent or Enabled=false => feature off and recorded blocks are ignored.
        public TempBlockPolicy TempBlock { get; set; }

        // ---- Timed pause, set by an ADMIN (via CTRequest's elevated mode), endable by anyone ----
        // null/absent or Enabled=false => any pause in the ledger is ignored (enforcement continues).
        public PausePolicy Pause { get; set; }

        // ---- Blocksets: weekly / one-time blocks of programs, titles and websites (any account; tighten-only) ----
        // null/absent or Enabled=false => no new blocksets, and recorded ones are ignored.
        public BlocksetPolicy Blocksets { get; set; }
    }

    public sealed class BlocksetPolicy
    {
        public bool     Enabled             { get; set; }   // master switch
        public string[] Users               { get; set; }   // accounts a blockset may apply to, e.g. ["UserA","UserB"]
        public int      MaxLockDays         { get; set; }   // furthest lock date, days ahead; <=0 => 365
        public int      MaxBlocksets        { get; set; }   // most blocksets stored at once; <=0 => 50
        public int      MaxOnceDelayMinutes { get; set; }   // one-time: latest start, minutes ahead; <=0 => 1440 (1 day)
        public int      MaxOnceMinutes      { get; set; }   // one-time: longest; <=0 => 10080 (7 days)
        public string[] ProtectedFolders    { get; set; }   // programs here are never stopped or closed by a blockset (CTEnforcer's and
                                                            // Cold Turkey's install folders are protected always; add other self-control tools)
    }

    public sealed class TempBlockPolicy
    {
        public bool Enabled         { get; set; }   // master switch
        public int  MaxDelayMinutes { get; set; }   // latest allowed start, in minutes from the request; <=0 => 1440 (1 day)
        public int  MaxMinutes      { get; set; }   // longest single block; <=0 => 10080 (7 days)
    }

    public sealed class PausePolicy
    {
        public bool Enabled    { get; set; }   // honour admin-set pauses
        public int  MaxMinutes { get; set; }   // longest pause counted from when it was set; <=0 => 1440 (1 day)
    }

    public sealed class DownloadRestrictPolicy
    {
        public bool     Enabled       { get; set; }   // master switch (false => the service releases the value it owns)
        public string[] Users         { get; set; }   // accounts that may self-impose, and that the service enforces on
        public int[]    AllowedLevels { get; set; }   // subset of 1..4 a request may use; null/empty => all four
        public int      MaxMinutes    { get; set; }   // cap per request (longer requests are clamped); <=0 => 10080 (7 days)
        public int      MaxDelayMinutes { get; set; } // latest start of a SCHEDULED restriction, minutes ahead; <=0 => 1440 (1 day)
        public bool     NoEdgeKeyLock { get; set; }   // true => do NOT lock the user's ...\Policies\Microsoft\Edge key (safety valve; the value is then guarded only by the 1 s re-assertion + tamper kill). Default false = lock (needs LockUserPolicyAcl).
    }

    public sealed class TitleBlock
    {
        public string[] Patterns { get; set; }   // globs (* and ?), e.g. "*Steam Browser*"
        public string[] Users    { get; set; }   // accounts it applies to; null/empty = all
    }

    public sealed class ScheduleWindow
    {
        public int[]   Days  { get; set; }   // 0=Sun..6=Sat; null = every day
        public string  Start { get; set; }   // "HH:mm" local
        public string  End   { get; set; }   // "HH:mm" local (End<=Start spans midnight)
        public bool    Forfeitable { get; set; } // true => dropped on a forfeited Saturday (EnableSaturdayForfeit). Omit/false => baseline window that always applies.
    }

    public sealed class WebsiteBlock
    {
        public string[] Domains { get; set; }          // e.g. ["reddit.com","www.reddit.com"]
        public ScheduleWindow[] Windows { get; set; }  // when active; null/empty = always
        public string Method { get; set; }             // "both" (default) | "urlblocklist" | "hosts"
        public bool KillEdgeOnStart { get; set; }       // one-shot msedge kill when a block window opens
    }

    public sealed class UserWebRule
    {
        public string   User    { get; set; }           // one local account, e.g. "UserA" (legacy; use Users for >1)
        public string[] Users   { get; set; }            // apply this rule to several accounts; if set, overrides User
        public string[] Domains { get; set; }            // Edge URLBlocklist filters (a bare host covers its subdomains)
        public string[] Allow   { get; set; }            // Edge URLAllowlist carve-outs that OVERRIDE the blocklist (e.g. a specific page/path on a blocked site). Applied always; a more-specific allow beats a broader block.
        public ScheduleWindow[] AllowWindows { get; set; } // DOMAINS allowed ONLY inside these; blocked otherwise. Empty/null => ALWAYS blocked. (Does not gate Allow[].)
    }

    public sealed class CTEnforcerService : ServiceBase
    {
        const string BaseDir    = @"C:\Program Files\CTEnforcer";
        const string PolicyPath = BaseDir + @"\policy.json";
        // Last-known-good cache, in the admin-only logs folder: work on a copy that users can open could be
        // held up. (An older copy may still sit next to policy.json;
        // it is no longer used and can be deleted.)
        const string LkgPath    = BaseDir + @"\logs\policy.lkg.json";
        const string LogPath    = BaseDir + @"\logs\ctenforcer.log";

        const int  FrozenRetrySeconds = 30;          // debounce/re-arm cadence for the Frozen action
        const long LogMaxBytes  = 5000000;           // trim once the log passes ~5 MB
        const long LogKeepBytes = 4000000;           // keep ~the last 4 MB on trim

        // Saturday-forfeit commitment device
        const string ForfeitRegKey  = @"SOFTWARE\CTEnforcer\Forfeits";          // HKLM ledger (admin-only; survives reboot)
        const int    ForfeitPruneDays = 10;                                     // drop ledger dates older than this

        // Temporary sign-in block (see "temporary block")
        const string TempBlockRegKey = @"SOFTWARE\CTEnforcer\TempBlocks";        // HKLM ledger (admin-only): value "<startFt>" = endFt (QWORD)
        const int    TempBlockDefaultMaxDelay = 1440, TempBlockDefaultMaxMinutes = 10080, TempBlockMaxQueued = 50;
        const int    TempBlockKeepEndedDays = 30, TempBlockMaxValues = 200, TempBlockLimitCeiling = 99999;   // ceiling = what the request line can carry
        static readonly object _tempGate = new object();

        // Timed Edge download restriction (self-imposed, tighten-only)
        const string DlRegKey    = @"SOFTWARE\CTEnforcer\DownloadRestrict";         // HKLM ledger (admin-only): \<SID> L1..L4 = expiry (FILETIME UTC, QWORD); P<level>-<startFt> = end of a scheduled one
        const int    DlDefaultMaxDelay = 1440, DlPendingPerLevel = 12, DlKeepEndedDays = 30;   // ended values are kept 30 days (clock-jump safety)
        const string DlValueName = "DownloadRestrictions";                          // the Edge policy value (REG_DWORD) in each user's hive
        const int    DlDefaultMaxMinutes = 10080;                                   // 7 days
        const int    DlKillMinGapSeconds = 3;                                       // never kill Edge more often than this per user
        HashSet<string> _dlSidWarned  = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> _dlFailLogged = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        HashSet<string> _dlKillAgain = new HashSet<string>(StringComparer.OrdinalIgnoreCase);   // accounts whose Edge couldn't all be closed yet
        Dictionary<string,DateTime> _dlLastKill = new Dictionary<string,DateTime>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string,DateTime> _dlLastLog  = new Dictionary<string,DateTime>(StringComparer.OrdinalIgnoreCase);
        int _reqLogCount; DateTime _reqLogWindow = DateTime.MinValue;               // request-message log budget (see LogReq)

        volatile bool _stopping;

        // Timed pause (see "timed pause" section)
        const string PauseRegKey  = @"SOFTWARE\CTEnforcer\Pause";               // HKLM, admin-write only: State ("1;scope;setAtFt;untilFt"), SetBy, RequestedFrom, Seen, EndBy
        const int    PauseDefaultMaxMinutes = 1440;
        const int PauseWeb = 1, PauseFrozen = 2, PauseTitle = 4, PauseSelf = 8, PauseApps = 16, PauseAll = 31;
        int  _pausedScope;                                                         // scope in force on the previous tick
        string _pauseStaleSeen;                                                    // last expired State we removed (log once)

        Timer _timer;
        Policy _policy = new Policy();
        DateTime _policyStamp = DateTime.MinValue;
        DateTime _policyBadStamp = DateTime.MinValue;   // mtime of a file that failed to parse (don't re-parse/re-log it every tick)
        readonly object _gate = new object();
        int _ticking;                                // reentrancy guard: a slow tick must not overlap the next
        // Debounce for the Frozen action: first offending detection acts at once
        // (starts MinValue, reset to MinValue whenever the offending condition
        // clears), then retries/re-logs at most every FrozenRetrySeconds. Not a
        // permanent latch -- a failed/aborted shutdown is re-attempted.
        DateTime _lastFrozenAction = DateTime.MinValue;

        // ConfigGuard cached state
        string   _cfgGoldenPath;
        DateTime _cfgGoldenStamp;
        string   _cfgGoldenHash;
        bool     _configBreached;
        bool     _cfgGoldenMissing;   // throttle the "golden missing" log to once per transition
        bool     _restoreOkLogged;    // throttle restore success log to once per drift episode
        bool     _restoreFailLogged;  // throttle restore failure log to once per drift episode

        // WebsiteBlocks cached state
        string _activeWebKey = null;  // normalized active-set key; null forces a clean apply on first tick
        HashSet<string> _prevWebDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // per-user web state: user -> the set of domains we wrote last tick (for rising-edge Edge kill)
        Dictionary<string,HashSet<string>> _userWebPrev = new Dictionary<string,HashSet<string>>(StringComparer.OrdinalIgnoreCase);
        // users whose name we've already warned can't be resolved to a SID (log once per episode)
        HashSet<string> _sidWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        const string EdgePolicyKey = @"SOFTWARE\Policies\Microsoft\Edge";
        const string HostsBegin = "# BEGIN CTENFORCER";
        const string HostsEnd   = "# END CTENFORCER";

        // Title-agent launcher state (per-session HIGH window-title blocker)
        const string AgentExe = BaseDir + @"\CTTitleAgent.exe";
        const int AgentRelaunchSeconds = 10;         // don't respawn faster than this (crash-loop guard)
        int _lastAgentLaunchTick;   // Environment.TickCount of the last launch (0 = none yet)

        // ---- safety denylist: never kill these, whatever the policy says -----
        static readonly string[] CriticalNames = {
            "system","smss.exe","csrss.exe","wininit.exe","winlogon.exe",
            "services.exe","lsass.exe","svchost.exe","fontdrvhost.exe",
            "dwm.exe","explorer.exe","ctfmon.exe","sihost.exe","taskhostw.exe",
            "ctenforcer.exe", "ctrequest.exe", "cttitleagent.exe" /* never target our own programs */
        };

        public CTEnforcerService()
        {
            ServiceName = "CTEnforcer"; CanShutdown = true;
            CanHandlePowerEvent = true;         // OnPowerEvent: resume from sleep/standby (watchdog)
        }

        protected override void OnStart(string[] args)
        {
            StartLogger();           // first: everything below may log
            SecureLogDir();
            Log("CTEnforcer starting.");
            // SeDebugPrivilege (LocalSystem holds it): opening a process for its path and owner then ignores a DACL
            // its user may have set on it, so a standard account can't hide a running program from the checks.
            try { Process.EnterDebugMode(); } catch (Exception ex) { Log("Couldn't enable the debug privilege: " + ex.Message); }
            StartWatchdog();         // first: it only acts on a pass that is running, so starting it early is safe
            StartPolicyLoader();     // policy.json is read on its own thread (users can open it; see PolicyLoop)
            if (!_firstPolicy.WaitOne(5000))
            {
                Log("policy.json couldn't be read within 5 s; using the last-known-good copy until it can be.");
                LoadLkg(true);
            }
            // first tick after 2 s, then every 1 s
            _timer = new Timer(Tick, null, 2000, 1000);
            StartRequestWorker();    // requests from the window run on their own thread (see RequestLoop)
            HoldAgentExe();          // on its own thread: opening the file can be made to wait
        }

        // StopTimer() doesn't wait for a tick already running, and a callback already queued can still start
        // after it. _stopping makes any such late tick return at once; then we give a tick that is mid-flight
        // up to 3 s to finish, so nothing re-writes the web blocks / download restriction after we clear them.
        protected override void OnStop()
        {
            _stopping = true;
            Thread.MemoryBarrier();  // publish the flag before we read _ticking (store-load ordering)
            StopTimer();
            try { for (int i = 0; i < 30 && Thread.VolatileRead(ref _ticking) == 1; i++) Thread.Sleep(100); } catch { }
            try { ClearWebBlocks(); } catch { }
            try { ClearDownloadRestrictions(); } catch { }
            try { KillAgents(); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree(LiveTitlesRegKey, false); } catch { }
            try { Registry.LocalMachine.DeleteSubKeyTree(AgentRulesRegKey, false); } catch { }
            try { if (_agentHold != null) { _agentHold.Dispose(); _agentHold = null; } } catch { }
            Log("CTEnforcer stopped.");
            try { _logSignal.Set(); Thread.Sleep(500); } catch { }   // let the logger write the last lines
        }
        protected override void OnShutdown() { _stopping = true; Thread.MemoryBarrier(); StopTimer(); }

        void StopTimer()
        {
            try { Timer t = _timer; _timer = null; if (t != null) t.Dispose(); } catch { }
        }

        // --------------------------- request channel ---------------------------
        // The request window (CTRequest.exe) is the ONLY way to make a request; there are no drop folders.
        // It connects to the local pipe \\.\pipe\CTEnforcer.Requests, sends one line and gets one line back:
        //   FORFEIT                       forfeit the next forfeitable Saturday (any account; tighten-only)
        //   DOWNLOADS-<1-4>-<n>[m|h|d]    timed Edge download restriction for the CALLER (DownloadRestrict.Users)
        //   DOWNLOADS-<1-4>-<n>[m|h|d]-IN-<x>   the same, starting in x minutes (0..99999); can't be undone once set
        //   ENDPAUSE                      end an admin-set pause now (any account; tighten-only)
        //   SHORTENPAUSE-<n>              make a running pause end in n minutes (1..99999), only if that is EARLIER than it
        //                                 ends now (any account; tighten-only; can't be lengthened again without an admin)
        //   TEMPBLOCK-<x>-<y>             block the BlockedUsers accounts starting in x minutes for y minutes
        //                                 (any account; tighten-only; can't be cancelled once recorded)
        //   BLOCKSET-SAVE <base64 JSON>   make a blockset, or change one (while locked: only stricter)
        //   BLOCKSET-DELETE <id> <rev>    delete a blockset that isn't locked
        //   BLOCKSET-UNLOCK <id> <rev>    end a blockset's lock now -- ADMIN only (an elevated request window); <rev> = the
        //                                 revision the administrator was shown
        // Answer: "OK <text>" or "NO <text>". Nothing here can loosen a rule. Starting a pause is not a
        // request: only a copy of CTRequest that Windows elevated with an admin password writes that key.
        //
        // Who can connect: the pipe's DACL gives SYSTEM and Administrators full control, gives interactively
        // signed-in users read/write of DATA on an existing instance only (not FILE_CREATE_PIPE_INSTANCE, so
        // they can't add instances of their own), and denies network logons. One instance is always kept
        // listening, so the name is never free for anyone else to take, and the first instance is created with
        // FILE_FLAG_FIRST_PIPE_INSTANCE, so the service never joins a pipe someone else made. The window, for
        // its part, talks only to the process the Service Control Manager reports as the CTEnforcer service.
        // Who is served: only a client whose process image, as the kernel reports it, is
        // C:\Program Files\CTEnforcer\CTRequest.exe (an admin-only folder); the account is the user in that
        // process's token. A client that hasn't sent a full line within 5 s is dropped. Requests run on this
        // thread, never on the 1 s enforcement tick, so a slow client can delay other requests, not enforcement.
        const string PipeName   = "CTEnforcer.Requests";
        const string RequestExe = BaseDir + @"\CTRequest.exe";
        Thread _reqThread;
        long _reqBeatTicks;                          // UTC ticks of the worker's last heartbeat (Interlocked)
        bool _reqStallLogged;

        void StartRequestWorker()
        {
            try
            {
                Interlocked.Exchange(ref _reqBeatTicks, DateTime.UtcNow.Ticks);
                _reqThread = new Thread(RequestLoop);
                _reqThread.IsBackground = true;      // never keeps the process alive at stop
                _reqThread.Name = "CTEnforcer requests";
                _reqThread.Start();
            }
            catch (Exception ex) { Log("Requests: worker failed to start: " + ex.Message); }
        }

        void RequestLoop()
        {
            NamedPipeServerStream listening = null;
            int failures = 0, beats = 0;
            PruneForfeitsIfOn();
            while (!_stopping)
            {
                try
                {
                    if (listening == null) listening = NewPipeInstance(true);   // we hold no instance: insist on being the first
                    IAsyncResult ar = listening.BeginWaitForConnection(null, null);
                    while (!ar.AsyncWaitHandle.WaitOne(1000))
                    {
                        Interlocked.Exchange(ref _reqBeatTicks, DateTime.UtcNow.Ticks);
                        if (_stopping) break;
                        if (++beats >= 3600) { beats = 0; PruneForfeitsIfOn(); }   // hourly housekeeping
                    }
                    if (_stopping) break;
                    NamedPipeServerStream conn = listening;
                    listening = null;
                    // Open the next instance FIRST, so the name stays held even if this client misbehaves.
                    try { listening = NewPipeInstance(false); }
                    catch (Exception ex) { LogReq("Requests: couldn't open the next pipe instance: " + ex.Message); }
                    try { conn.EndWaitForConnection(ar); ServeClient(conn); }
                    catch (Exception ex) { LogReq("Requests: a client connection failed: " + ex.Message); }
                    finally
                    {
                        // Disconnect first: closing only our end would leave the instance alive for as long as the
                        // client keeps its handle, and a few such clients would use up every instance.
                        try { if (conn.IsConnected) conn.Disconnect(); } catch { }
                        try { conn.Dispose(); } catch { }
                    }
                    failures = 0;
                }
                catch (Exception ex)
                {
                    // Only creating an instance (or starting to wait on one) gets here: back off 1 s and retry.
                    if (listening != null) { try { listening.Dispose(); } catch { } listening = null; }
                    failures++;
                    if (failures <= 3 || failures % 300 == 0) LogReq("Requests: pipe error (" + failures + "): " + ex.Message);
                    try { Thread.Sleep(1000); } catch { }
                }
                Interlocked.Exchange(ref _reqBeatTicks, DateTime.UtcNow.Ticks);
            }
            if (listening != null) { try { listening.Dispose(); } catch { } }
        }

        // One pipe instance with the DACL described above, created with CreateNamedPipe so that:
        //  - when the service holds no instance (start, or after a failure), FILE_FLAG_FIRST_PIPE_INSTANCE makes
        //    the call FAIL if any other program already owns the name, instead of silently joining its pipe
        //    (the failure is logged and retried every second);
        //  - PIPE_REJECT_REMOTE_CLIENTS refuses connections from other machines (besides the NETWORK deny).
        const uint PIPE_ACCESS_DUPLEX = 0x3, FILE_FLAG_OVERLAPPED = 0x40000000, FILE_FLAG_FIRST_PIPE_INSTANCE = 0x00080000;
        const uint PIPE_TYPE_BYTE = 0x0, PIPE_READMODE_BYTE = 0x0, PIPE_WAIT = 0x0, PIPE_REJECT_REMOTE_CLIENTS = 0x8;
        const uint PipeMaxInstances = 8;   // one listening + one being served + headroom (only the service can create instances)
        [StructLayout(LayoutKind.Sequential)]
        struct SECURITY_ATTRIBUTES { public int nLength; public IntPtr lpSecurityDescriptor; public int bInheritHandle; }
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern Microsoft.Win32.SafeHandles.SafePipeHandle CreateNamedPipeW(string name, uint openMode, uint pipeMode,
            uint maxInstances, uint outBufferSize, uint inBufferSize, uint defaultTimeout, ref SECURITY_ATTRIBUTES sa);

        static NamedPipeServerStream NewPipeInstance(bool first)
        {
            byte[] sd = BuildPipeSecurity().GetSecurityDescriptorBinaryForm();
            IntPtr mem = Marshal.AllocHGlobal(sd.Length);
            try
            {
                Marshal.Copy(sd, 0, mem, sd.Length);
                SECURITY_ATTRIBUTES sa = new SECURITY_ATTRIBUTES();
                sa.nLength = Marshal.SizeOf(typeof(SECURITY_ATTRIBUTES));
                sa.lpSecurityDescriptor = mem;
                sa.bInheritHandle = 0;
                Microsoft.Win32.SafeHandles.SafePipeHandle h = CreateNamedPipeW(@"\\.\pipe\" + PipeName,
                    PIPE_ACCESS_DUPLEX | FILE_FLAG_OVERLAPPED | (first ? FILE_FLAG_FIRST_PIPE_INSTANCE : 0),
                    PIPE_TYPE_BYTE | PIPE_READMODE_BYTE | PIPE_WAIT | PIPE_REJECT_REMOTE_CLIENTS,
                    PipeMaxInstances, 512, 512, 0, ref sa);
                if (h.IsInvalid)
                {
                    int err = Marshal.GetLastWin32Error();
                    h.Dispose();
                    throw new IOException((first && err == 5)
                        ? "the pipe name is still in use (by another program, or by a client still holding a closed instance); requests wait until it is free"
                        : "CreateNamedPipe failed, error " + err);
                }
                try { return new NamedPipeServerStream(PipeDirection.InOut, true, false, h); }
                catch { h.Dispose(); throw; }
            }
            finally { Marshal.FreeHGlobal(mem); }
        }

        static PipeSecurity BuildPipeSecurity()
        {
            PipeSecurity ps = new PipeSecurity();
            ps.SetAccessRuleProtection(true, false);
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
                                                PipeAccessRights.FullControl, AccessControlType.Deny));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
                                                PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
                                                PipeAccessRights.FullControl, AccessControlType.Allow));
            ps.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
                PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes | PipeAccessRights.Synchronize,
                AccessControlType.Allow));
            return ps;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

        void ServeClient(NamedPipeServerStream conn)
        {
            uint pid;
            string image = null, sid = null;
            IntPtr hClient = IntPtr.Zero;        // held until the reply is sent, so the client's PID can't be reused meanwhile
            try
            {
                if (GetNamedPipeClientProcessId(conn.SafePipeHandle, out pid))
                {
                    hClient = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, (int)pid);
                    if (hClient != IntPtr.Zero) { image = ImagePathOf(hClient); sid = UserSidOf(hClient); }
                }
                if (image == null || sid == null || !string.Equals(image, RequestExe, StringComparison.OrdinalIgnoreCase))
                {
                    LogReq("Requests: refused a connection from " + (image == null ? "an unidentified program" : LeafName(image))
                           + " (only " + RequestExe + " is served).");
                    Reply(conn, "NO Requests are accepted only from the CTEnforcer request window.");
                    return;
                }
                // Administrator status is judged twice, both tied to THIS client: the process we hold open, and the
                // token the client connected with (impersonation at Identification level). Both must say "elevated
                // administrator, not SYSTEM".
                string line = ReadRequestLine(conn, MaxRequestLine, 5000);
                if (line == null) { LogReq("Requests: a client sent no complete request in time; dropped."); return; }
                bool admin = line.StartsWith("BLOCKSET-UNLOCK ", StringComparison.Ordinal)
                             && HandleIsElevatedAdmin(hClient) && PipeClientIsElevatedAdmin(conn);   // impersonation needs data read first
                Policy p; lock (_gate) { p = _policy; }
                Reply(conn, HandleRequestFrom(p, sid, line, admin));
            }
            finally { if (hClient != IntPtr.Zero) CloseHandle(hClient); }
        }

        static string LeafName(string path)
        {
            int i = path.LastIndexOf('\\');
            string s = (i >= 0) ? path.Substring(i + 1) : path;
            return s.Length > 60 ? s.Substring(0, 60) : s;
        }

        // The user SID in a process's token, or null.
        static string ProcessUserSid(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try { return UserSidOf(h); }
            finally { CloseHandle(h); }
        }
        static string UserSidOf(IntPtr h)
        {
            IntPtr tok = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(h, TOKEN_QUERY, out tok)) return null;
                using (WindowsIdentity wi = new WindowsIdentity(tok))
                    return (wi.User == null) ? null : wi.User.Value;
            }
            catch { return null; }
            finally { if (tok != IntPtr.Zero) CloseHandle(tok); }
        }

        // One line of printable ASCII (no '\n'), at most 'max' characters, within 'timeoutMs'. Null otherwise.
        static string ReadRequestLine(Stream s, int max, int timeoutMs)
        {
            byte[] buf = new byte[max + 1];
            int n = 0;
            Stopwatch sw = Stopwatch.StartNew();
            while (n < buf.Length)
            {
                int left = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (left <= 0) return null;
                IAsyncResult ar = s.BeginRead(buf, n, buf.Length - n, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(left)) return null;      // the caller disposes the stream, ending the read
                int got = s.EndRead(ar);
                if (got <= 0) return null;
                for (int i = n; i < n + got; i++)
                {
                    if (buf[i] == (byte)'\n')
                    {
                        int end = (i > 0 && buf[i - 1] == (byte)'\r') ? i - 1 : i;
                        for (int j = 0; j < end; j++) if (buf[j] < 0x20 || buf[j] > 0x7E) return null;
                        return Encoding.ASCII.GetString(buf, 0, end);
                    }
                }
                n += got;
            }
            return null;                                                  // too long
        }

        // Write one line back, then give the client up to 2 s to read it and hang up.
        static void Reply(Stream s, string text)
        {
            try
            {
                byte[] b = Encoding.UTF8.GetBytes(text.Replace('\r', ' ').Replace('\n', ' ') + "\n");
                IAsyncResult w = s.BeginWrite(b, 0, b.Length, null, null);
                if (!w.AsyncWaitHandle.WaitOne(2000)) return;
                s.EndWrite(w);
                byte[] one = new byte[1];
                IAsyncResult r = s.BeginRead(one, 0, 1, null, null);
                if (r.AsyncWaitHandle.WaitOne(2000)) { try { s.EndRead(r); } catch { } }
            }
            catch { }
        }

        // Dispatch one request from the account 'sid'. Every request only tightens, except BLOCKSET-UNLOCK,
        // which is served only when 'admin' (the client runs elevated as an administrator).
        string HandleRequest(Policy p, string sid, string line) { return HandleRequestFrom(p, sid, line, false); }
        string HandleRequestFrom(Policy p, string sid, string line, bool admin)
        {
            string who = AccountNameForSid(sid);
            if (p == null) return "NO The rules aren't loaded yet.";
            if (line == "FORFEIT")  return RequestForfeit(p, who);
            if (line == "ENDPAUSE") return RequestEndPause(who);
            long endIn;
            if (TryParseShortenPause(line, out endIn)) return RequestShortenPause(p, who, endIn);
            if (line.StartsWith("BLOCKSET-", StringComparison.Ordinal)) return HandleBlocksetRequest(p, who, line, admin);
            long delay, span;
            if (TryParseTempBlockRequest(line, out delay, out span)) return RequestTempBlock(p, who, delay, span);
            int level; long minutes;
            if (TryParseDownloadRequest(line, out level, out minutes)) return RequestDownloads(p, sid, who, level, minutes, 0);
            long dlDelay;
            if (TryParseDelayedDownloadRequest(line, out level, out minutes, out dlDelay)) return RequestDownloads(p, sid, who, level, minutes, dlDelay);
            LogReq("Requests: " + who + " sent an unknown or malformed request.");
            return "NO Unknown request.";
        }

        // Called from the tick: say so (once) if the worker has been stuck for 2 minutes. Enforcement
        // itself is unaffected; only new requests wait.
        void CheckRequestWorker()
        {
            long beat = Interlocked.Read(ref _reqBeatTicks);
            if (beat == 0) return;
            bool stalled = (DateTime.UtcNow.Ticks - beat) > TimeSpan.FromMinutes(2).Ticks;
            if (stalled && !_reqStallLogged)
                Log("Requests: the request worker has not checked in for 2 minutes. Enforcement continues; new requests wait.");
            else if (!stalled && _reqStallLogged)
                Log("Requests: request worker running again.");
            _reqStallLogged = stalled;
        }

        // ----------------------------- timed pause -----------------------------
        // An ADMIN can pause chosen parts of enforcement for a set time: CTRequest relaunches itself
        // elevated (Windows asks for the admin password) and writes HKLM\SOFTWARE\CTEnforcer\Pause, a key
        // a standard account can read but not write. The service honours it only while Pause.Enabled is
        // set in policy.json, and never past SetAtUtc + Pause.MaxMinutes, so even a mistyped "until"
        // can't run long. ANY account may END a pause early from the request window (ENDPAUSE; ending is
        // tightening), or SHORTEN it (SHORTENPAUSE-<n>: end in n minutes, only if that is earlier). Nothing a
        // standard account can do starts or extends a pause.
        // A shortened end is a separate value, EndBy, tied to the exact State it was made for (PauseShorten in
        // CTBlocksets.cs); the admin's State is never rewritten. The pause ends at the earliest of State's end,
        // SetAt + MaxMinutes, and EndBy.
        // Scope bits: 1 website blocks, 2 sign-in schedule (Frozen), 4 window-title agent,
        // 8 self-set commitments (download restrictions, Saturday forfeits, temporary blocks, blocksets), 16 app blocking.
        // Blocksets: each part (programs / websites / titles) pauses with its own bit (16 / 1 / 4) or with 8.
        // Entering a pause lifts the paused parts at once; when it ends, they come back on the next tick
        // (Edge is closed again by the normal rising-edge logic; a blocked user outside hours is acted on).
        // A website pause lifts EVERY website entry (sites and browser-internal pages alike).
        // The ledger is ONE string value, State = "1;<scope>;<setAtUtc>;<untilUtc>" (FILETIMEs), so a reader
        // never sees half of a pause, and replacing a pause never leaves a gap. Once the service sees a State
        // expired or "set in the future" it removes it, so turning the clock back later can't revive it.
        // A RUNNING pause is guarded too (GuardPauseClock): if the clock goes back more than 2 minutes behind
        // the latest time seen during that pause, the pause ends. (Neither needs guarding while the service
        // is stopped: nothing is enforced then, and stopping it already needs an admin.)

        // Pure: the scope in force at nowFt (0 = none), and the effective end (capped at setAt + max).
        static int PauseScopeNow(int scope, long untilFt, long setAtFt, int maxMinutes, long nowFt, out long effUntilFt)
        {
            effUntilFt = 0;
            scope &= PauseAll;
            if (scope == 0 || untilFt <= 0 || setAtFt <= 0) return 0;
            if (setAtFt > nowFt + TimeSpan.TicksPerMinute * 5) return 0;          // "set in the future": not trusted
            long maxTicks = (long)((maxMinutes > 0) ? maxMinutes : PauseDefaultMaxMinutes) * TimeSpan.TicksPerMinute;
            long cap = setAtFt + maxTicks;
            effUntilFt = (untilFt < cap) ? untilFt : cap;
            return (nowFt < effUntilFt) ? scope : 0;
        }

        // Pure: parse State. Anything but exactly "1;<1..31>;<digits>;<digits>" is rejected (=> not paused).
        static bool ParsePauseState(string s, out int scope, out long setAtFt, out long untilFt)
        {
            scope = 0; setAtFt = 0; untilFt = 0;
            if (string.IsNullOrEmpty(s) || s.Length > 64) return false;
            string[] f = s.Split(';');
            if (f.Length != 4 || f[0] != "1") return false;
            System.Globalization.NumberStyles ns = System.Globalization.NumberStyles.None;     // digits only
            System.Globalization.CultureInfo ci = System.Globalization.CultureInfo.InvariantCulture;
            long sc, sa, un;
            if (!long.TryParse(f[1], ns, ci, out sc) || !long.TryParse(f[2], ns, ci, out sa) || !long.TryParse(f[3], ns, ci, out un))
                return false;
            if (sc <= 0 || sc > PauseAll || sa <= 0 || un <= 0) return false;
            scope = (int)sc; setAtFt = sa; untilFt = un;
            return true;
        }

        // Reads the admin-written ledger. Unreadable or malformed => not paused (enforcement continues).
        // staleState: set to the raw State when it parsed but is not in force (expired / set in the future),
        // so the caller can remove it. liveState: the raw State when it IS in force.
        static int ReadPause(Policy p, out long effUntilFt, out string staleState, out string liveState)
        {
            effUntilFt = 0; staleState = null; liveState = null;
            if (p == null || p.Pause == null || !p.Pause.Enabled) return 0;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PauseRegKey, false))
                {
                    if (k == null) return 0;
                    string raw = k.GetValue("State") as string;
                    int scope; long setAt, until;
                    if (!ParsePauseState(raw, out scope, out setAt, out until)) return 0;
                    until = Math.Min(until, PauseShorten.EndFor(raw, k.GetValue(PauseShorten.ValueName)));   // shortened?
                    int now = PauseScopeNow(scope, until, setAt, p.Pause.MaxMinutes, DateTime.UtcNow.ToFileTimeUtc(), out effUntilFt);
                    if (now == 0) staleState = raw; else liveState = raw;
                    return now;
                }
            }
            catch { effUntilFt = 0; staleState = null; liveState = null; return 0; }
        }

        // Remove a State that is over -- only if it is still the same value we judged (never a newer pause;
        // the check and the delete are two steps, so in the worst case a just-written pause is removed too,
        // which fails closed and shows as "not paused").
        void RemoveStalePause(string stale)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PauseRegKey, true))
                {
                    if (k == null) return;
                    if (!string.Equals(k.GetValue("State") as string, stale, StringComparison.Ordinal)) return;
                    k.DeleteValue("State", false);                      // first: a State must never outlive its EndBy
                    k.DeleteValue("Seen", false);
                    k.DeleteValue(PauseShorten.ValueName, false);
                }
                if (!string.Equals(_pauseStaleSeen, stale, StringComparison.Ordinal))
                    Log("Pause: removed a pause record that is over.");
                _pauseStaleSeen = stale;
            }
            catch (Exception ex)
            {
                if (!string.Equals(_pauseStaleSeen, stale, StringComparison.Ordinal))
                    Log("Pause: couldn't remove an expired pause record (it is ignored anyway): " + ex.Message);
                _pauseStaleSeen = stale;
            }
        }

        static string PauseScopeText(int scope)
        {
            List<string> parts = new List<string>();
            if ((scope & PauseWeb) != 0)    parts.Add("website blocks");
            if ((scope & PauseFrozen) != 0) parts.Add("sign-in schedule");
            if ((scope & PauseTitle) != 0)  parts.Add("window-title blocking");
            if ((scope & PauseSelf) != 0)   parts.Add("self-set commitments (download limits, forfeits, temporary blocks, blocksets)");
            if ((scope & PauseApps) != 0)   parts.Add("app blocking");
            return parts.Count == 0 ? "nothing" : string.Join(", ", parts.ToArray());
        }

        // Called once per tick: returns the scope in force, logs transitions, and lifts newly paused parts.
        int CurrentPause(Policy p)
        {
            long untilFt; string stale, live;
            int scope = ReadPause(p, out untilFt, out stale, out live);
            if (stale != null) RemoveStalePause(stale);
            scope = GuardPauseClock(scope, live, DateTime.UtcNow.ToFileTimeUtc());
            int started = scope & ~_pausedScope, ended = _pausedScope & ~scope;
            if (started != 0)
            {
                Log("Pause: " + PauseScopeText(started) + " paused until "
                    + DateTime.FromFileTimeUtc(untilFt).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss") + " (admin-set).");
                // Website blocks need nothing here: this tick's EnforceWebsiteBlocks/EnforceUserWeb run in the
                // paused mode, write empty block lists (also for accounts that sign in later), and keep
                // _userWebPrev empty, so resuming closes Edge by the normal rising edge.
                if ((started & PauseTitle) != 0) { try { KillAgents(); } catch { } }
            }
            if (ended != 0) Log("Pause: ended for " + PauseScopeText(ended) + "; enforcement resumes.");
            _pausedScope = scope;
            return scope;
        }

        // A running pause is timed on the wall clock. Keep the latest clock time seen during THIS pause (its exact
        // State) in memory and in the key as Seen = "<State>|<FILETIME>", so it survives a service restart or
        // reboot. If the clock is ever more than 2 minutes behind that mark, the pause ends now: moving the clock
        // back can't lengthen it. Small backward steps from time sync stay well inside the 2 minutes.
        long _pauseHighFt; string _pauseHighRaw, _pauseEndedRaw; int _pauseSeenTick; bool _pauseSeenDirty;
        int GuardPauseClock(int scope, string live, long nowFt)
        {
            if (scope == 0 || live == null) { _pauseHighFt = 0; _pauseHighRaw = null; _pauseSeenTick = 0; return 0; }
            if (string.Equals(live, _pauseEndedRaw, StringComparison.Ordinal)) return 0;   // ended for a clock jump: never again
            if (!string.Equals(live, _pauseHighRaw, StringComparison.Ordinal))
            {
                _pauseHighRaw = live;
                long seen = ReadSeenMark(live);
                _pauseHighFt = (seen > nowFt) ? seen : nowFt;
                _pauseSeenDirty = true; _pauseSeenTick = 0;               // write this pause's first mark now
            }
            if (PauseClockWentBack(_pauseHighFt, nowFt))
            {
                Log("Pause: the clock moved back during a pause; the pause ends now.");
                _pauseEndedRaw = live;
                _pauseHighFt = 0; _pauseHighRaw = null;
                RemoveStalePause(live);
                return 0;
            }
            if (nowFt > _pauseHighFt) { _pauseHighFt = nowFt; _pauseSeenDirty = true; }
            if (_pauseSeenTick == 0 || (_pauseSeenDirty && TickAge(_pauseSeenTick) >= 60000))   // at most once a minute
            {
                if (WriteSeenMark(live, _pauseHighFt)) { _pauseSeenDirty = false; _pauseSeenTick = Environment.TickCount | 1; }
            }
            return scope;
        }
        // Pure: more than 2 minutes behind the high-water mark?
        static bool PauseClockWentBack(long highFt, long nowFt) { return highFt > 0 && nowFt < highFt - TimeSpan.TicksPerMinute * 2; }

        static long ReadSeenMark(string live)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PauseRegKey, false))
                {
                    if (k == null) return 0;
                    string v = k.GetValue("Seen") as string;
                    if (v == null || !v.StartsWith(live + "|", StringComparison.Ordinal)) return 0;   // a different pause's mark
                    long ft;
                    return long.TryParse(v.Substring(live.Length + 1), System.Globalization.NumberStyles.None,
                                         System.Globalization.CultureInfo.InvariantCulture, out ft) ? ft : 0;
                }
            }
            catch { return 0; }
        }
        static bool WriteSeenMark(string live, long ft)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PauseRegKey, true))
                {
                    if (k == null || !string.Equals(k.GetValue("State") as string, live, StringComparison.Ordinal)) return false;
                    k.SetValue("Seen", live + "|" + ft.ToString(System.Globalization.CultureInfo.InvariantCulture), RegistryValueKind.String);
                    return true;
                }
            }
            catch { return false; }
        }

        // Request: ANY account may end a pause early (ending only tightens). Works even with Pause.Enabled
        // off, so a stray record can always be cleared from the window.
        string RequestEndPause(string who)
        {
            try
            {
                bool had, exists;
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PauseRegKey, false))
                {
                    exists = (k != null);
                    had = exists && (k.GetValue("State") != null);
                }
                if (exists) Registry.LocalMachine.DeleteSubKeyTree(PauseRegKey, false);
                LogAccepted(had ? ("Pause: ended early by " + who + ".") : ("Pause: end asked for by " + who + " but no pause was set."));
                return had ? "OK The pause has ended. Everything is enforced again." : "OK No pause was set.";
            }
            catch (Exception ex) { LogReq("Pause: end-request error: " + ex.Message); return "NO Couldn't end the pause: " + ex.Message; }
        }

        // Request: ANY account may make a running pause end sooner: in 'minutes' from now, if that is earlier than it
        // ends now. Only ever moves the end earlier; there is no request that moves it later.
        static readonly System.Text.RegularExpressions.Regex ShortenPauseRx = new System.Text.RegularExpressions.Regex(
            @"^SHORTENPAUSE-([0-9]{1,5})\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        static bool TryParseShortenPause(string line, out long minutes)
        {
            minutes = 0;
            if (string.IsNullOrEmpty(line)) return false;
            System.Text.RegularExpressions.Match m = ShortenPauseRx.Match(line);
            if (!m.Success) return false;
            minutes = long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            return minutes >= 1;                                         // ending at once is ENDPAUSE
        }

        string RequestShortenPause(Policy p, string who, long minutes)
        {
            try
            {
                long endFt; string stale, live;
                if (ReadPause(p, out endFt, out stale, out live) == 0) return "NO Nothing is paused right now.";
                long want = DateTime.UtcNow.AddMinutes(minutes).ToFileTimeUtc();
                if (want >= endFt) return "NO The pause already ends sooner than that, at " + BsTime(endFt) + ". It can be shortened, not lengthened.";
                if (!WriteEndBy(live, want)) return "NO The pause ended or was replaced just now; press Refresh.";
                LogAccepted("Pause: shortened by " + who + "; it ends at " + BsTime(want) + " instead of " + BsTime(endFt) + ".");
                return "OK The pause now ends at " + BsTime(want) + " (it was " + BsTime(endFt) + ").";
            }
            catch (Exception ex) { LogReq("Pause: shorten-request error: " + ex.Message); return "NO Couldn't shorten the pause: " + ex.Message; }
        }
        // Written only while 'live' is still the recorded pause. If it is replaced or removed right after the check, the
        // value is left behind but means nothing: it is tied to 'live'.
        static bool WriteEndBy(string live, long endFt)
        {
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PauseRegKey, true))
            {
                if (k == null || !string.Equals(k.GetValue("State") as string, live, StringComparison.Ordinal)) return false;
                k.SetValue(PauseShorten.ValueName, PauseShorten.Format(live, endFt), RegistryValueKind.String);
                return true;
            }
        }

        static string AccountNameForSid(string sid)
        {
            if (sid == null) return "unknown account";
            try { return new SecurityIdentifier(sid).Translate(typeof(NTAccount)).Value; } catch { return sid; }
        }

        // ------------------------------ blocksets ------------------------------
        // A blockset blocks chosen programs, window titles and websites for chosen accounts (Blocksets.Users,
        // e.g. UserA and UserB), either on a weekly grid of half-hour slots (local time) or once: "starts in x
        // minutes, lasts y minutes". ANY account can make one from the request window. While it is LOCKED (until
        // a date picked when it was made; a one-time blockset until it ends) a change is accepted only if it is at
        // least as strict (BlocksetLogic.CheckStricter: nothing removed, no slot unblocked, lock not shortened), and
        // it can't be deleted. After the lock date any account may change or delete it. Before then only an
        // administrator can unlock it: the request window, elevated with the admin password, sends
        // BLOCKSET-UNLOCK, which is served only when the client process is an elevated administrator.
        // The rules shared with the window and the title agent are in CTBlocksets.cs (BlocksetLogic).
        // Ledger: HKLM\SOFTWARE\CTEnforcer\Blocksets, ONE JSON string value per blockset (admin-write only),
        // so a reader never sees half of a change. While a blockset is in force:
        //   programs -- stopped by this service when they run as one of its accounts;
        //   websites -- added to that account's Edge URLBlocklist (the per-user website mechanism);
        //   titles   -- written to HKLM\SOFTWARE\CTEnforcer\LiveTitles (value = account), read by CTTitleAgent.
        // Never touched (BlocksetLogic.IsProtected): processes at HIGH integrity or above, anything under
        // %SystemRoot%, a process whose path or integrity can't be read, CTEnforcer's and Cold Turkey's own
        // programs and install folders (Cold Turkey's helper runs as the user: a blockset must not become a way
        // to stop it), Blocksets.ProtectedFolders, and the core Windows shell/session processes. Location, not publisher, is the test: Windows' own programs are
        // catalog-signed (no signature inside the file), and only administrators can write under %SystemRoot%.
        // An admin pause of a part (16 apps / 1 websites / 4 titles) or of self-set commitments (8) pauses that
        // part of every blockset; the blockset's own clock keeps running.
        const string BlocksetRegKey   = BlocksetLogic.RegKey;
        const string LiveTitlesRegKey = @"SOFTWARE\CTEnforcer\LiveTitles";
        const int    BsDefaultMaxLockDays = 365, BsDefaultMaxCount = 50, BsDefaultMaxOnceDelay = 1440, BsDefaultMaxOnceMinutes = 10080;
        const int    BsCeiling = 99999;
        const int    MaxRequestLine = 262144;      // a BLOCKSET-SAVE line carries a whole blockset (base64 JSON)
        static readonly object _bsGate = new object();
        List<Blockset> _bsCache = new List<Blockset>();
        int _bsReadTick; volatile bool _bsDirty = true; bool _bsReadFailLogged;
        HashSet<string> _bsWasActive = new HashSet<string>(StringComparer.Ordinal);       // ids in force last tick (log changes)
        Dictionary<string,string> _liveTitlesWritten;                                    // account -> patterns written (null = full sync)
        HashSet<string> _liveTitleUsers = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool _liveTitlesFailLogged;
        Dictionary<string,DateTime> _bsActLog = new Dictionary<string,DateTime>(StringComparer.Ordinal);

        static bool BsOn(Policy p) { return p != null && p.Blocksets != null && p.Blocksets.Enabled; }
        static int BsMaxLockDays(BlocksetPolicy b)   { return Math.Min(3650, (b != null && b.MaxLockDays > 0) ? b.MaxLockDays : BsDefaultMaxLockDays); }
        static int BsMaxCount(BlocksetPolicy b)      { return Math.Min(200, (b != null && b.MaxBlocksets > 0) ? b.MaxBlocksets : BsDefaultMaxCount); }
        static int BsMaxOnceDelay(BlocksetPolicy b)  { return Math.Min(BsCeiling, (b != null && b.MaxOnceDelayMinutes > 0) ? b.MaxOnceDelayMinutes : BsDefaultMaxOnceDelay); }
        static int BsMaxOnceMinutes(BlocksetPolicy b){ return Math.Min(BsCeiling, (b != null && b.MaxOnceMinutes > 0) ? b.MaxOnceMinutes : BsDefaultMaxOnceMinutes); }
        static string BsTime(long ft)
        {
            try { return DateTime.FromFileTimeUtc(ft).ToLocalTime().ToString("ddd d MMM yyyy HH:mm", System.Globalization.CultureInfo.InvariantCulture); }
            catch { return "?"; }
        }

        // Pure: turn an edit from the window into the blockset to store. existing = the stored blockset with
        // that Id (null for a new one); count = how many are stored now. Returns null and sets result, or a reason.
        static string BuildBlockset(BlocksetPolicy bp, BlocksetEdit e, Blockset existing, int count, long nowFt, string who, out Blockset result)
        {
            result = null;
            if (e == null) return "Nothing to save.";
            long maxLockFt = nowFt + TimeSpan.FromDays(BsMaxLockDays(bp)).Ticks;
            string lockRange = "The lock date must be in the future and at most " + BsMaxLockDays(bp) + " days away.";
            Blockset b = new Blockset();
            b.Name = e.Name; b.Users = e.Users; b.Apps = e.Apps; b.Titles = e.Titles; b.Sites = e.Sites;
            if (string.IsNullOrEmpty(e.Id))
            {
                if (count >= BsMaxCount(bp)) return "There are already " + count + " blocksets, the most allowed. Delete one that isn't locked first.";
                b.Kind = e.Kind;
                if (e.Kind == "weekly")
                {
                    b.Week = e.Week;
                    if (e.LockUntilUtc != 0 && (e.LockUntilUtc <= nowFt || e.LockUntilUtc > maxLockFt)) return lockRange;
                    b.LockUntilUtc = e.LockUntilUtc;
                }
                else if (e.Kind == "once")
                {
                    if (e.StartInMinutes < 0 || e.StartInMinutes > BsMaxOnceDelay(bp)) return "The latest start allowed is in " + BsMaxOnceDelay(bp) + " minutes.";
                    if (e.Minutes < 1 || e.Minutes > BsMaxOnceMinutes(bp)) return "A one-time blockset lasts 1 to " + BsMaxOnceMinutes(bp) + " minutes.";
                    b.StartUtc = nowFt + (long)e.StartInMinutes * TimeSpan.TicksPerMinute;
                    b.EndUtc   = b.StartUtc + (long)e.Minutes * TimeSpan.TicksPerMinute;
                    b.LockUntilUtc = b.EndUtc;                                   // can't be cancelled or shortened, even before it starts
                }
                else return "Unknown kind of blockset.";
                b.Id = "B" + nowFt.ToString(System.Globalization.CultureInfo.InvariantCulture);
                b.Rev = 1; b.CreatedBy = who; b.CreatedUtc = nowFt;
            }
            else
            {
                if (existing == null) return "That blockset no longer exists.";
                if (e.Rev != existing.Rev) return "It was changed since you opened it. Close the editor and open it again.";
                if (e.Kind != existing.Kind) return "A blockset's kind can't change; make a new one instead.";
                b.Id = existing.Id; b.Kind = existing.Kind; b.Rev = existing.Rev + 1;
                b.CreatedBy = existing.CreatedBy; b.CreatedUtc = existing.CreatedUtc;
                if (b.Kind == "weekly")
                {
                    b.Week = e.Week;
                    b.LockUntilUtc = e.LockUntilUtc;
                    if (b.LockUntilUtc != existing.LockUntilUtc && b.LockUntilUtc != 0 && (b.LockUntilUtc <= nowFt || b.LockUntilUtc > maxLockFt)) return lockRange;
                }
                else { b.StartUtc = existing.StartUtc; b.EndUtc = existing.EndUtc; b.LockUntilUtc = existing.LockUntilUtc; }   // times never change
            }
            b.ChangedBy = who; b.ChangedUtc = nowFt;
            string err = BlocksetLogic.Normalize(b, (bp != null) ? bp.Users : null);
            if (err != null) return err;
            // Who added each item: kept from the stored blockset, the creator for items it held before attribution
            // existed, and this account for anything new.
            b.AddedBy = new Dictionary<string, string>(StringComparer.Ordinal);
            AttributeItems(b, existing, 'a', b.Apps, who);
            AttributeItems(b, existing, 't', b.Titles, who);
            AttributeItems(b, existing, 's', b.Sites, who);
            // LockedFromRev: kept through a change made while locked; otherwise this revision if it is locked now.
            if (existing != null && BlocksetLogic.IsLocked(existing, nowFt)) b.LockedFromRev = existing.LockedFromRev;
            else b.LockedFromRev = BlocksetLogic.IsLocked(b, nowFt) ? b.Rev : 0;
            if (existing != null && BlocksetLogic.IsLocked(existing, nowFt))
            {
                string why = BlocksetLogic.CheckStricter(existing, b);
                if (why != null) return "It's locked until " + BsTime(existing.LockUntilUtc) + ", so it can only be made stricter: " + why + ".";
            }
            result = b;
            return null;
        }

        // Limits across ALL stored blocksets, so no one -- and no pile of blocksets -- can slow enforcement down or push
        // the admin's own website entries past Edge's limit. Per account named: at most BsAppsPerAccount programs,
        // BsTitlesPerAccount titles, and websites up to what Edge has room for after the policy's own entries.
        // A change is refused only if it RAISES a total that is over its limit (so an account already over a limit
        // after a policy change can still rename or tidy). New blocksets: each creating account may own at most half
        // of MaxBlocksets, so one account can't use up the space the other needs.
        // The stored form must also stay under BlocksetLogic.MaxStoredJson.
        const int BsAppsPerAccount = 1000, BsTitlesPerAccount = 1000;   // large: matching is cheap, and a low cap would be a lever
        static string CheckBudgets(Policy p, List<Blockset> all, Blockset existing, Blockset b, string who)
        {
            if (BlocksetLogic.ToJson(b).Length > BlocksetLogic.MaxStoredJson) return "That's too much text for one blockset. Split it into two.";
            long nowU = DateTime.UtcNow.ToFileTimeUtc();
            foreach (Blockset x in all)        // names are what the administrator reads when asked to unlock: keep them unique
                if (x.Id != b.Id && !(x.Kind == "once" && x.EndUtc <= nowU && !BlocksetLogic.IsLocked(x, nowU))
                    && string.Equals((x.Name ?? "").Trim(), b.Name, StringComparison.OrdinalIgnoreCase))
                    return "There is already a blockset called \"" + b.Name + "\". Pick another name.";
            if (existing == null)
            {
                int mine = 0;
                foreach (Blockset x in all) if (string.Equals(x.CreatedBy, who, StringComparison.OrdinalIgnoreCase)) mine++;
                int share = Math.Max(1, BsMaxCount(p.Blocksets) / 2);
                if (mine >= share) return "This account already has " + mine + " blocksets, its share of the " + BsMaxCount(p.Blocksets) + " allowed. Delete one that isn't locked first.";
            }
            foreach (string u in b.Users)
            {
                int[] before = AccountTotals(all, u, null, null, null), after = AccountTotals(all, u, b.Id, b, null);
                int siteRoom = EdgeListLimit - PolicyDomainCount(p, u);
                if (after[0] > BsAppsPerAccount && after[0] > before[0]) return "Blocksets for " + u + " would list " + after[0] + " programs; the most is " + BsAppsPerAccount + ".";
                if (after[1] > BsTitlesPerAccount && after[1] > before[1]) return "Blocksets for " + u + " would list " + after[1] + " window titles; the most is " + BsTitlesPerAccount + ".";
                if (after[2] > siteRoom && after[2] > before[2]) return "Blocksets for " + u + " would list " + after[2] + " websites; Edge has room for " + Math.Max(0, siteRoom) + " beside the rules' own entries.";
                // Each account may ADD at most half of each limit (counted per item, whichever blockset it is in), so
                // what one account adds -- even to the other account's blocksets -- can never use up the other's room.
                int[] mineBefore = AccountTotals(all, u, null, null, who), mineAfter = AccountTotals(all, u, b.Id, b, who);
                if (mineAfter[0] > BsAppsPerAccount / 2 && mineAfter[0] > mineBefore[0]) return "Your blocksets for " + u + " would list " + mineAfter[0] + " programs; each account may use half of the " + BsAppsPerAccount + ".";
                if (mineAfter[1] > BsTitlesPerAccount / 2 && mineAfter[1] > mineBefore[1]) return "Your blocksets for " + u + " would list " + mineAfter[1] + " window titles; each account may use half of the " + BsTitlesPerAccount + ".";
                if (mineAfter[2] > Math.Max(0, siteRoom) / 2 && mineAfter[2] > mineBefore[2]) return "Your blocksets for " + u + " would list " + mineAfter[2] + " websites; each account may use half of the " + Math.Max(0, siteRoom) + " Edge has room for.";
            }
            return null;
        }
        // Programs, titles, websites in all blocksets naming 'user' (distinct, any case), with 'replace' standing in
        // for the stored blockset 'replaceId' (or added, if new).
        static void AttributeItems(Blockset b, Blockset existing, char kind, string[] items, string who)
        {
            if (items == null || b.Users == null) return;
            foreach (string u in b.Users)
            {
                // an account the stored blockset didn't name yet: everything in it is charged, for that account, to
                // the one adding the account
                bool hadUser = existing != null && BlocksetLogic.Has(existing.Users, u);
                string[] old = (existing == null) ? null : (kind == 'a') ? existing.Apps : (kind == 't') ? existing.Titles : existing.Sites;
                foreach (string it in items)
                {
                    string item = BlocksetLogic.ItemKey(kind, it), key = BlocksetLogic.AttrKey(u, kind, it), by = null;
                    if (hadUser)
                    {
                        bool had = false;
                        if (old != null) foreach (string o in old) if (BlocksetLogic.ItemKey(kind, o) == item) { had = true; break; }
                        if (had) by = AdderOf(existing, u, kind, it);
                    }
                    b.AddedBy[key] = by ?? who;
                }
            }
        }
        static string AdderOf(Blockset x, string user, char kind, string item)
        {
            string by;
            if (x.AddedBy != null)
            {
                if (x.AddedBy.TryGetValue(BlocksetLogic.AttrKey(user, kind, item), out by) && by != null) return by;
                if (x.AddedBy.TryGetValue(BlocksetLogic.ItemKey(kind, item), out by) && by != null) return by;   // 4 Dec form
            }
            return x.CreatedBy;
        }

        // creator: count only items that account added (null = all).
        static int[] AccountTotals(List<Blockset> all, string user, string replaceId, Blockset replace, string creator)
        {
            HashSet<string> a = new HashSet<string>(StringComparer.OrdinalIgnoreCase), t = new HashSet<string>(BlocksetLogic.Folded),
                            w = new HashSet<string>(BlocksetLogic.Sites);
            List<Blockset> list = new List<Blockset>();
            bool placed = false;
            foreach (Blockset x in all)
                if (replaceId != null && x.Id == replaceId) { list.Add(replace); placed = true; } else list.Add(x);
            if (replace != null && !placed) list.Add(replace);
            long now = DateTime.UtcNow.ToFileTimeUtc();
            foreach (Blockset x in list)
            {
                if (x == null || !BlocksetLogic.Has(x.Users, user)) continue;
                if (x.Kind == "once" && x.EndUtc <= now && x != replace) continue;   // ended one-time blocksets don't count
                if (x.Apps != null) foreach (string i in x.Apps) if (creator == null || Same(AdderOf(x, user, 'a', i), creator)) a.Add(i);
                if (x.Titles != null) foreach (string i in x.Titles) if (creator == null || Same(AdderOf(x, user, 't', i), creator)) t.Add(i);
                if (x.Sites != null) foreach (string i in x.Sites) if (creator == null || Same(AdderOf(x, user, 's', i), creator)) w.Add(i);
            }
            return new int[] { a.Count, t.Count, w.Count };
        }
        static bool Same(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
        // Domains the policy's own per-account rules can put in this account's Edge list.
        static int PolicyDomainCount(Policy p, string user)
        {
            HashSet<string> d = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (p != null && p.UserWebRules != null)
                foreach (UserWebRule r in p.UserWebRules)
                {
                    if (r == null || r.Domains == null) continue;
                    bool mine = false;
                    foreach (string u in RuleUsers(r)) if (string.Equals(u, user, StringComparison.OrdinalIgnoreCase)) mine = true;
                    if (mine) foreach (string x in r.Domains) if (!string.IsNullOrEmpty(x)) d.Add(x.Trim());
                }
            return d.Count;
        }
        static List<Blockset> ReadAllIn(RegistryKey k)
        {
            List<Blockset> r = new List<Blockset>();
            foreach (string n in k.GetValueNames()) { Blockset b = ReadBlockset(k, n); if (b != null) r.Add(b); }
            return r;
        }

        static readonly System.Text.RegularExpressions.Regex BsSaveRx = new System.Text.RegularExpressions.Regex(
            @"^BLOCKSET-SAVE ([A-Za-z0-9+/]+={0,2})\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        static readonly System.Text.RegularExpressions.Regex BsDeleteRx = new System.Text.RegularExpressions.Regex(
            @"^BLOCKSET-DELETE (B[0-9]{1,19}) ([0-9]{1,9})\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        static readonly System.Text.RegularExpressions.Regex BsUnlockRx = new System.Text.RegularExpressions.Regex(
            @"^BLOCKSET-UNLOCK (B[0-9]{1,19}) ([0-9]{1,9})\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        string HandleBlocksetRequest(Policy p, string who, string line, bool admin)
        {
            System.Text.RegularExpressions.Match m = BsSaveRx.Match(line);
            if (m.Success) return RequestBlocksetSave(p, who, m.Groups[1].Value);
            m = BsDeleteRx.Match(line);
            if (m.Success) return RequestBlocksetDelete(p, who, m.Groups[1].Value, int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture));
            m = BsUnlockRx.Match(line);
            if (m.Success) return RequestBlocksetUnlock(who, m.Groups[1].Value, int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture), admin);
            LogReq("Blockset: " + who + " sent a malformed blockset request.");
            return "NO Unknown request.";
        }

        static Blockset ReadBlockset(RegistryKey k, string id)
        {
            Blockset b = BlocksetLogic.FromJson(k.GetValue(id) as string);
            return (b != null && b.Id == id) ? b : null;
        }

        string RequestBlocksetSave(Policy p, string who, string b64)
        {
            if (!BsOn(p)) return "NO Blocksets are turned off in the rules.";
            BlocksetEdit e;
            try { e = new JavaScriptSerializer().Deserialize<BlocksetEdit>(Encoding.UTF8.GetString(Convert.FromBase64String(b64))); }
            catch { LogReq("Blockset: an unreadable save request from " + who + "."); return "NO The request was unreadable."; }
            try
            {
                lock (_bsGate)
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(BlocksetRegKey))
                {
                    if (k == null) return "NO Couldn't open the blockset ledger.";
                    long now = DateTime.UtcNow.ToFileTimeUtc();
                    Blockset existing = (e != null && !string.IsNullOrEmpty(e.Id)) ? ReadBlockset(k, e.Id) : null;
                    Blockset b;
                    string err = BuildBlockset(p.Blocksets, e, existing, k.ValueCount, now, who, out b);
                    if (err == null) err = CheckBudgets(p, ReadAllIn(k), existing, b, who);
                    if (err != null) { LogReq("Blockset: a save from " + who + " was refused: " + err); return "NO " + err; }
                    if (existing == null)
                        for (long n = now; k.GetValue(b.Id) != null; ) b.Id = "B" + (++n).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    k.SetValue(b.Id, BlocksetLogic.ToJson(b), RegistryValueKind.String);
                    _bsDirty = true;
                    string what = "\"" + b.Name + "\" (" + BsSummary(b) + ")";
                    LogAccepted("Blockset: " + who + (existing == null ? " made " : " changed ") + what + ".");
                    string lockText = BlocksetLogic.IsLocked(b, now) ? (" It's locked until " + BsTime(b.LockUntilUtc) + ".") : "";
                    return "OK " + (existing == null ? "Saved " : "Updated ") + "\"" + b.Name + "\"." + lockText;
                }
            }
            catch (Exception ex) { LogReq("Blockset: save error " + ex.Message); return "NO Couldn't save the blockset: " + ex.Message; }
        }

        string RequestBlocksetDelete(Policy p, string who, string id, int rev)
        {
            if (!BsOn(p)) return "NO Blocksets are turned off in the rules.";
            try
            {
                lock (_bsGate)
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(BlocksetRegKey, true))
                {
                    Blockset b = (k == null) ? null : ReadBlockset(k, id);
                    if (b == null) return "NO That blockset no longer exists.";
                    if (b.Rev != rev) return "NO It was changed since you opened the list. Refresh and try again.";
                    long now = DateTime.UtcNow.ToFileTimeUtc();
                    if (BlocksetLogic.IsLocked(b, now))
                    {
                        LogReq("Blockset: " + who + " tried to delete \"" + b.Name + "\", which is locked.");
                        return "NO \"" + b.Name + "\" is locked until " + BsTime(b.LockUntilUtc) + ". It can be deleted after that, or an administrator can unlock it.";
                    }
                    k.DeleteValue(id, false);
                    _bsDirty = true;
                    LogAccepted("Blockset: " + who + " deleted \"" + b.Name + "\" (" + BsSummary(b) + ").");
                    return "OK Deleted \"" + b.Name + "\".";
                }
            }
            catch (Exception ex) { LogReq("Blockset: delete error " + ex.Message); return "NO Couldn't delete the blockset: " + ex.Message; }
        }

        // ADMIN only: the lock ends now (any account may then change or delete the blockset). Works even with
        // the feature switched off, so an administrator can always clear a lock.
        string RequestBlocksetUnlock(string who, string id, int rev, bool admin)
        {
            if (!admin)
            {
                LogReq("Blockset: " + who + " asked to unlock " + id + " without administrator rights; refused.");
                return "NO Only an administrator can unlock a blockset early.";
            }
            try
            {
                lock (_bsGate)
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(BlocksetRegKey, true))
                {
                    Blockset b = (k == null) ? null : ReadBlockset(k, id);
                    if (b == null) return "NO That blockset no longer exists.";
                    if (!BlocksetLogic.UnlockRevisionOk(b, rev)) return "NO \"" + b.Name + "\" changed after it was shown to the administrator. Ask again.";
                    long now = DateTime.UtcNow.ToFileTimeUtc();
                    if (!BlocksetLogic.IsLocked(b, now)) return "OK \"" + b.Name + "\" isn't locked.";
                    b.LockUntilUtc = 0; b.LockedFromRev = 0; b.Rev++; b.ChangedBy = who + " (administrator unlock)"; b.ChangedUtc = now;
                    k.SetValue(id, BlocksetLogic.ToJson(b), RegistryValueKind.String);
                    _bsDirty = true;
                    LogAccepted("Blockset: administrator " + who + " unlocked \"" + b.Name + "\".");
                    return "OK Unlocked \"" + b.Name + "\". Any account can now change or delete it.";
                }
            }
            catch (Exception ex) { LogReq("Blockset: unlock error " + ex.Message); return "NO Couldn't unlock the blockset: " + ex.Message; }
        }

        // True if the process (held open by the caller) runs elevated as an administrator: HIGH integrity or above,
        // an ENABLED Administrators group, and not SYSTEM itself.
        static bool HandleIsElevatedAdmin(IntPtr h)
        {
            if (h == IntPtr.Zero) return false;
            IntPtr tok = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(h, TOKEN_QUERY | 0x2 /* TOKEN_DUPLICATE, for the membership check */, out tok)) return false;
                if (TokenIntegrity(tok) < SECURITY_MANDATORY_HIGH_RID) return false;
                using (WindowsIdentity wi = new WindowsIdentity(tok))
                    return IsAdminNotSystem(wi);
            }
            catch { return false; }
            finally { if (tok != IntPtr.Zero) CloseHandle(tok); }
        }

        // The same test on the token the client connected with (the pipe's own record of who is on the other end).
        static bool PipeClientIsElevatedAdmin(NamedPipeServerStream conn)
        {
            bool ok = false;
            try
            {
                conn.RunAsClient(delegate
                {
                    using (WindowsIdentity wi = WindowsIdentity.GetCurrent(true))   // the THREAD token only; null if not impersonating
                    {
                        if (wi == null) return;
                        if (TokenIntegrity(wi.Token) < SECURITY_MANDATORY_HIGH_RID) return;
                        ok = IsAdminNotSystem(wi);
                    }
                });
            }
            catch { ok = false; }
            return ok;
        }
        static bool IsAdminNotSystem(WindowsIdentity wi)
        {
            if (wi.User == null || wi.User.IsWellKnown(WellKnownSidType.LocalSystemSid)) return false;
            return new WindowsPrincipal(wi).IsInRole(WindowsBuiltInRole.Administrator);
        }

        static string BsSummary(Blockset b)
        {
            string when = (b.Kind == "once") ? ("once, " + BsTime(b.StartUtc) + " to " + BsTime(b.EndUtc))
                                             : ("weekly: " + BlocksetLogic.DescribeWeek(b.Week));
            if (when.Length > 300) when = when.Substring(0, 300) + "...";
            return "for " + string.Join("/", b.Users ?? new string[0]) + "; " + (b.Apps == null ? 0 : b.Apps.Length) + " program(s), "
                 + (b.Titles == null ? 0 : b.Titles.Length) + " title(s), " + (b.Sites == null ? 0 : b.Sites.Length) + " website(s); " + when
                 + (b.LockUntilUtc > 0 ? ("; locked until " + BsTime(b.LockUntilUtc)) : "; not locked");
        }

        // Milliseconds since an earlier Environment.TickCount reading. The counter wraps every 49.7 days, and a plain
        // difference is negative for any gap of 24.9 to 49.7 days; that is "long ago", never "just now". (A reading up
        // to a second ahead, from another thread or a rounded mark, is 0.)
        static int TickAge(int since) { return TickAgeAt(since, Environment.TickCount); }
        static int TickAgeAt(int since, int now) { int d = unchecked(now - since); return d >= 0 ? d : (d > -1000) ? 0 : int.MaxValue; }

        // The stored blocksets, re-read when one was saved here and every 30 s (to see an admin's direct edit).
        List<Blockset> CurrentBlocksets(Policy p)
        {
            if (!BsOn(p)) return new List<Blockset>();
            int t = Environment.TickCount;
            if (_bsDirty || _bsReadTick == 0 || TickAge(_bsReadTick) >= 30000)
            {
                _bsDirty = false;                       // cleared first: a save during the read marks it again
                try { _bsCache = ReadAllCached(); _bsReadFailLogged = false; }
                catch (Exception ex)
                {
                    if (!_bsReadFailLogged) Log("Blockset: couldn't read the ledger (keeping the last copy): " + ex.Message);
                    _bsReadFailLogged = true;
                }
                _bsReadTick = t | 1;
            }
            return _bsCache;
        }

        // Like BlocksetLogic.ReadAll, but a value whose text hasn't changed since the last read isn't parsed again.
        Dictionary<string, KeyValuePair<string, Blockset>> _bsParsed = new Dictionary<string, KeyValuePair<string, Blockset>>(StringComparer.Ordinal);
        List<Blockset> ReadAllCached()
        {
            List<Blockset> r = new List<Blockset>();
            Dictionary<string, KeyValuePair<string, Blockset>> next = new Dictionary<string, KeyValuePair<string, Blockset>>(StringComparer.Ordinal);
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(BlocksetRegKey, false))
            {
                if (k != null)
                    foreach (string n in k.GetValueNames())
                    {
                        string raw = k.GetValue(n) as string;
                        if (raw == null) continue;
                        KeyValuePair<string, Blockset> had;
                        Blockset b = (_bsParsed.TryGetValue(n, out had) && had.Key == raw) ? had.Value : BlocksetLogic.FromJson(raw);
                        if (b != null && b.Id != n) b = null;
                        next[n] = new KeyValuePair<string, Blockset>(raw, b);
                        if (b != null) r.Add(b);
                    }
            }
            _bsParsed = next;
            r.Sort(delegate(Blockset x, Blockset y) { return string.CompareOrdinal(x.Id, y.Id); });
            return r;
        }

        // Those in force now (feature off => none). Logs each blockset starting and ending.
        List<Blockset> ActiveBlocksets(Policy p, List<Blockset> all, DateTime local, long nowFt)
        {
            List<Blockset> r = new List<Blockset>();
            HashSet<string> ids = new HashSet<string>(StringComparer.Ordinal);
            if (BsOn(p) && all != null)
                foreach (Blockset b in all)
                    if (BlocksetLogic.ActiveAt(b, local, nowFt)) { r.Add(b); ids.Add(b.Id); }
            foreach (Blockset b in r)
                if (!_bsWasActive.Contains(b.Id)) Log("Blockset: \"" + b.Name + "\" is in force (" + BsSummary(b) + ").");
            foreach (string id in _bsWasActive)
                if (!ids.Contains(id)) Log("Blockset: " + id + " is no longer in force.");
            _bsWasActive = ids;
            return r;
        }

        // Stop a listed program when it runs as one of the blockset's accounts, unless it is protected.
        void EnforceBlocksetApps(List<Blockset> active, string[] protectedFolders)
        {
            List<Blockset> withApps = new List<Blockset>();
            foreach (Blockset b in active) if (b.Apps != null && b.Apps.Length > 0) withApps.Add(b);
            if (withApps.Count == 0) return;
            Dictionary<string,string> sidOf = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (Blockset b in withApps)
                foreach (string u in b.Users)
                    if (!sidOf.ContainsKey(u)) sidOf[u] = SidForUser(u);
            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            Process[] procs;
            try { procs = Process.GetProcesses(); } catch { return; }
            foreach (Process proc in procs)
            {
                try
                {
                    int pid = proc.Id;
                    if (pid <= 4) continue;
                    string path = GetImagePath(pid);
                    string name = SafeName(path, proc);
                    List<Blockset> listing = null;
                    foreach (Blockset b in withApps)
                        foreach (string a in b.Apps)
                            if (BlocksetLogic.AppMatches(a, path, name))
                            { if (listing == null) listing = new List<Blockset>(); listing.Add(b); break; }
                    if (listing == null) continue;
                    if (path == null) continue;                  // can't place it: never stopped
                    // ONE handle for everything below (path, account, integrity, and the stop itself), so the process
                    // that was checked is the process that is stopped, even if its ID is reused meanwhile.
                    IntPtr h = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                    if (h == IntPtr.Zero) { BsActLog("fail|" + path, "Blockset: couldn't open " + path + " (pid " + pid + ") to check it, error " + Marshal.GetLastWin32Error() + "."); continue; }
                    try
                    {
                    string again = ImagePathOf(h);
                    if (again == null || !string.Equals(again, path, StringComparison.OrdinalIgnoreCase)) continue;   // not the same process any more
                    string owner = UserSidOf(h);
                    int il = IntegrityOfHandle(h);
                    if (owner == null)
                    {
                        // The token can't be read. Windows lets SYSTEM read every token it makes, so this one's user
                        // changed its permissions: count it as the user of its session, at normal integrity (the path
                        // checks below still apply; an elevated program's token stays readable).
                        uint sess;
                        string su = (ProcessIdToSessionId((uint)pid, out sess) && sess != 0) ? GetSessionUser(sess) : null;
                        owner = string.IsNullOrEmpty(su) ? null : SidForUser(su);
                        if (owner == null) continue;
                        il = 0x2000;                             // medium
                    }
                    Blockset hit = null;
                    foreach (Blockset b in listing)
                    {
                        foreach (string u in b.Users)
                        {
                            string s;
                            if (sidOf.TryGetValue(u, out s) && s != null && string.Equals(s, owner, StringComparison.OrdinalIgnoreCase)) { hit = b; break; }
                        }
                        if (hit != null) break;
                    }
                    if (hit == null)
                    {
                        // Run under another account from a listed account's session (e.g. started "as" the other
                        // account): the session's user counts too.
                        uint ses; string su;
                        if (ProcessIdToSessionId((uint)pid, out ses) && ses != 0 && (su = GetSessionUser(ses)) != null)
                            foreach (Blockset b in listing) if (BlocksetLogic.Has(b.Users, su)) { hit = b; break; }
                    }
                    if (hit == null) continue;                   // another account's process, in another account's session
                    string what = path ?? name;
                    if (BlocksetLogic.IsProtected(path, name, il, win, protectedFolders, OwnerCached))
                    {
                        BsActLog("skip|" + what, "Blockset \"" + hit.Name + "\": left " + what + " running (elevated, part of Windows, or protected).");
                        continue;
                    }
                    if (TerminateProcess(h, 1))
                        BsActLog("kill|" + hit.Id + "|" + what, "Blockset \"" + hit.Name + "\": stopped " + what + " (pid " + pid + ").");
                    else
                        BsActLog("fail|" + what, "Blockset \"" + hit.Name + "\": couldn't stop " + what + ", error " + Marshal.GetLastWin32Error() + ".");
                    }
                    finally { CloseHandle(h); }
                }
                catch { }
                finally { try { proc.Dispose(); } catch { } }
            }
        }

        // Stop a process through one handle, after checking that the handle still shows the path we judged (a PID can
        // be reused between the check and the kill).
        const int PROCESS_TERMINATE = 0x0001;
        [DllImport("kernel32.dll", SetLastError = true)] static extern bool TerminateProcess(IntPtr h, uint code);
        static bool KillVerified(int pid, string path)
        {
            IntPtr h = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                string now = ImagePathOf(h);
                if (path == null || now == null || !string.Equals(now, path, StringComparison.OrdinalIgnoreCase)) return false;   // unplaced, or not the same process any more
                if (!TerminateProcess(h, 1)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                return true;
            }
            finally { CloseHandle(h); }
        }

        static readonly Dictionary<string,string> _owners = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        static int _ownersAt;
        // Owner SID of a program file under %SystemRoot%, WITHOUT waiting: opening a file (even just to read its owner)
        // can be made to wait by a standard account that holds the file open, so the files are opened on the owner
        // thread and this returns BlocksetLogic.OwnerPending -- which counts as protected -- until the answer is in.
        // A readable owner is remembered for up to an hour, an unreadable one (a user's file) for a minute.
        static readonly Dictionary<string,int> _ownerNone = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        static readonly Queue<string> _ownerQueue = new Queue<string>();
        static readonly HashSet<string> _ownerQueued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly AutoResetEvent _ownerSignal = new AutoResetEvent(false);
        static Thread _ownerThread; static string _ownerBusyPath; static int _ownerBusySince; static bool _ownerStuckLogged;
        static string OwnerCached(string path)
        {
            lock (_owners)
            {
                if (TickAge(_ownersAt) > 3600000 || _owners.Count > 2000) { _owners.Clear(); _ownersAt = Environment.TickCount; }
                string o; int seen;
                if (_owners.TryGetValue(path, out o)) return o;
                if (_ownerNone.TryGetValue(path, out seen))
                {
                    if (TickAge(seen) < 60000) return null;
                    _ownerNone.Remove(path);
                }
                if (_ownerQueued.Count < 500 && _ownerQueued.Add(path)) _ownerQueue.Enqueue(path);
                if (_ownerThread == null)
                {
                    _ownerThread = new Thread(OwnerLoop);
                    _ownerThread.IsBackground = true; _ownerThread.Name = "CTEnforcer owners";
                    _ownerThread.Start();
                }
                if (_ownerBusyPath != null && !_ownerStuckLogged && TickAge(_ownerBusySince) > 10000)
                {
                    _ownerStuckLogged = true;
                    LogStatic("Blockset: reading the owner of " + _ownerBusyPath + " has taken over 10 s (the file is being held open); "
                              + "programs under the Windows folder are left running until it can be read.");
                }
            }
            _ownerSignal.Set();
            return BlocksetLogic.OwnerPending;
        }
        static void OwnerLoop()
        {
            while (true)
            {
                string path = null;
                lock (_owners)
                    if (_ownerQueue.Count > 0) { path = _ownerQueue.Dequeue(); _ownerBusyPath = path; _ownerBusySince = Environment.TickCount; }
                if (path == null) { try { _ownerSignal.WaitOne(5000); } catch { } continue; }
                string r = BlocksetLogic.FileOwnerSid(path);
                lock (_owners)
                {
                    _ownerQueued.Remove(path); _ownerBusyPath = null; _ownerStuckLogged = false;
                    if (r != null) _owners[path] = r;
                    else { if (_ownerNone.Count > 2000) _ownerNone.Clear(); _ownerNone[path] = Environment.TickCount; }
                }
            }
        }

        // A relaunched program is stopped every second; say so at most once a minute per program.
        void BsActLog(string key, string msg)
        {
            DateTime now = DateTime.UtcNow, last;
            if (_bsActLog.TryGetValue(key, out last) && now >= last && (now - last).TotalSeconds < 60) return;
            if (_bsActLog.Count > 500) _bsActLog.Clear();
            _bsActLog[key] = now;
            Log(msg);
        }

        // Website rules made from blocksets, for EnforceUserWeb. The first rule only ENROLS the blockset accounts
        // (no domains), so an account's list is also cleared when its last blockset ends or is deleted.
        static List<UserWebRule> BlocksetWebRules(Policy p, List<Blockset> active, bool paused)
        {
            List<UserWebRule> r = new List<UserWebRule>();
            if (p == null || p.Blocksets == null || p.Blocksets.Users == null || p.Blocksets.Users.Length == 0) return r;
            UserWebRule enrol = new UserWebRule();
            enrol.Users = p.Blocksets.Users; enrol.Domains = new string[0];
            r.Add(enrol);
            if (paused || !BsOn(p) || active == null) return r;
            long now = DateTime.UtcNow.ToFileTimeUtc();
            for (int pass = 0; pass < 2; pass++)                 // locked blocksets first (see EdgeListLimit)
                foreach (Blockset b in active)
                    if (b.Sites != null && b.Sites.Length > 0 && BlocksetLogic.IsLocked(b, now) == (pass == 0))
                    {
                        UserWebRule w = new UserWebRule();
                        w.Users = b.Users; w.Domains = b.Sites;
                        r.Add(w);
                    }
            return r;
        }

        // Pure: account -> title patterns in force now (sorted, no duplicates). Empty when paused.
        static Dictionary<string,List<string>> LiveTitleMap(List<Blockset> active, bool paused)
        {
            Dictionary<string,List<string>> m = new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
            if (paused || active == null) return m;
            foreach (Blockset b in active)
            {
                if (b.Titles == null || b.Titles.Length == 0 || b.Users == null) continue;
                foreach (string u in b.Users)
                {
                    List<string> l;
                    if (!m.TryGetValue(u, out l)) { l = new List<string>(); m[u] = l; }
                    l.AddRange(b.Titles);
                }
            }
            Dictionary<string,List<string>> r = new Dictionary<string,List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string,List<string>> kv in m)
            {
                List<string> l = new List<string>(new HashSet<string>(kv.Value, BlocksetLogic.Folded));
                l.Sort(StringComparer.OrdinalIgnoreCase);
                r[kv.Key] = l;
            }
            return r;
        }

        // Publish the title patterns in force to HKLM\SOFTWARE\CTEnforcer\LiveTitles (value per account,
        // REG_MULTI_SZ; readable by users, writable only by admins/SYSTEM). Written only when it changes.
        string _liveKey;                                  // what the published titles were computed from
        void UpdateLiveTitles(Policy p, List<Blockset> active, bool paused)
        {
            StringBuilder key = new StringBuilder(paused ? "P" : "R").Append(BsOn(p) ? "1" : "0");
            // Id, Rev and the parsed object's identity: ReadAllCached makes a new object whenever a value's text
            // changes, so an admin's direct edit that keeps the Rev is republished too.
            if (active != null) foreach (Blockset b in active)
                key.Append('|').Append(b.Id).Append(':').Append(b.Rev).Append(':').Append(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(b));
            if (_liveTitlesWritten != null && key.ToString() == _liveKey) return;      // nothing changed since the last tick
            _liveKey = key.ToString();
            Dictionary<string,List<string>> want = LiveTitleMap(BsOn(p) ? active : null, paused);
            Dictionary<string,string> next = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
            foreach (KeyValuePair<string,List<string>> kv in want) next[kv.Key] = string.Join("\n", kv.Value.ToArray());
            _liveTitleUsers = new HashSet<string>(next.Keys, StringComparer.OrdinalIgnoreCase);
            bool full = (_liveTitlesWritten == null);
            if (!full && next.Count == _liveTitlesWritten.Count)
            {
                bool same = true;
                foreach (KeyValuePair<string,string> kv in next)
                {
                    string old;
                    if (!_liveTitlesWritten.TryGetValue(kv.Key, out old) || old != kv.Value) { same = false; break; }
                }
                if (same) return;
            }
            try
            {
                if (full && next.Count == 0)
                {
                    using (RegistryKey probe = Registry.LocalMachine.OpenSubKey(LiveTitlesRegKey, false))
                        if (probe == null || probe.ValueCount == 0) { _liveTitlesWritten = next; return; }   // nothing to clear
                }
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(LiveTitlesRegKey))
                {
                    foreach (string n in k.GetValueNames())
                        if (!next.ContainsKey(n)) k.DeleteValue(n, false);
                    foreach (KeyValuePair<string,string> kv in next)
                    {
                        string old;
                        if (full || !_liveTitlesWritten.TryGetValue(kv.Key, out old) || old != kv.Value)
                            k.SetValue(kv.Key, kv.Value.Split('\n'), RegistryValueKind.MultiString);
                    }
                }
                _liveTitlesWritten = next;
                _liveTitlesFailLogged = false;
            }
            catch (Exception ex)
            {
                _liveTitlesWritten = null;                       // retry in full next tick
                _liveKey = null;
                if (!_liveTitlesFailLogged) Log("Blockset: couldn't publish window titles for the title agent: " + ex.Message);
                _liveTitlesFailLogged = true;
            }
        }

        // One-time blocksets are removed 30 days after they end (kept that long so a clock set ahead for a while
        // can't erase one for good). Weekly ones stay until deleted.
        void PruneBlocksets(long nowFt)
        {
            try
            {
                long cutoff = nowFt - TimeSpan.FromDays(BlocksetLogic.KeepEndedDays).Ticks;
                lock (_bsGate)
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(BlocksetRegKey, true))
                {
                    if (k == null) return;
                    foreach (string n in k.GetValueNames())
                    {
                        Blockset b = ReadBlockset(k, n);
                        if (b != null && b.Kind == "once" && b.EndUtc > 0 && b.EndUtc <= cutoff && !BlocksetLogic.IsLocked(b, nowFt))
                        {
                            k.DeleteValue(n, false);
                            _bsDirty = true;
                            Log("Blockset: removed \"" + b.Name + "\", which ended more than " + BlocksetLogic.KeepEndedDays + " days ago.");
                        }
                    }
                }
            }
            catch { }
        }

        // -------------------------------- tick --------------------------------
        void Tick(object state)
        {
            // Reentrancy guard: if the previous tick is still running (slow box,
            // huge process list, big hash), skip this one rather than pile up.
            if (_stopping) return;
            if (Thread.VolatileRead(ref _ticking) == 1) return;
            Interlocked.Exchange(ref _tickStartedAt, AwakeMs());      // set BEFORE the pass is marked running
            if (Interlocked.Exchange(ref _ticking, 1) == 1) return;
            Interlocked.Increment(ref _tickSeq);
            try
            {
                if (_stopping) return;   // re-check after taking the guard (OnStop sets the flag before it waits)
                CheckPolicyLoader();     // policy.json itself is read by PolicyLoop, never here
                FlushNotes();
                if (TickAge(_tzClearedAt) > 60000)
                {
                    TimeZoneInfo.ClearCachedData();   // pick up a time-zone change (otherwise cached until restart)
                    _tzClearedAt = Environment.TickCount;
                }
                Policy p;
                lock (_gate) { p = _policy; }
                if (p == null) return;

                CheckRequestWorker();    // requests from the window are served on their own thread

                int paused = CurrentPause(p);   // admin-set timed pause: bits of PauseWeb/Frozen/Title/Self/Apps (0 = none)
                // The sign-in schedule comes first: nothing before it reads files a standard account could hold open.
                if ((paused & PauseFrozen) == 0) EnforceFrozen(p, (paused & PauseSelf) != 0);   // user-login check runs regardless of app schedule
                else _lastFrozenAction = DateTime.MinValue;                                       // resume acts at once
                EnforceConfigGuard(p);   // updates _configBreached (Frozen uses it from the next pass; unused while ConfigGuardFile is empty)

                bool active = ScheduleActive(p.Schedule, DateTime.Now);
                if (active && (paused & PauseApps) == 0) EnforceApps(p);
                List<Blockset> bsActive = new List<Blockset>();
                try { bsActive = ActiveBlocksets(p, CurrentBlocksets(p), DateTime.Now, DateTime.UtcNow.ToFileTimeUtc()); }
                catch (Exception ex) { BsActLog("tick|active", "Blockset: couldn't work out which are in force: " + ex.Message); }
                if ((paused & (PauseApps | PauseSelf)) == 0)                                  // blockset programs (own schedule)
                {
                    try { EnforceBlocksetApps(bsActive, p.Blocksets == null ? null : p.Blocksets.ProtectedFolders); }
                    catch (Exception ex) { BsActLog("tick|apps", "Blockset: program check failed: " + ex.Message); }
                }
                EnsureEdgeDoH(p);        // optional: keep Edge DoH off so hosts blocks aren't bypassed
                bool webPaused = (paused & PauseWeb) != 0;   // paused: every block list written empty
                EnforceWebsiteBlocks(p, webPaused);   // scheduled site blocking (registry + hosts), independent of CT
                EnforceUserWeb(p, webPaused,          // PER-USER site blocking via per-SID Edge URLBlocklist (+ blockset sites)
                               BlocksetWebRules(p, bsActive, (paused & (PauseWeb | PauseSelf)) != 0));
                EnforceDownloadRestrict(p, (paused & PauseSelf) != 0); // apply the download-restriction ledger; force Edge to re-read
                try { UpdateLiveTitles(p, bsActive, (paused & (PauseTitle | PauseSelf)) != 0); }   // blockset titles for the agent
                catch (Exception ex) { BsActLog("tick|titles", "Blockset: title publication failed: " + ex.Message); }
                PublishAgentRules(p);    // TitleBlocks + ProtectedFolders for the agent (it never opens policy.json)
                if ((paused & PauseTitle) == 0) EnsureTitleAgent(p);   // keep the in-session HIGH title blocker alive for the console user
            }
            catch (Exception ex) { Log("Tick error: " + ex.Message); }
            finally { Interlocked.Exchange(ref _ticking, 0); }
        }

        // ------------------- work kept off the tick, and the watchdog -------------------
        // Files a standard account can also open (policy.json, hosts, CTTitleAgent.exe) can keep the service waiting
        // when it opens them. So that this can never freeze enforcement, the tick doesn't touch them: policy.json is read by PolicyLoop, the hosts file
        // is written by a hosts thread, and the agent is launched from a launch thread. Anything else that ever
        // holds the tick up for 2 minutes is caught by the watchdog, which logs it and exits the process; the
        // service's recovery settings (guide Step 4) start it again. (Only a pass that is RUNNING that long counts,
        // measured in awake time.)
        long _tickStartedAt, _tickSeq, _resumedAt = long.MinValue / 2; int _tzClearedAt;   // _resumedAt: AwakeMs() at the last resume

        // Waking from sleep or standby: a pass that was running then is not stuck.
        protected override bool OnPowerEvent(PowerBroadcastStatus s)
        {
            if (s == PowerBroadcastStatus.ResumeAutomatic || s == PowerBroadcastStatus.ResumeSuspend || s == PowerBroadcastStatus.ResumeCritical)
                Interlocked.Exchange(ref _resumedAt, AwakeMs());
            return true;
        }

        // Milliseconds of time the PC has been awake (sleep and hibernation don't count), so a tick that was running
        // when the PC went to sleep isn't mistaken for a stuck one.
        [DllImport("kernel32.dll")] static extern bool QueryUnbiasedInterruptTime(out ulong t);
        static long AwakeMs()
        {
            try { ulong t; if (QueryUnbiasedInterruptTime(out t)) return (long)(t / 10000UL); } catch { }
            return Environment.TickCount & 0x7FFFFFFF;
        }
        readonly ManualResetEvent _firstPolicy = new ManualResetEvent(false);
        int _policyBeatAt; bool _policyStallLogged;

        void StartPolicyLoader()
        {
            _policyBeatAt = Environment.TickCount;
            Thread t = new Thread(PolicyLoop);
            t.IsBackground = true; t.Name = "CTEnforcer policy";
            t.Start();
        }
        void PolicyLoop()
        {
            bool first = true;
            while (!_stopping)
            {
                try { LoadPolicy(first); } catch (Exception ex) { Log("Policy loader error: " + ex.Message); }
                if (first) { first = false; _firstPolicy.Set(); }
                Interlocked.Exchange(ref _policyBeatAt, Environment.TickCount);
                try { Thread.Sleep(1000); } catch { }
            }
        }
        void CheckPolicyLoader()
        {
            int age = Environment.TickCount - Thread.VolatileRead(ref _policyBeatAt);
            bool stalled = age > 120000 || age < -1000;
            if (stalled && !_policyStallLogged) Log("Policy: policy.json hasn't been readable for 2 minutes; the last rules loaded stay in force.");
            else if (!stalled && _policyStallLogged) Log("Policy: policy.json is readable again.");
            _policyStallLogged = stalled;
        }

        void StartWatchdog()
        {
            Thread t = new Thread(delegate()
            {
                int stuckChecks = 0; long lastSeq = -1;
                while (!_stopping)
                {
                    try { Thread.Sleep(5000); } catch { }
                    if (_stopping) break;
                    if (Thread.VolatileRead(ref _ticking) != 1) { stuckChecks = 0; continue; }   // no pass in progress: nothing stuck
                    long seq = Interlocked.Read(ref _tickSeq);
                    long age = AwakeMs() - Interlocked.Read(ref _tickStartedAt);
                    bool recentResume = AwakeMs() - Interlocked.Read(ref _resumedAt) < 300000;   // 5 min of awake time after a resume
                    // Stuck = the SAME pass, still running, seen on several checks in a row, not just after a resume
                    // from sleep or standby (a pass that was running when the PC slept is not stuck).
                    if (age > 120000 && seq == lastSeq && !recentResume) stuckChecks++; else stuckChecks = 0;
                    lastSeq = seq;
                    if (stuckChecks >= 6)                                               // 6 checks x 5 s, after 2 minutes
                    {
                        Log("Watchdog: an enforcement pass has been running for " + (age / 1000) + " s; restarting the service.");
                        try { _logSignal.Set(); Thread.Sleep(1500); } catch { }
                        Environment.FailFast("CTEnforcer: enforcement tick stalled; exiting so the service is restarted.");
                    }
                }
            });
            t.IsBackground = true; t.Name = "CTEnforcer watchdog";
            t.Start();
        }

        // The hosts file is written on its own thread; the newest wanted content wins.
        readonly object _hostsGate = new object();
        List<string> _hostsPending; bool _hostsPendingSet, _hostsBusy; volatile bool _hostsRetry, _hostsFailLogged; volatile int _hostsFailedAt;
        bool _ublFailLogged; string _webKeyLogged;
        bool HostsIdle() { lock (_hostsGate) return !_hostsBusy && !_hostsPendingSet; }
        void QueueHostsRewrite(List<string> domains)
        {
            lock (_hostsGate)
            {
                _hostsPending = domains; _hostsPendingSet = true;
                if (_hostsBusy) return;                    // the running writer picks this up next
                _hostsBusy = true;
            }
            Thread t = new Thread(delegate()
            {
                while (true)
                {
                    List<string> d;
                    lock (_hostsGate)
                    {
                        if (!_hostsPendingSet) { _hostsBusy = false; return; }
                        d = _hostsPending; _hostsPendingSet = false;
                    }
                    try
                    {
                        RewriteHostsRegion(d);
                        if (_hostsFailLogged) Log("WebBlock: the hosts file could be written again.");
                        _hostsFailLogged = false;
                    }
                    catch (Exception ex)
                    {
                        if (!_hostsFailLogged) Log("WebBlock hosts error (will retry every 30 s): " + ex.Message);   // once, until it works again
                        _hostsFailLogged = true;
                        _hostsFailedAt = Environment.TickCount; _hostsRetry = true;
                    }
                }
            });
            t.IsBackground = true; t.Name = "CTEnforcer hosts";
            t.Start();
        }

        // The service keeps CTTitleAgent.exe open for reading (others may read and run it), so a standard account
        // can't get in the way of starting it by the way it opens the file. Released on stop, so an update can replace the file.
        FileStream _agentHold;
        void HoldAgentExe()
        {
            Thread t = new Thread(delegate()
            {
                for (int i = 0; !_stopping && _agentHold == null; i++)
                {
                    try { if (File.Exists(AgentExe)) _agentHold = new FileStream(AgentExe, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
                    catch (Exception ex) { if (i == 0) Log("TitleAgent: couldn't hold the agent program open yet (" + ex.Message + "); trying every 30 s."); }
                    if (_agentHold == null) { try { Thread.Sleep(30000); } catch { } }
                }
                if (_stopping && _agentHold != null) { try { _agentHold.Dispose(); } catch { } _agentHold = null; }
            });
            t.IsBackground = true; t.Name = "CTEnforcer agent hold";
            t.Start();
        }

        // The agent is started from its own thread; one launch at a time.
        int _agentLaunchBusy; bool _agentLaunchStuckLogged;
        void LaunchAgentDetached(uint session, string user)
        {
            if (Interlocked.CompareExchange(ref _agentLaunchBusy, 1, 0) != 0)
            {
                if (!_agentLaunchStuckLogged) Log("TitleAgent: the previous launch hasn't finished yet; waiting for it.");
                _agentLaunchStuckLogged = true;
                return;
            }
            _agentLaunchStuckLogged = false;
            Thread t = new Thread(delegate()
            {
                try
                {
                    if (LaunchAgentHigh(session)) Log("TitleAgent: launched into session " + session + " (user " + user + ").");
                    else                          Log("TitleAgent: launch into session " + session + " FAILED.");
                }
                catch (Exception ex) { Log("TitleAgent launch error: " + ex.Message); }
                finally { Interlocked.Exchange(ref _agentLaunchBusy, 0); }
            });
            t.IsBackground = true; t.Name = "CTEnforcer agent launch";
            t.Start();
        }

        void EnforceApps(Policy p)
        {
            bool haveList = (p.BlockedPaths != null && p.BlockedPaths.Length > 0) ||
                            (p.BlockedNames != null && p.BlockedNames.Length > 0);
            if (!haveList) return;

            Process[] procs;
            try { procs = Process.GetProcesses(); } catch { return; }

            foreach (Process proc in procs)
            {
                int pid = 0;
                try
                {
                    pid = proc.Id;
                    if (pid <= 4) continue;                         // System/Idle

                    string path = GetImagePath(pid);
                    string name = SafeName(path, proc);

                    if (IsCritical(path, name)) continue;           // safety denylist
                    if (!Matches(p, path, name)) continue;

                    try
                    {
                        if (KillVerified(pid, path)) Log("Blocked: killed pid " + pid + " (" + (path ?? name) + ")");
                    }
                    catch (Exception kex)
                    {
                        Log("Kill failed pid " + pid + ": " + kex.Message);
                    }
                }
                catch { /* ignore this process */ }
                finally { try { proc.Dispose(); } catch { } }
            }
        }

        static bool Matches(Policy p, string path, string name)
        {
            if (path != null && p.BlockedPaths != null)
                foreach (string b in p.BlockedPaths)
                    if (!string.IsNullOrEmpty(b) &&
                        string.Equals(path, b, StringComparison.OrdinalIgnoreCase))
                        return true;

            if (name != null && p.BlockedNames != null)
                foreach (string b in p.BlockedNames)
                    if (!string.IsNullOrEmpty(b) &&
                        string.Equals(name, b, StringComparison.OrdinalIgnoreCase))
                        return true;

            return false;
        }

        // Never kill a process we cannot positively place OUTSIDE %SystemRoot%,
        // nor any known-critical name. Unknown path => treat as critical (skip).
        static bool IsCritical(string path, string name)
        {
            if (!string.IsNullOrEmpty(name))
                foreach (string c in CriticalNames)
                    if (string.Equals(name, c, StringComparison.OrdinalIgnoreCase))
                        return true;

            if (string.IsNullOrEmpty(path)) return true;            // can't verify => don't kill

            string win = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            // Compare with a trailing separator: "C:\Windows" alone would also match a sibling such as
            // "C:\Windows2\" (which a standard user can create in C:\), exempting a blocked app run from there.
            if (!string.IsNullOrEmpty(win) &&
                path.StartsWith(win.TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase))
                return true;                                        // anything under C:\Windows\

            return false;
        }

        // --------------------------- frozen action ----------------------------
        // selfPaused: an admin pause of self-set commitments is in force -- forfeits and temporary blocks are
        // ignored while it lasts.
        void EnforceFrozen(Policy p, bool selfPaused)
        {
            // Each "not needed" exit resets the debounce so a FRESH offending
            // login is acted on immediately rather than up to FrozenRetrySeconds later.
            if (p.BlockedUsers == null || p.BlockedUsers.Length == 0) { _lastFrozenAction = DateTime.MinValue; return; }
            long tempUntil = 0;
            bool tempBlocked = !selfPaused && TempBlockActiveNow(p, out tempUntil);   // a self-imposed block acts at any hour
            if (!tempBlocked && !ScheduleActive(p.FrozenSchedule, DateTime.Now)) { _lastFrozenAction = DateTime.MinValue; return; } // Frozen eligible? (empty = always)

            uint sid = WTSGetActiveConsoleSessionId();
            if (!BlockedMayBeSignedIn(p, selfPaused, tempBlocked)) SignOutOtherBlockedSessions(p, sid);
            if (sid == 0xFFFFFFFF) { _lastFrozenAction = DateTime.MinValue; return; }

            string user = GetSessionUser(sid);
            if (string.IsNullOrEmpty(user)) { _lastFrozenAction = DateTime.MinValue; return; } // login screen / no user => never fire

            bool blocked = false;
            foreach (string u in p.BlockedUsers)
                if (!string.IsNullOrEmpty(u) &&
                    string.Equals(u, user, StringComparison.OrdinalIgnoreCase)) { blocked = true; break; }
            if (!blocked) { _lastFrozenAction = DateTime.MinValue; return; }                    // admin / non-blocked user => never fire

            // Allow-window inversion: inside an allowance the blocked user may
            // stay signed in -- UNLESS the config was tampered and we're set to
            // fail closed, in which case the allowance is forfeited.
            bool allowed = InAnyWindow(p.AllowWindows, DateTime.Now);
            // Saturday forfeit: if the user gave up today's (Saturday) allowance, only the
            // FORFEITABLE windows are dropped. Baseline windows (the everyday
            // slots) are not forfeitable, so they still grant access -- the user
            // surrenders only the extra Saturday block, never the everyday slots.
            bool forfeited = false;
            if (allowed && p.EnableSaturdayForfeit && !selfPaused && IsForfeitedToday()
                && !InAnyWindow(NonForfeitable(p.AllowWindows), DateTime.Now))
            {
                allowed = false;
                forfeited = true;
            }
            bool temp = false;
            if (allowed && tempBlocked) { allowed = false; temp = true; }
            bool overrideAllow = p.ConfigGuardFailClosed && _configBreached;
            if (allowed && !overrideAllow) { _lastFrozenAction = DateTime.MinValue; return; }   // allowed right now

            // Debounce the action AND its log: act immediately the first time,
            // then at most once per FrozenRetrySeconds (covers shutdown retries
            // and stops per-tick logoff/override log spam).
            DateTime utc = DateTime.UtcNow;
            if (utc >= _lastFrozenAction && (utc - _lastFrozenAction).TotalSeconds < FrozenRetrySeconds) return;   // (clock set back => act now)
            _lastFrozenAction = utc;

            string why = temp ? " [temporary block set from the request window, until "
                                + DateTime.FromFileTimeUtc(tempUntil).ToLocalTime().ToString("yyyy-MM-dd HH:mm") + "]"
                       : forfeited ? " [extra Saturday time forfeited by user]"
                       : (allowed && overrideAllow) ? " [allow-window overridden: ConfigGuard breach]" : "";

            if (string.Equals(p.FrozenAction, "shutdown", StringComparison.OrdinalIgnoreCase))
            {
                Log("Frozen: shutdown (user " + user + ")" + why + ".");
                bool ok = TryShutdown();
                if (!ok) Log("Frozen: shutdown request did NOT succeed; retry in " + FrozenRetrySeconds + "s.");
            }
            else
            {
                Log("Frozen: logoff session " + sid + " (user " + user + ")" + why + ".");
                try { WTSLogoffSession(IntPtr.Zero, sid, false); } catch (Exception ex) { Log("Logoff failed: " + ex.Message); }
            }
        }

        // Whether a blocked account may be signed in right now (the same answer for every blocked account).
        bool BlockedMayBeSignedIn(Policy p, bool selfPaused, bool tempBlocked)
        {
            bool allowed = InAnyWindow(p.AllowWindows, DateTime.Now);
            if (allowed && p.EnableSaturdayForfeit && !selfPaused && IsForfeitedToday() && !InAnyWindow(NonForfeitable(p.AllowWindows), DateTime.Now)) allowed = false;
            if (allowed && tempBlocked) allowed = false;
            if (allowed && p.ConfigGuardFailClosed && _configBreached) allowed = false;
            return allowed;
        }

        // A blocked account's sessions other than the console (left open with "Switch user", or remote) are signed
        // out when the account may not be signed in. The console session is handled by FrozenAction as before.
        Dictionary<uint,DateTime> _frozenOther = new Dictionary<uint,DateTime>();
        void SignOutOtherBlockedSessions(Policy p, uint console)
        {
            IntPtr info = IntPtr.Zero; int count = 0;
            try
            {
                if (!WTSEnumerateSessions(IntPtr.Zero, 0, 1, out info, out count) || info == IntPtr.Zero) return;
                int size = Marshal.SizeOf(typeof(WTS_SESSION_INFO));
                for (int i = 0; i < count; i++)
                {
                    WTS_SESSION_INFO si = (WTS_SESSION_INFO)Marshal.PtrToStructure((IntPtr)(info.ToInt64() + (long)i * size), typeof(WTS_SESSION_INFO));
                    uint id = (uint)si.SessionId;
                    if (id == 0 || id == console) continue;
                    string user = GetSessionUser(id);
                    if (string.IsNullOrEmpty(user)) continue;
                    bool blocked = false;
                    foreach (string u in p.BlockedUsers) if (!string.IsNullOrEmpty(u) && string.Equals(u, user, StringComparison.OrdinalIgnoreCase)) blocked = true;
                    if (!blocked) continue;
                    DateTime last, now = DateTime.UtcNow;
                    if (_frozenOther.TryGetValue(id, out last) && now >= last && (now - last).TotalSeconds < FrozenRetrySeconds) continue;
                    _frozenOther[id] = now;
                    Log("Frozen: signing out session " + id + " of " + user + " (not the console; outside its allowed time).");
                    try { WTSLogoffSession(IntPtr.Zero, id, false); } catch (Exception ex) { Log("Logoff failed: " + ex.Message); }
                }
                if (_frozenOther.Count > 50) _frozenOther.Clear();
            }
            catch (Exception ex) { BsActLog("frozen-other", "Frozen: couldn't check other sessions: " + ex.Message); }
            finally { if (info != IntPtr.Zero) WTSFreeMemory(info); }
        }
        [StructLayout(LayoutKind.Sequential)]
        struct WTS_SESSION_INFO { public int SessionId; public IntPtr pWinStationName; public int State; }
        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSEnumerateSessions(IntPtr server, int reserved, int version, out IntPtr sessionInfo, out int count);

        // ------------------------- Saturday forfeit ---------------------------
        // One-way commitment device. From the request window, an account asks to forfeit; the service
        // records the next upcoming Saturday in the admin-only HKLM ledger. On that Saturday, EnforceFrozen
        // drops only the windows marked Forfeitable (the extra Saturday block); the baseline daily slots
        // still apply. A forfeit can only be ADDED (tighten), never removed, and each is a specific date, so
        // the FOLLOWING Saturday is unaffected (auto-resets).
        string RequestForfeit(Policy p, string who)
        {
            if (!p.EnableSaturdayForfeit) return "NO Saturday forfeit is turned off in the rules.";
            try
            {
                string key = NextForfeitableSaturday(DateTime.Now).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                bool added = AddForfeit(key);
                PruneForfeits(DateTime.Now);
                LogAccepted(added ? ("Forfeit: recorded Saturday " + key + " (asked by " + who + ").")
                                  : ("Forfeit: Saturday " + key + " was already forfeited (asked again by " + who + ")."));
                return added ? ("OK Recorded: Saturday " + key + " is forfeited.") : ("OK Saturday " + key + " was already forfeited.");
            }
            catch (Exception ex) { LogReq("Forfeit: error " + ex.Message); return "NO Couldn't record the forfeit: " + ex.Message; }
        }

        void PruneForfeitsIfOn()
        {
            Policy p; lock (_gate) { p = _policy; }
            if (p != null && p.EnableSaturdayForfeit) PruneForfeits(DateTime.Now);
            PruneTempBlocks(DateTime.UtcNow.ToFileTimeUtc());
            PruneBlocksets(DateTime.UtcNow.ToFileTimeUtc());
        }

        // -------------------------- temporary block ---------------------------
        // One-way commitment device for the sign-in schedule. From the request window any account asks to
        // block the BlockedUsers accounts (UserB) starting in x minutes, for y minutes. The service records
        // [start, end) in the admin-only HKLM ledger; while now is inside any recorded block, EnforceFrozen
        // treats the account as outside its allowed windows (so FrozenAction fires if it is signed in),
        // whatever AllowWindows or FrozenSchedule say. Nothing removes or shortens a block except time (or an
        // admin): there is no cancel request, and a new request only ADDS a block. Paused, like forfeits, by an
        // admin pause of the sign-in schedule or of self-set commitments; the block's clock keeps running.

        // "TEMPBLOCK-<x>-<y>": x = minutes until it starts (0..99999), y = minutes it lasts (1..99999).
        static readonly System.Text.RegularExpressions.Regex TempBlockRx = new System.Text.RegularExpressions.Regex(
            @"^TEMPBLOCK-([0-9]{1,5})-([0-9]{1,5})\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        static bool TryParseTempBlockRequest(string request, out long delayMinutes, out long minutes)
        {
            delayMinutes = 0; minutes = 0;
            if (string.IsNullOrEmpty(request)) return false;
            System.Text.RegularExpressions.Match m = TempBlockRx.Match(request);
            if (!m.Success) return false;
            delayMinutes = long.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            minutes      = long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (minutes < 1) { delayMinutes = 0; minutes = 0; return false; }
            return true;
        }

        static int TempMaxDelay(TempBlockPolicy t)   { return Math.Min(TempBlockLimitCeiling, (t != null && t.MaxDelayMinutes > 0) ? t.MaxDelayMinutes : TempBlockDefaultMaxDelay); }
        static int TempMaxMinutes(TempBlockPolicy t) { return Math.Min(TempBlockLimitCeiling, (t != null && t.MaxMinutes > 0) ? t.MaxMinutes : TempBlockDefaultMaxMinutes); }

        string RequestTempBlock(Policy p, string who, long delayMinutes, long minutes)
        {
            TempBlockPolicy t = p.TempBlock;
            if (t == null || !t.Enabled) return "NO Temporary blocks are turned off in the rules.";
            if (p.BlockedUsers == null || p.BlockedUsers.Length == 0) return "NO No account has a sign-in schedule to block.";
            if (delayMinutes > TempMaxDelay(t)) return "NO The latest start allowed is in " + TempMaxDelay(t) + " minutes.";
            if (minutes > TempMaxMinutes(t))    return "NO The longest block allowed is " + TempMaxMinutes(t) + " minutes.";
            try
            {
                DateTime startUtc = DateTime.UtcNow.AddMinutes(delayMinutes);
                long startFt = startUtc.ToFileTimeUtc(), endFt = startUtc.AddMinutes(minutes).ToFileTimeUtc();
                string err = TempBlockAdd(startFt, endFt, DateTime.UtcNow.ToFileTimeUtc());
                if (err != null) { LogReq("TempBlock: request from " + who + " refused: " + err); return "NO " + err; }
                string names = string.Join("/", p.BlockedUsers);
                string from = DateTime.FromFileTimeUtc(startFt).ToLocalTime().ToString("ddd d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                string to   = DateTime.FromFileTimeUtc(endFt).ToLocalTime().ToString("ddd d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture);
                LogAccepted("TempBlock: " + who + " blocked " + names + " from " + from + " to " + to + ".");
                return "OK " + names + " is blocked from " + from + " to " + to + ". This can't be undone.";
            }
            catch (Exception ex) { LogReq("TempBlock: error " + ex.Message); return "NO Couldn't record the block: " + ex.Message; }
        }

        // Record [startFt, endFt). The blocks that haven't ended are kept MERGED: overlapping or touching blocks
        // become one (their exact union), and if more than TempBlockMaxQueued remain, the two closest are joined
        // into one spanning both (that only ADDS blocked time). So a request is never refused for space, and no
        // step ever removes blocked time. New values are written before absorbed ones are deleted, so a reader
        // never sees a gap. Returns null on success or a reason.
        static string TempBlockAdd(long startFt, long endFt, long nowFt)
        {
            lock (_tempGate)
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(TempBlockRegKey))
            {
                if (k == null) return "Couldn't open the block ledger.";
                Dictionary<string,long> have = new Dictionary<string,long>(StringComparer.Ordinal);
                List<KeyValuePair<long,long>> live = new List<KeyValuePair<long,long>>();
                foreach (string n in k.GetValueNames())
                {
                    long start;
                    if (!long.TryParse(n, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out start)) continue;
                    long end = DlLong(k.GetValue(n));
                    have[n] = end;
                    if (start > 0 && end > nowFt && end > start) live.Add(new KeyValuePair<long,long>(start, end));
                }
                live.Add(new KeyValuePair<long,long>(startFt, endFt));
                List<KeyValuePair<long,long>> merged = MergeTempBlocks(live, TempBlockMaxQueued);
                HashSet<string> keep = new HashSet<string>(StringComparer.Ordinal);
                foreach (KeyValuePair<long,long> b in merged)
                {
                    string n = b.Key.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    keep.Add(n);
                    long cur;
                    if (!have.TryGetValue(n, out cur) || b.Value > cur) k.SetValue(n, b.Value, RegistryValueKind.QWord);   // raise only
                }
                foreach (KeyValuePair<string,long> kv in have)
                    if (!keep.Contains(kv.Key) && kv.Value > nowFt) { try { k.DeleteValue(kv.Key, false); } catch { } }   // absorbed into a merged block
                PruneTempBlocksIn(k, nowFt);
                return null;
            }
        }

        // Pure: sort, merge overlapping/touching blocks into their union, then join the closest pairs until at
        // most 'cap' remain. Invalid entries (start <= 0, end <= start) are dropped.
        static List<KeyValuePair<long,long>> MergeTempBlocks(List<KeyValuePair<long,long>> blocks, int cap)
        {
            List<KeyValuePair<long,long>> b = new List<KeyValuePair<long,long>>();
            foreach (KeyValuePair<long,long> x in blocks) if (x.Key > 0 && x.Value > x.Key) b.Add(x);
            b.Sort(delegate(KeyValuePair<long,long> x, KeyValuePair<long,long> y) { return x.Key.CompareTo(y.Key); });
            List<KeyValuePair<long,long>> m = new List<KeyValuePair<long,long>>();
            foreach (KeyValuePair<long,long> x in b)
            {
                if (m.Count > 0 && x.Key <= m[m.Count - 1].Value)
                {
                    KeyValuePair<long,long> last = m[m.Count - 1];
                    if (x.Value > last.Value) m[m.Count - 1] = new KeyValuePair<long,long>(last.Key, x.Value);
                }
                else m.Add(x);
            }
            while (cap > 0 && m.Count > cap)
            {
                int best = 0; long gap = long.MaxValue;
                for (int i = 0; i + 1 < m.Count; i++)
                {
                    long g = m[i + 1].Key - m[i].Value;
                    if (g < gap) { gap = g; best = i; }
                }
                long end = Math.Max(m[best].Value, m[best + 1].Value);
                m[best] = new KeyValuePair<long,long>(m[best].Key, end);
                m.RemoveAt(best + 1);
            }
            return m;
        }

        // Ended blocks are KEPT for TempBlockKeepEndedDays, so a clock that is briefly set ahead can't erase
        // blocks for good (they count again once the clock is right). Past that, or beyond TempBlockMaxValues
        // values in all, ended blocks go oldest first. A block that hasn't ended is never pruned.
        static void PruneTempBlocksIn(RegistryKey k, long nowFt)
        {
            long cutoff = nowFt - TimeSpan.FromDays(TempBlockKeepEndedDays).Ticks;
            List<KeyValuePair<string,long>> ended = new List<KeyValuePair<string,long>>();
            foreach (string n in k.GetValueNames())
            {
                long end = DlLong(k.GetValue(n));
                if (end <= cutoff) { try { k.DeleteValue(n, false); } catch { } }
                else if (end <= nowFt) ended.Add(new KeyValuePair<string,long>(n, end));
            }
            int extra = k.ValueCount - TempBlockMaxValues;
            if (extra <= 0) return;
            ended.Sort(delegate(KeyValuePair<string,long> x, KeyValuePair<string,long> y) { return x.Value.CompareTo(y.Value); });
            for (int i = 0; i < ended.Count && i < extra; i++) { try { k.DeleteValue(ended[i].Key, false); } catch { } }
        }

        static void PruneTempBlocks(long nowFt)
        {
            try
            {
                lock (_tempGate)
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(TempBlockRegKey, true))
                    if (k != null) PruneTempBlocksIn(k, nowFt);
            }
            catch { }
        }

        // Pure: is nowFt inside any [start, end)? untilFt = the latest end among the blocks covering now.
        static bool TempBlockCovers(List<KeyValuePair<long,long>> blocks, long nowFt, out long untilFt)
        {
            untilFt = 0;
            bool hit = false;
            foreach (KeyValuePair<long,long> b in blocks)
                if (b.Key > 0 && b.Key <= nowFt && nowFt < b.Value) { hit = true; if (b.Value > untilFt) untilFt = b.Value; }
            return hit;
        }

        static List<KeyValuePair<long,long>> ReadTempBlocks()
        {
            List<KeyValuePair<long,long>> r = new List<KeyValuePair<long,long>>();
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(TempBlockRegKey, false))
            {
                if (k == null) return r;
                foreach (string n in k.GetValueNames())
                {
                    long start;
                    if (!long.TryParse(n, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out start)) continue;
                    r.Add(new KeyValuePair<long,long>(start, DlLong(k.GetValue(n))));
                }
            }
            return r;
        }

        // Is a temporary block in force now? An unreadable ledger counts as not blocked, the same as an
        // unreadable forfeit ledger (a standard account can't make the HKLM key unreadable, and a damaged
        // registry must never lock the account out for good).
        static bool TempBlockActiveNow(Policy p, out long untilFt)
        {
            untilFt = 0;
            if (p == null || p.TempBlock == null || !p.TempBlock.Enabled) return false;
            try { return TempBlockCovers(ReadTempBlocks(), DateTime.UtcNow.ToFileTimeUtc(), out untilFt); }
            catch { untilFt = 0; return false; }
        }

        // Request-handling messages share a budget of 60 per hour, so a flood of junk requests can't
        // push the useful history out of the 5 MB log.
        void LogReq(string m)
        {
            DateTime now = DateTime.UtcNow;
            if (now < _reqLogWindow || (now - _reqLogWindow).TotalMinutes >= 60) { _reqLogWindow = now; _reqLogCount = 0; }
            _reqLogCount++;
            if (_reqLogCount <= 60) Log(m);
            else if (_reqLogCount == 61) Log("Requests: more than 60 rejected/failed request messages this hour; suppressing the rest until the hour is up.");
        }

        // Accepted requests get their own budget, so a flood of junk can't hide them and a flood of
        // valid-but-trivial requests can't flush the log either.
        int _okLogCount; DateTime _okLogWindow = DateTime.MinValue;
        void LogAccepted(string m)
        {
            DateTime now = DateTime.UtcNow;
            if (now < _okLogWindow || (now - _okLogWindow).TotalMinutes >= 60) { _okLogWindow = now; _okLogCount = 0; }
            _okLogCount++;
            if (_okLogCount <= 60) Log(m);
            else if (_okLogCount == 61) Log("Requests: more than 60 accepted requests this hour; suppressing their messages until the hour is up.");
        }

        // Next Saturday that can still be forfeited. Mid-week => this coming Saturday; on Saturday at/after the
        // fixed 03:00 cut-off => next week's.
        static DateTime NextForfeitableSaturday(DateTime now)
        {
            int days = ((int)DayOfWeek.Saturday - (int)now.DayOfWeek + 7) % 7;
            DateTime sat = now.Date.AddDays(days);
            if (days == 0 && now.TimeOfDay >= new TimeSpan(3, 0, 0)) sat = sat.AddDays(7);
            return sat;
        }

        // Ledger: HKLM\SOFTWARE\CTEnforcer\Forfeits, one DWORD value per forfeited date
        // (name = yyyy-MM-dd). HKLM is admin-only, so a standard user cannot clear a forfeit.
        static bool AddForfeit(string dateKey)
        {
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(ForfeitRegKey))
            {
                if (k == null) throw new IOException("the forfeit ledger couldn't be opened");
                if (k.GetValue(dateKey) != null) return false;          // already forfeited
                k.SetValue(dateKey, 1, RegistryValueKind.DWord);
                return true;
            }
        }

        bool IsForfeitedToday()
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ForfeitRegKey, false))
                {
                    if (k == null) return false;
                    return k.GetValue(DateTime.Now.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)) != null;   // invariant: same form PruneForfeits parses
                }
            }
            catch { return false; }   // unreadable ledger => do NOT forfeit (fail to the allowed state)
        }

        void PruneForfeits(DateTime now)
        {
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ForfeitRegKey, true))
                {
                    if (k == null) return;
                    DateTime cutoff = now.Date.AddDays(-ForfeitPruneDays);
                    foreach (string name in k.GetValueNames())
                    {
                        DateTime d;
                        if (DateTime.TryParseExact(name, "yyyy-MM-dd",
                                System.Globalization.CultureInfo.InvariantCulture,
                                System.Globalization.DateTimeStyles.None, out d) && d < cutoff)
                            try { k.DeleteValue(name, false); } catch { }
                    }
                }
            }
            catch { }
        }

        // ------------------------- config integrity ---------------------------
        void EnforceConfigGuard(Policy p)
        {
            string file   = (p == null) ? null : p.ConfigGuardFile;
            string golden = (p == null) ? null : p.ConfigGuardGolden;
            if (string.IsNullOrEmpty(file) || string.IsNullOrEmpty(golden)) { ClearBreach(); return; }

            try
            {
                if (!File.Exists(golden))
                {
                    if (!_cfgGoldenMissing) Log("ConfigGuard: golden missing (idle until captured): " + golden);
                    _cfgGoldenMissing = true;
                    return;
                }
                if (_cfgGoldenMissing) { _cfgGoldenMissing = false; Log("ConfigGuard: golden found."); }

                // (Re)baseline the golden hash only when the golden file changes.
                DateTime gstamp = File.GetLastWriteTimeUtc(golden);
                if (_cfgGoldenHash == null || _cfgGoldenPath != golden || gstamp != _cfgGoldenStamp)
                {
                    _cfgGoldenHash = HashFile(golden);
                    _cfgGoldenPath = golden;
                    _cfgGoldenStamp = gstamp;
                    if (_cfgGoldenHash != null) Log("ConfigGuard: baseline " + Short(_cfgGoldenHash) + " <- " + golden);
                }
                if (_cfgGoldenHash == null) return;   // couldn't read golden this pass

                if (!File.Exists(file))
                {
                    if (!_configBreached) Log("ConfigGuard: watched file MISSING: " + file);
                    _configBreached = true;
                    TryRestore(golden, file, p);
                    return;
                }

                string live = HashFile(file);
                if (live == null) return;             // locked exclusively this tick; retry next

                if (live == _cfgGoldenHash)
                {
                    if (_configBreached) Log("ConfigGuard: back in sync: " + file);
                    ClearBreach();
                    return;
                }

                if (!_configBreached) Log("ConfigGuard: DRIFT on " + file + " (live " + Short(live) + ")");
                _configBreached = true;
                TryRestore(golden, file, p);
            }
            catch (Exception ex) { Log("ConfigGuard error: " + ex.Message); }
        }

        void ClearBreach()
        {
            _configBreached = false;
            _restoreOkLogged = false;
            _restoreFailLogged = false;
        }

        void TryRestore(string golden, string file, Policy p)
        {
            if (p == null || !p.ConfigGuardRestore) return;
            try
            {
                File.Copy(golden, file, true);     // SYSTEM; best-effort (may fail if CT holds it exclusively)
                if (!_restoreOkLogged) { Log("ConfigGuard: restored " + file + " from golden."); _restoreOkLogged = true; }
            }
            catch (Exception ex)
            {
                if (!_restoreFailLogged) { Log("ConfigGuard: restore failed (" + ex.Message + ")"); _restoreFailLogged = true; }
            }
        }

        static string HashFile(string path)
        {
            try
            {
                using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read,
                                                      FileShare.ReadWrite | FileShare.Delete))
                using (SHA256 sha = SHA256.Create())
                {
                    byte[] h = sha.ComputeHash(fs);
                    StringBuilder sb = new StringBuilder(h.Length * 2);
                    for (int i = 0; i < h.Length; i++) sb.Append(h[i].ToString("x2"));
                    return sb.ToString();
                }
            }
            catch { return null; }
        }

        static string Short(string hash)
        {
            if (string.IsNullOrEmpty(hash)) return "(none)";
            return hash.Length <= 12 ? hash : hash.Substring(0, 12);
        }

        // ------------------------------ schedule ------------------------------
        // True when sched is empty (always-on) OR now falls in a window.
        static bool ScheduleActive(ScheduleWindow[] sched, DateTime now)
        {
            if (sched == null || sched.Length == 0) return true;    // always on
            return InAnyWindow(sched, now);
        }

        // True only when now falls in one of the windows. Empty => false.
        static bool InAnyWindow(ScheduleWindow[] windows, DateTime now)
        {
            if (windows == null || windows.Length == 0) return false;
            foreach (ScheduleWindow w in windows)
            {
                if (w == null) continue;
                TimeSpan s, e;
                if (!TryParseHm(w.Start, out s) || !TryParseHm(w.End, out e)) continue;
                TimeSpan t = now.TimeOfDay;
                // Which calendar day the window must START on for 'now' to be inside it. A window that spans
                // midnight (End <= Start) and is in its after-midnight part started YESTERDAY, so Days is
                // checked against yesterday (e.g. Days=[5] 22:00-02:00 = Fri 22:00 to Sat 02:00).
                int startDay;
                if (s <= e) { if (!(t >= s && t < e)) continue; startDay = (int)now.DayOfWeek; }   // same-day window
                else if (t >= s) startDay = (int)now.DayOfWeek;                                    // before midnight
                else if (t < e)  startDay = ((int)now.DayOfWeek + 6) % 7;                          // after midnight
                else continue;
                if (w.Days != null && w.Days.Length > 0)
                {
                    bool dayOk = false;
                    foreach (int d in w.Days) if (d == startDay) { dayOk = true; break; }
                    if (!dayOk) continue;
                }
                return true;
            }
            return false;
        }

        // The windows that survive a Saturday forfeit (everything not flagged Forfeitable).
        static ScheduleWindow[] NonForfeitable(ScheduleWindow[] windows)
        {
            if (windows == null || windows.Length == 0) return windows;
            List<ScheduleWindow> keep = new List<ScheduleWindow>();
            foreach (ScheduleWindow w in windows) if (w != null && !w.Forfeitable) keep.Add(w);
            return keep.ToArray();
        }

        static bool TryParseHm(string hm, out TimeSpan ts)
        {
            ts = TimeSpan.Zero;
            if (string.IsNullOrEmpty(hm)) return false;
            string[] parts = hm.Split(':');
            int h, m;
            if (parts.Length == 2 && int.TryParse(parts[0], out h) && int.TryParse(parts[1], out m)
                && h >= 0 && h < 24 && m >= 0 && m < 60) { ts = new TimeSpan(h, m, 0); return true; }
            return false;
        }

        // ------------------------------ policy io -----------------------------
        bool _policyReadFailLogged;
        void LoadPolicy(bool force)
        {
            try
            {
                if (!File.Exists(PolicyPath))
                {
                    if (force) { Log("No policy.json; trying last-known-good."); LoadLkg(); }
                    return;
                }
                DateTime stamp = File.GetLastWriteTimeUtc(PolicyPath);
                if (!force && stamp == _policyStamp)    return;     // unchanged good file
                if (!force && stamp == _policyBadStamp) return;     // same KNOWN-BAD file: don't re-parse/re-log every tick

                string json;
                try { json = File.ReadAllText(PolicyPath); }
                catch (Exception rex)
                {
                    // Couldn't READ it (held open, locked, mid-copy): temporary. Don't mark this version bad; try
                    // again next pass. At start, fall back to the last-known-good copy meanwhile.
                    if (!_policyReadFailLogged) Log("Policy: couldn't read policy.json (" + rex.Message + "); keeping the current rules and retrying.");
                    _policyReadFailLogged = true;
                    if (force) LoadLkg();
                    return;
                }
                if (_policyReadFailLogged) Log("Policy: policy.json is readable again.");
                _policyReadFailLogged = false;
                Policy pol = new JavaScriptSerializer().Deserialize<Policy>(json);
                if (pol == null) pol = new Policy();
                lock (_gate) { _policy = pol; _policyStamp = stamp; }
                _policyBadStamp = DateTime.MinValue;                // clear bad marker on success
                SaveLkg(json);                                      // cache a last-known-good copy

                int bp = (pol.BlockedPaths != null) ? pol.BlockedPaths.Length : 0;
                int bn = (pol.BlockedNames != null) ? pol.BlockedNames.Length : 0;
                Log("Policy loaded (" + (bp + bn) + " app rules).");
            }
            catch (Exception ex)
            {
                // Remember the bad file's mtime so we retry only when it CHANGES, and log a
                // SHORT message once per bad version (the raw error can echo the whole file).
                try { _policyBadStamp = File.GetLastWriteTimeUtc(PolicyPath); } catch { }
                string m = ex.Message;
                if (m != null && m.Length > 160) m = m.Substring(0, 160) + "...";
                Log("Policy load error (invalid JSON?) - keeping existing rules: " + m);
                // On startup a bad live file would otherwise leave us enforcing NOTHING
                // (fail-open). Fall back to the last-known-good copy instead.
                if (force) LoadLkg();
            }
        }

        // Fall back to the last successfully-loaded policy so a typo in policy.json (or a
        // reboot while it's broken) can't silently disable all enforcement.
        void LoadLkg() { LoadLkg(false); }
        // onlyIfNone: don't replace rules policy.json supplied meanwhile (the loader thread may finish first).
        void LoadLkg(bool onlyIfNone)
        {
            try
            {
                if (!File.Exists(LkgPath))
                {
                    Log("No last-known-good policy yet; enforcing nothing until policy.json is valid.");
                    return;
                }
                string json = File.ReadAllText(LkgPath);
                Policy pol = new JavaScriptSerializer().Deserialize<Policy>(json);
                if (pol != null)
                {
                    lock (_gate)
                    {
                        if (onlyIfNone && _policyStamp != DateTime.MinValue) return;   // policy.json already loaded
                        _policy = pol;                              // note: do NOT set _policyStamp, so a fixed live file still reloads
                    }
                    Log("Using last-known-good policy (live policy.json is missing/invalid).");
                }
            }
            catch (Exception ex) { Log("Last-known-good load failed: " + ex.Message); }
        }

        void SaveLkg(string json)
        {
            try { File.WriteAllText(LkgPath, json); } catch { }
        }

        // ------------------------------ logging -------------------------------
        // Log() and LogStatic() never touch the file: they queue the line and return. A dedicated logger
        // thread writes and trims the file. So nothing that happens to the log file (held open,
        // a full disk) can stall the enforcement tick or the request worker. The logs
        // folder is also made SYSTEM/Admins-only at start, so a standard account can't open the file at all.
        static readonly System.Collections.Concurrent.ConcurrentQueue<string> _logQ = new System.Collections.Concurrent.ConcurrentQueue<string>();
        static readonly AutoResetEvent _logSignal = new AutoResetEvent(false);
        static int _logQCount, _logDropped;
        const int LogQueueMax = 5000;
        static Thread _logThread;

        void Log(string msg) { EnqueueLog(msg); }
        static void LogStatic(string msg) { EnqueueLog(msg); }

        static void EnqueueLog(string msg)
        {
            if (Interlocked.Increment(ref _logQCount) > LogQueueMax)
            {
                Interlocked.Decrement(ref _logQCount);
                Interlocked.Increment(ref _logDropped);
                return;
            }
            _logQ.Enqueue(DateTime.Now.ToString("s") + "  " + LogSafe(msg));
            try { _logSignal.Set(); } catch { }
        }

        // Control, format and line/paragraph-separator characters (which can come from request text) are written as
        // \uXXXX, so nothing a request carries can start a new line or hide text in the log.
        static string LogSafe(string m)
        {
            if (m == null) return "";
            StringBuilder sb = null;
            for (int i = 0; i < m.Length; i++)
            {
                char c = m[i];
                System.Globalization.UnicodeCategory u = char.GetUnicodeCategory(c);
                bool bad = char.IsControl(c) || u == System.Globalization.UnicodeCategory.Format || u == System.Globalization.UnicodeCategory.LineSeparator
                           || u == System.Globalization.UnicodeCategory.ParagraphSeparator;
                if (bad && sb == null) { sb = new StringBuilder(m.Length + 16); sb.Append(m, 0, i); }
                if (bad) sb.Append("\\u").Append(((int)c).ToString("X4", System.Globalization.CultureInfo.InvariantCulture));
                else if (sb != null) sb.Append(c);
            }
            string r = (sb == null) ? m : sb.ToString();
            return r.Length > 2000 ? r.Substring(0, 2000) + "..." : r;
        }

        static void StartLogger()
        {
            if (_logThread != null) return;
            _logThread = new Thread(LoggerLoop);
            _logThread.IsBackground = true;
            _logThread.Name = "CTEnforcer logger";
            _logThread.Start();
        }

        static void LoggerLoop()
        {
            while (true)
            {
                try { _logSignal.WaitOne(1000); } catch { }
                FlushLog();
            }
        }

        static string _logPending = "";            // a batch that failed to write; retried next pass (logger thread only)

        static void FlushLog()
        {
            try
            {
                StringBuilder sb = new StringBuilder(_logPending);
                string line;
                while (_logQ.TryDequeue(out line)) { Interlocked.Decrement(ref _logQCount); sb.Append(line); sb.Append(Environment.NewLine); }
                int dropped = Interlocked.Exchange(ref _logDropped, 0);
                if (dropped > 0) { sb.Append(DateTime.Now.ToString("s") + "  Log: " + dropped + " line(s) dropped (queue full)."); sb.Append(Environment.NewLine); }
                if (sb.Length > 0)
                {
                    if (sb.Length > 4000000) sb.Remove(0, sb.Length - 4000000);   // never hold more than ~4 MB pending
                    _logPending = sb.ToString();
                    if (!Directory.Exists(Path.GetDirectoryName(LogPath))) SecureLogDir();
                    File.AppendAllText(LogPath, _logPending);
                    _logPending = "";
                }
                TrimLogFile();
            }
            catch { }
        }

        // Keep the log bounded; only rewrites when it passes LogMaxBytes.
        static void TrimLogFile()
        {
            try
            {
                FileInfo fi = new FileInfo(LogPath);
                if (!fi.Exists || fi.Length <= LogMaxBytes) return;
                byte[] tail;
                using (FileStream fs = new FileStream(LogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    long start = fs.Length - LogKeepBytes;
                    if (start < 0) start = 0;
                    fs.Seek(start, SeekOrigin.Begin);
                    tail = new byte[fs.Length - start];
                    int off = 0, r;
                    while (off < tail.Length && (r = fs.Read(tail, off, tail.Length - off)) > 0) off += r;
                }
                File.WriteAllBytes(LogPath, tail);
            }
            catch { }
        }

        // logs\ = SYSTEM and Administrators only (protected). Program Files' inherited "Users: read" would
        // otherwise let a standard account open (and hold) the log file.
        static void SecureLogDir()
        {
            try
            {
                string dir = Path.GetDirectoryName(LogPath);
                InheritanceFlags both = InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit;
                DirectorySecurity ds = new DirectorySecurity();
                ds.SetAccessRuleProtection(true, false);
                ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null), FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
                ds.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null), FileSystemRights.FullControl, both, PropagationFlags.None, AccessControlType.Allow));
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir, ds);
                else Directory.SetAccessControl(dir, ds);   // admin-only install folder: nothing user-planted inside to worry about
            }
            catch (Exception ex) { LogStatic("Log folder ACL set failed: " + ex.Message); }
        }

        // ------------------------------- native -------------------------------
        const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        // Unicode, explicitly: the ANSI form maps characters (e.g. a full-width letter in a folder name) to look-alikes.
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, EntryPoint = "QueryFullProcessImageNameW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder buf, ref int size);
        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool CloseHandle(IntPtr h);

        static string GetImagePath(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return null;
            try { return ImagePathOf(h); }
            finally { CloseHandle(h); }
        }
        static string ImagePathOf(IntPtr h)
        {
            StringBuilder sb = new StringBuilder(32768);                 // long paths too
            int n = sb.Capacity;
            if (!QueryFullProcessImageName(h, 0, sb, ref n)) return null;
            // Windows reports the path the way the program was started, which can be a short 8.3 form
            // (PROGRA~2\...\STEAM~1.EXE). Matching, protection and the request-window check all need the real names.
            return LongPathCached(sb.ToString(0, n));
        }
        static readonly Dictionary<string,string> _longPaths = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        static readonly HashSet<string> _shortWarned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly Queue<string> _pendingNotes = new Queue<string>();     // notes from static helpers, logged by the tick
        void FlushNotes()
        {
            List<string> n = new List<string>();
            lock (_longPaths) { while (_pendingNotes.Count > 0) n.Add(_pendingNotes.Dequeue()); }
            foreach (string m in n) Log(m);
        }
        static string LongPathCached(string path)
        {
            if (path == null || path.IndexOf('~') < 0) return path;
            string r;
            lock (_longPaths) { if (_longPaths.TryGetValue(path, out r)) return r; }
            r = FinalPath(path);                          // the file's own name, read through an attribute-only handle
            if (r == null || r.IndexOf('~') >= 0)
            {
                lock (_longPaths)
                    if (_shortWarned.Add(path) && _shortWarned.Count < 500) _pendingNotes.Enqueue("Couldn't find the full name of " + path + "; it is matched as is for now and tried again each pass.");
                return path;                              // not cached: tried again next pass
            }
            lock (_longPaths) { if (_longPaths.Count > 2000) _longPaths.Clear(); _longPaths[path] = r; }
            return r;
        }
        // Full long path of a file via a handle that asks for no data access (so no sharing mode or held-open copy
        // of the file can block or refuse it), without listing any folder.
        const uint FILE_READ_ATTRIBUTES = 0x80, FILE_SHARE_ALL = 0x7, OPEN_EXISTING = 3, FILE_FLAG_BACKUP_SEMANTICS = 0x02000000;
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sa, uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern int GetFinalPathNameByHandleW(IntPtr h, StringBuilder buf, int size, int flags);
        static string FinalPath(string path)
        {
            try
            {
                IntPtr h = CreateFileW(path, FILE_READ_ATTRIBUTES, FILE_SHARE_ALL, IntPtr.Zero, OPEN_EXISTING, FILE_FLAG_BACKUP_SEMANTICS, IntPtr.Zero);
                if (h == IntPtr.Zero || h == new IntPtr(-1)) return null;
                try
                {
                    StringBuilder sb = new StringBuilder(32768);
                    int n = GetFinalPathNameByHandleW(h, sb, sb.Capacity, 0 /* FILE_NAME_NORMALIZED | VOLUME_NAME_DOS */);
                    if (n <= 0 || n >= sb.Capacity) return null;
                    string r = sb.ToString(0, n);
                    if (r.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) r = @"\\" + r.Substring(8);
                    else if (r.StartsWith(@"\\?\", StringComparison.Ordinal)) r = r.Substring(4);
                    return r;
                }
                finally { CloseHandle(h); }
            }
            catch { return null; }
        }

        static string SafeName(string path, Process proc)
        {
            try { if (!string.IsNullOrEmpty(path)) return Path.GetFileName(path); } catch { }
            try { return proc.ProcessName + ".exe"; } catch { return null; }
        }

        [DllImport("kernel32.dll")]
        static extern uint WTSGetActiveConsoleSessionId();
        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSQuerySessionInformation(IntPtr server, uint sid, int infoClass, out IntPtr buf, out uint bytes);
        [DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr p);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSLogoffSession(IntPtr server, uint sid, bool wait);
        const int WTSUserName = 5;

        static string GetSessionUser(uint sid)
        {
            IntPtr buf; uint bytes;
            if (!WTSQuerySessionInformation(IntPtr.Zero, sid, WTSUserName, out buf, out bytes) || buf == IntPtr.Zero)
                return null;
            try { return Marshal.PtrToStringAnsi(buf); } finally { WTSFreeMemory(buf); }
        }

        // shutdown with SeShutdownPrivilege enabled
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr proc, int access, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool LookupPrivilegeValue(string host, string name, out long luid);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool AdjustTokenPrivileges(IntPtr token, bool disableAll, ref TOKEN_PRIVILEGES newState, int len, IntPtr prev, IntPtr prevLen);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool InitiateSystemShutdownEx(string machine, string msg, uint timeout, bool force, bool reboot, uint reason);
        [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();

        // Pack = 1 is REQUIRED: without it the 8-byte Luid aligns to offset 8 on
        // x64, but the native LUID_AND_ATTRIBUTES puts the LUID at offset 4, so
        // AdjustTokenPrivileges would operate on a garbage LUID and never enable
        // SeShutdownPrivilege. With Pack=1: Count@0, Luid@4, Attributes@12.
        [StructLayout(LayoutKind.Sequential, Pack = 1)]
        struct TOKEN_PRIVILEGES { public int Count; public long Luid; public int Attributes; }
        const int TOKEN_ADJUST_PRIVILEGES = 0x20, TOKEN_QUERY = 0x8, SE_PRIVILEGE_ENABLED = 0x2;
        const int ERROR_NOT_ALL_ASSIGNED = 1300;
        const int ERROR_SHUTDOWN_IN_PROGRESS = 1115;
        const int ERROR_SHUTDOWN_IS_SCHEDULED = 1190;

        static bool TryShutdown()
        {
            try
            {
                IntPtr tok;
                if (OpenProcessToken(GetCurrentProcess(), TOKEN_ADJUST_PRIVILEGES | TOKEN_QUERY, out tok))
                {
                    long luid;
                    if (LookupPrivilegeValue(null, "SeShutdownPrivilege", out luid))
                    {
                        TOKEN_PRIVILEGES tp = new TOKEN_PRIVILEGES { Count = 1, Luid = luid, Attributes = SE_PRIVILEGE_ENABLED };
                        AdjustTokenPrivileges(tok, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
                        int ae = Marshal.GetLastWin32Error();
                        if (ae == ERROR_NOT_ALL_ASSIGNED)
                            LogStatic("Shutdown: SeShutdownPrivilege not held by this token (err 1300).");
                    }
                    else LogStatic("Shutdown: LookupPrivilegeValue failed, err=" + Marshal.GetLastWin32Error());
                    CloseHandle(tok);
                }
                else LogStatic("Shutdown: OpenProcessToken failed, err=" + Marshal.GetLastWin32Error());

                // force shutdown, no reboot, 0 s delay
                bool ok = InitiateSystemShutdownEx(null, null, 0, true, false, 0);
                if (!ok)
                {
                    int err = Marshal.GetLastWin32Error();
                    if (err == ERROR_SHUTDOWN_IN_PROGRESS || err == ERROR_SHUTDOWN_IS_SCHEDULED)
                    {
                        LogStatic("Shutdown: already in progress (err " + err + ").");
                        return true;   // a shutdown IS happening -- not a failure
                    }
                    LogStatic("Shutdown: InitiateSystemShutdownEx failed, err=" + err);
                    return false;
                }
                return true;
            }
            catch (Exception ex) { LogStatic("Shutdown exception: " + ex.Message); return false; }
        }

        // ------------------------- website blocking ---------------------------
        // Scheduled site blocking, SYSTEM-side, independent of Cold Turkey.
        //  - Edge URLBlocklist registry policy (navigation-level, DoH-proof, covers
        //    subdomains). CTEnforcer OWNS the URLBlocklist key.
        //  - hosts file, in a CTENFORCER-marked region it exclusively manages.
        // Writes happen only when the active set CHANGES (no per-tick I/O/churn).
        // webPaused: an admin-set website pause is in force -- nothing is blocked (registry list and hosts
        // region emptied) until it ends.
        void EnforceWebsiteBlocks(Policy p, bool webPaused)
        {
            List<string> ubl = new List<string>();
            List<string> hosts = new List<string>();
            bool wantKill = false;

            if (p != null && p.WebsiteBlocks != null)
            {
                DateTime now = DateTime.Now;
                foreach (WebsiteBlock wb in p.WebsiteBlocks)
                {
                    if (wb == null || wb.Domains == null || wb.Domains.Length == 0) continue;
                    bool on = (wb.Windows == null || wb.Windows.Length == 0) || InAnyWindow(wb.Windows, now);
                    if (!on) continue;
                    string method = string.IsNullOrEmpty(wb.Method) ? "both" : wb.Method.Trim().ToLowerInvariant();
                    bool useUbl   = (method != "hosts");          // "both" | "urlblocklist"
                    bool useHosts = (method != "urlblocklist");   // "both" | "hosts"
                    foreach (string d in wb.Domains)
                    {
                        if (string.IsNullOrEmpty(d)) continue;
                        string dn = d.Trim();
                        if (dn.Length == 0) continue;
                        if (webPaused) continue;
                        if (useUbl   && !ubl.Contains(dn))   ubl.Add(dn);
                        if (useHosts && !hosts.Contains(dn)) hosts.Add(dn);
                    }
                    if (wb.KillEdgeOnStart) wantKill = true;
                }
            }

            ubl.Sort(StringComparer.OrdinalIgnoreCase);
            hosts.Sort(StringComparer.OrdinalIgnoreCase);
            string key = "U:" + string.Join(",", ubl.ToArray()) + "|H:" + string.Join(",", hosts.ToArray());
            if (_hostsRetry && TickAge(_hostsFailedAt) >= 30000) { _hostsRetry = false; _activeWebKey = null; }   // the last hosts or URLBlocklist write failed: apply again (at most every 30 s)
            if (key == _activeWebKey) return;   // no change -> no registry/hosts writes

            // Which domains are newly added vs the previous active set? (for kill-on-open)
            HashSet<string> union = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string d in ubl) union.Add(d);
            foreach (string d in hosts) union.Add(d);
            bool added = false;
            foreach (string d in union) if (!_prevWebDomains.Contains(d)) { added = true; break; }

            try { WriteUrlBlocklist(ubl); _ublFailLogged = false; }
            catch (Exception ex)
            {
                if (!_ublFailLogged) Log("WebBlock URLBlocklist error (will retry every 30 s): " + ex.Message);
                _ublFailLogged = true;
                _hostsFailedAt = Environment.TickCount; _hostsRetry = true;
            }
            QueueHostsRewrite(hosts);            // on its own thread (users can open the hosts file)

            if (key != _webKeyLogged) Log("WebBlock active set changed -> " + (union.Count == 0 ? "(none)" : key));   // (not again for a retry)
            _webKeyLogged = key;

            if (added && wantKill)
            {
                int n = KillEdgeOnce();
                Log("WebBlock: killed " + n + " msedge process(es) on block start.");
            }

            _prevWebDomains = union;
            _activeWebKey = key;
        }

        // CTEnforcer OWNS HKLM\...\Edge\URLBlocklist: clear it, then write 1..N.
        void WriteUrlBlocklist(List<string> domains)
        {
            using (RegistryKey edge = Registry.LocalMachine.CreateSubKey(EdgePolicyKey))
            {
                if (edge == null) return;
                try { edge.DeleteSubKeyTree("URLBlocklist", false); } catch { }
                if (domains == null || domains.Count == 0) return;   // nothing active -> leave key absent
                using (RegistryKey bl = edge.CreateSubKey("URLBlocklist"))
                {
                    if (bl == null) return;
                    int i = 1;
                    foreach (string d in domains) { bl.SetValue(i.ToString(), d, RegistryValueKind.String); i++; }
                }
            }
        }

        // Rewrite only our marked region of the hosts file; preserve everything else.
        void RewriteHostsRegion(List<string> domains)
        {
            string hp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers\\etc\\hosts");
            string text = "";
            if (File.Exists(hp)) text = File.ReadAllText(hp);     // a failure goes to the writer, which retries

            string stripped = StripRegion(text, HostsBegin, HostsEnd);
            bool haveDomains = (domains != null && domains.Count > 0);
            if (!haveDomains && stripped == text) return;   // nothing of ours present and nothing to add

            StringBuilder sb = new StringBuilder();
            sb.Append(stripped);
            if (haveDomains)
            {
                if (stripped.Length > 0 && !stripped.EndsWith("\n")) sb.Append(Environment.NewLine);
                sb.Append(HostsBegin); sb.Append(Environment.NewLine);
                foreach (string d in domains) { sb.Append("0.0.0.0 "); sb.Append(d); sb.Append(Environment.NewLine); }
                sb.Append(HostsEnd); sb.Append(Environment.NewLine);
            }
            File.WriteAllText(hp, sb.ToString());
        }

        static string StripRegion(string text, string begin, string end)
        {
            if (string.IsNullOrEmpty(text)) return "";
            int b = text.IndexOf(begin, StringComparison.OrdinalIgnoreCase);
            if (b < 0) return text;
            int e = text.IndexOf(end, b, StringComparison.OrdinalIgnoreCase);
            if (e < 0) return text.Substring(0, b);          // malformed: cut from the begin marker
            e += end.Length;
            if (e < text.Length && text[e] == '\r') e++;
            if (e < text.Length && text[e] == '\n') e++;
            return text.Substring(0, b) + text.Substring(e);
        }

        int KillEdgeOnce()
        {
            int n = 0;
            try
            {
                Process[] ps = Process.GetProcessesByName("msedge");
                foreach (Process pr in ps)
                {
                    try { pr.Kill(); n++; } catch { } finally { try { pr.Dispose(); } catch { } }
                }
            }
            catch (Exception ex) { Log("WebBlock killEdge error: " + ex.Message); }
            return n;
        }

        // Optional: force Edge Secure DNS (DoH) off so hosts-based blocks aren't
        // bypassed. Non-destructive: only writes when DisableEdgeDoH is set and the
        // value isn't already "off". URLBlocklist works regardless of this.
        void EnsureEdgeDoH(Policy p)
        {
            if (p == null || !p.DisableEdgeDoH) return;
            try
            {
                using (RegistryKey edge = Registry.LocalMachine.CreateSubKey(EdgePolicyKey))
                {
                    if (edge == null) return;
                    object cur = edge.GetValue("DnsOverHttpsMode");
                    if (cur == null || !string.Equals(cur.ToString(), "off", StringComparison.OrdinalIgnoreCase))
                    {
                        edge.SetValue("DnsOverHttpsMode", "off", RegistryValueKind.String);
                        Log("WebBlock: Edge DnsOverHttpsMode set to off.");
                    }
                }
            }
            catch (Exception ex) { Log("WebBlock DoH error: " + ex.Message); }
        }

        // Remove our website-block footprint (used on service stop).
        void ClearWebBlocks()
        {
            try { WriteUrlBlocklist(null); } catch { }
            try { QueueHostsRewrite(null); for (int i = 0; i < 30 && !HostsIdle(); i++) Thread.Sleep(100); } catch { }
            _prevWebDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            _activeWebKey = "U:|H:";
            // also clear any per-user blocks we asserted, so an admin stop unblocks
            try
            {
                Policy p; lock (_gate) { p = _policy; }
                List<UserWebRule> all = new List<UserWebRule>();
                if (p != null && p.UserWebRules != null) all.AddRange(p.UserWebRules);
                all.AddRange(BlocksetWebRules(p, null, true));        // the blockset accounts (enrolment rule only)
                if (all.Count > 0)
                {
                    HashSet<string> cleared = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (UserWebRule r in all)
                        foreach (string u in RuleUsers(r))
                        {
                            if (!cleared.Add(u)) continue;   // each user once
                            string sid = SidForUser(u);
                            if (sid != null)
                            {
                                try { WriteUserEdgeList(sid, "URLBlocklist", null, false); } catch { }
                                try { WriteUserEdgeList(sid, "URLAllowlist", null, false); } catch { }
                            }
                        }
                }
            }
            catch { }
        }

        // ------------------------- per-user website blocking ------------------------
        // For each rule: the domains are BLOCKED whenever NOT inside an AllowWindow.
        // Enforcement is the Edge URLBlocklist written into HKU\<SID>\...\Edge and
        // re-asserted every tick, so deleting it from the user hive is reverted within
        // ~1 s. Note: Edge gives machine (HKLM) policy precedence over user (HKCU) for
        // the same policy unless list-merging is configured, so do NOT also set a
        // machine-wide WebsiteBlocks URLBlocklist while using per-user rules.
        // webPaused: during an admin-set website pause every BLOCK list is written empty. The ALLOW lists
        // stay as they are and stay owned+locked. Running every tick also covers accounts that sign in
        // during the pause. _userWebPrev tracks the empty set, so resuming is a rising edge and closes Edge.
        // extra: rules made from blocksets (BlocksetWebRules); treated exactly like policy rules.
        void EnforceUserWeb(Policy p, bool webPaused, List<UserWebRule> extra)
        {
            if (p == null) return;
            List<UserWebRule> rules = new List<UserWebRule>();
            if (p.UserWebRules != null) rules.AddRange(p.UserWebRules);
            if (extra != null) rules.AddRange(extra);
            if (rules.Count == 0) return;
            DateTime now = DateTime.Now;

            // Per user, build the UNION across all their rules of: the BLOCK set (URLBlocklist)
            // and the ALLOW set (URLAllowlist carve-outs). Each key is OWNED whole per SID, so
            // the full set must be computed before a single write -- two rules each writing
            // would clobber each other every tick.
            Dictionary<string, List<string>> wantByUser =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            Dictionary<string, List<string>> allowByUser =
                new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);

            // Pass 1: every user named in ANY rule gets an entry in both maps (empty default),
            // so a user currently fully allowed is CLEARED, not left stale.
            foreach (UserWebRule r in rules)
                foreach (string u in RuleUsers(r))
                {
                    if (!wantByUser.ContainsKey(u))  wantByUser[u]  = new List<string>();
                    if (!allowByUser.ContainsKey(u)) allowByUser[u] = new List<string>();
                }

            // Pass 2: BLOCK = a rule's Domains, only while NOT inside an allow-window.
            //         ALLOW = a rule's Allow carve-outs, ALWAYS (they only matter when a block
            //         would otherwise catch them; writing one for an unblocked URL is a no-op).
            Dictionary<string, HashSet<string>> seen = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (string u in wantByUser.Keys) seen[u] = new HashSet<string>(BlocksetLogic.Sites);
            foreach (UserWebRule r in rules)
            {
                if (r == null) continue;
                bool blocking = !webPaused && (r.Domains != null && r.Domains.Length > 0) && !InAnyWindow(r.AllowWindows, now);
                foreach (string u in RuleUsers(r))
                {
                    if (blocking)
                    {
                        List<string> bl = wantByUser[u];
                        foreach (string d in r.Domains)
                        {
                            if (string.IsNullOrEmpty(d)) continue;
                            string dn = d.Trim();
                            if (dn.Length > 0 && seen[u].Add(dn)) bl.Add(dn);
                        }
                    }
                    if (r.Allow != null)
                    {
                        List<string> al = allowByUser[u];
                        foreach (string a in r.Allow)
                        {
                            if (string.IsNullOrEmpty(a)) continue;
                            string an = a.Trim();
                            if (an.Length > 0 && !al.Contains(an)) al.Add(an);
                        }
                    }
                }
            }

            foreach (KeyValuePair<string, List<string>> kv in wantByUser)
            {
                string user = kv.Key;
                // Written in PRIORITY order (policy rules first, then locked blocksets, then the rest): Edge reads only the
                // first EdgeListLimit entries, so blockset sites can never push the admin's own entries out.
                List<string> want = kv.Value;
                if (want.Count > EdgeListLimit)
                {
                    BsActLog("edge-limit|" + user, "UserWeb: " + user + " has " + want.Count + " blocked entries; Edge reads only the first "
                             + EdgeListLimit + ", so the last " + (want.Count - EdgeListLimit) + " (blockset sites) are left out.");
                    want = want.GetRange(0, EdgeListLimit);
                }
                List<string> allow = allowByUser[user]; allow.Sort(StringComparer.OrdinalIgnoreCase);
                List<string> wantSorted = new List<string>(want); wantSorted.Sort(StringComparer.OrdinalIgnoreCase);

                string sid = SidForUser(user);
                if (sid == null)
                {
                    // Silent no-op would mean a renamed/typo'd account stops being blocked with
                    // no trace. Warn once per unresolved episode; re-arm when it resolves again.
                    if (_sidWarned.Add(user))
                        Log("UserWeb: cannot resolve account '" + user + "' to a SID; its rules are NOT enforced.");
                    continue;
                }
                _sidWarned.Remove(user);                               // resolved now -> allow a future re-warn

                if (!HiveLoaded(sid)) { _userWebPrev.Remove(user); continue; }   // signed out: nothing live; sign-in starts afresh
                bool written = true;
                try
                {
                    // Own BOTH keys. The allowlist MUST be owned/locked too: otherwise the user
                    // could add their own URLAllowlist entry (e.g. "*") and override every block.
                    if (!UserEdgeListMatches(sid, "URLBlocklist", wantSorted))
                        WriteUserEdgeList(sid, "URLBlocklist", want, p.LockUserPolicyAcl);
                    if (!UserEdgeListMatches(sid, "URLAllowlist", allow))
                        WriteUserEdgeList(sid, "URLAllowlist", allow, p.LockUserPolicyAcl);
                }
                catch (Exception ex) { written = false; Log("UserWeb(" + user + ") error: " + ex.Message); }
                if (!written) continue;          // not remembered: the next pass writes again and still closes Edge

                // rising-edge detection on the BLOCK set -> force Edge to re-read now.
                HashSet<string> prev;
                if (!_userWebPrev.TryGetValue(user, out prev))
                    prev = new HashSet<string>(BlocksetLogic.Sites);
                bool added = false;
                foreach (string d in want) if (!prev.Contains(d)) { added = true; break; }
                HashSet<string> cur = new HashSet<string>(want, BlocksetLogic.Sites);

                if (added)
                {
                    BsActLog("uw|" + user + "|" + want.Count, "UserWeb: block set for " + user + " now " + want.Count + " domain(s), " + allow.Count + " allow.");
                    // close that account's Edge in every session (tabs close, policy re-read); if one may be left, the new
                    // set isn't recorded, so the next pass tries again
                    if (!KillEdgeOfUser(user, sid)) continue;
                }
                else if (cur.Count == 0 && prev.Count > 0)
                {
                    Log("UserWeb: cleared block set for " + user + ".");
                }
                _userWebPrev[user] = cur;
            }
        }

        const int EdgeListLimit = 1000;   // Edge ignores URLBlocklist entries past the 1000th

        // The accounts a rule applies to: Users[] if present, else the single User.
        static IEnumerable<string> RuleUsers(UserWebRule r)
        {
            if (r == null) yield break;
            if (r.Users != null && r.Users.Length > 0)
            {
                foreach (string u in r.Users) if (!string.IsNullOrEmpty(u)) yield return u;
            }
            else if (!string.IsNullOrEmpty(r.User))
            {
                yield return r.User;
            }
        }

        static string SidForUser(string user)
        {
            try
            {
                NTAccount acct = new NTAccount(user);
                SecurityIdentifier sid = (SecurityIdentifier)acct.Translate(typeof(SecurityIdentifier));
                return sid.Value;
            }
            catch { return null; }
        }

        // True if the user hive's <listName> (URLBlocklist|URLAllowlist) already equals 'want'
        // (sorted). If the hive isn't loaded (user not logged in) we treat it as matched.
        static bool HiveLoaded(string sid)
        {
            try { using (RegistryKey hive = Registry.Users.OpenSubKey(sid, false)) return hive != null; }
            catch { return true; }
        }

        bool UserEdgeListMatches(string sid, string listName, List<string> want)
        {
            using (RegistryKey hive = Registry.Users.OpenSubKey(sid, false))
            {
                if (hive == null) return true;
                using (RegistryKey bl = hive.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Edge\" + listName, false))
                {
                    List<string> have = new List<string>();
                    if (bl != null)
                        foreach (string vn in bl.GetValueNames())
                        {
                            object v = bl.GetValue(vn);
                            if (v != null) have.Add(v.ToString());
                        }
                    have.Sort(StringComparer.Ordinal);
                    List<string> w2 = new List<string>(want); w2.Sort(StringComparer.Ordinal);
                    if (have.Count != w2.Count) return false;
                    for (int i = 0; i < w2.Count; i++)
                        if (!string.Equals(have[i], w2[i], StringComparison.Ordinal)) return false;   // exact: Edge treats path case as significant
                    return true;
                }
            }
        }

        // Owns HKU\<sid>\SOFTWARE\Policies\Microsoft\Edge\<listName> (URLBlocklist|URLAllowlist)
        // for this user: clears it, then writes 1..N. Null/empty => leave it absent.
        // When lockAcl is set and a non-empty set was written, lock the key's ACL so the
        // user can't delete/alter it (see LockUserEdgeListAcl).
        void WriteUserEdgeList(string sid, string listName, List<string> domains, bool lockAcl)
        {
            using (RegistryKey hive = Registry.Users.OpenSubKey(sid, true))
            {
                if (hive == null) return;                               // user not logged in / hive not loaded
                using (RegistryKey edge = hive.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Edge"))
                {
                    if (edge == null) return;
                    try { edge.DeleteSubKeyTree(listName, false); } catch { }
                    if (domains == null || domains.Count == 0) return;  // cleared: key left absent (nothing to lock)
                    using (RegistryKey bl = edge.CreateSubKey(listName))
                    {
                        if (bl == null) return;
                        int i = 1;
                        foreach (string d in domains) { bl.SetValue(i.ToString(), d, RegistryValueKind.String); i++; }
                    }
                }
                if (lockAcl)
                {
                    try { LockUserEdgeListAcl(hive, sid, listName); }
                    catch (Exception ex) { Log("UserWeb: ACL lock failed for " + sid + " (" + listName + "): " + ex.Message); }
                }
            }
        }

        // Lock HKU\<sid>\...\Edge\<listName> so the Medium user cannot delete or alter it.
        // Protected DACL (inheritance OFF so the parent's user-writable ACEs don't bleed in):
        //   SYSTEM           = FullControl  (service self-heal / rewrite)
        //   Administrators   = FullControl  (always-recoverable by admin)
        //   the user         = ReadKey      (Edge, running as the user, must READ the policy)
        //   OWNER RIGHTS     = ReadKey      (strips the user's implicit WRITE_DAC-as-owner,
        //                                    so owning the hive key no longer lets them re-ACL it)
        // Best-effort: callers catch/log failure; the 1 s re-assertion remains the fallback.
        void LockUserEdgeListAcl(RegistryKey hive, string sid, string listName)
        {
            RegistrySecurity rs = new RegistrySecurity();
            rs.SetAccessRuleProtection(true, false);   // protected; drop inherited ACEs
            SecurityIdentifier sys = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier adm = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            SecurityIdentifier usr = new SecurityIdentifier(sid);
            SecurityIdentifier own = new SecurityIdentifier("S-1-3-4");           // OWNER RIGHTS
            rs.AddAccessRule(new RegistryAccessRule(sys, RegistryRights.FullControl, AccessControlType.Allow));
            rs.AddAccessRule(new RegistryAccessRule(adm, RegistryRights.FullControl, AccessControlType.Allow));
            rs.AddAccessRule(new RegistryAccessRule(usr, RegistryRights.ReadKey,     AccessControlType.Allow));
            rs.AddAccessRule(new RegistryAccessRule(own, RegistryRights.ReadKey,     AccessControlType.Allow));
            using (RegistryKey k = hive.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Edge\" + listName,
                       RegistryKeyPermissionCheck.ReadWriteSubTree,
                       RegistryRights.ChangePermissions | RegistryRights.ReadPermissions))
            {
                if (k != null) k.SetAccessControl(rs);
            }
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);

        // Kill msedge in the active console session only if that session belongs to 'user'.
        // Close every Edge process that runs as this account, in any session: on the console, in a session left
        // with "Switch user", or started under that account from another session. (Edge re-reads its policy when it
        // starts, and an open tab would otherwise stay usable.) An Edge whose token can't be read (its user can change
        // the token's permissions) counts as its session's user's, as for blockset programs. The account is read and
        // the process stopped through ONE handle. Returns false if one of the account's Edge processes may still be
        // running, so the caller tries again on the next pass.
        bool KillEdgeOfUser(string user, string sid)
        {
            bool gone = true;
            try
            {
                if (sid == null) sid = SidForUser(user);
                if (sid == null) return true;
                foreach (Process pr in Process.GetProcessesByName("msedge"))
                {
                    IntPtr h = IntPtr.Zero;
                    try
                    {
                        int pid = pr.Id;
                        h = OpenProcess(PROCESS_TERMINATE | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                        string owner = (h == IntPtr.Zero) ? null : UserSidOf(h);
                        if (owner == null)
                        {
                            uint ses; string su;
                            if (ProcessIdToSessionId((uint)pid, out ses) && ses != 0 && (su = GetSessionUser(ses)) != null) owner = SidForUser(su);
                        }
                        if (owner == null || !string.Equals(owner, sid, StringComparison.OrdinalIgnoreCase)) continue;
                        if (h == IntPtr.Zero || !TerminateProcess(h, 1))
                            try { if (!pr.HasExited) gone = false; } catch { gone = false; }
                    }
                    catch { }
                    finally { if (h != IntPtr.Zero) CloseHandle(h); try { pr.Dispose(); } catch { } }
                }
            }
            catch (Exception ex) { Log("UserWeb killEdge error: " + ex.Message); gone = false; }
            return gone;
        }

        // ------------------- timed Edge download restriction -------------------
        // A listed user (DownloadRestrict.Users) can self-impose a STRICTER Edge DownloadRestrictions
        // value for a time they choose, from the request window, which sends the request line
        //     DOWNLOADS-<level>-<time>            level: 1 | 2 | 3 | 4      time: <n> | <n>m | <n>h | <n>d
        //     e.g.  DOWNLOADS-3-90 (block ALL downloads, 90 min)   DOWNLOADS-2-4h   DOWNLOADS-3-2d
        // Edge levels (Microsoft's DownloadRestrictions): 1 block dangerous, 2 block potentially
        // dangerous, 3 block ALL downloads, 4 block malicious. 0 (the default) = no extra restriction.
        // Strictness order used here: 4 < 1 < 2 < 3.
        //
        // TIGHTEN-ONLY. The requester is the user in the requesting process's token (see the request
        // channel). The service records, per user and per level, an expiry
        // in an admin-only HKLM ledger; a new request only ever RAISES an expiry (max), never lowers
        // it. The effective level at any instant = the strictest level whose expiry is still in the
        // future, so overlapping requests behave as a union and nothing can shorten or cancel one.
        //
        // ENFORCEMENT. Every tick the service makes HKU\<SID>\...\Edge\DownloadRestrictions equal the
        // effective level (absent when none). Whenever it has to RAISE the live value -- a new/stronger
        // request, a service restart, or the user altering/deleting the value -- it then force-closes
        // that user's Edge in the console session so the browser re-reads policy at once (same as the
        // URLBlocklist rising-edge kill). Expiry and de-escalation never kill Edge.
        // CEILING: the 1 s re-assertion + the Edge-key ACL lock (LockUserPolicyAcl) are the only
        // defences; the service stopping (admin) releases the value, like the web blocks.

        // Strictness rank of an Edge DownloadRestrictions value. 0 for "no restriction"/unknown.
        static int DlRank(int level)
        {
            switch (level)
            {
                case 4: return 1;   // block malicious only
                case 1: return 2;   // block dangerous
                case 2: return 3;   // block potentially dangerous
                case 3: return 4;   // block all
                default: return 0;
            }
        }

        static string DlName(int level)
        {
            switch (level)
            {
                case 1: return "block dangerous downloads";
                case 2: return "block potentially dangerous downloads";
                case 3: return "block ALL downloads";
                case 4: return "block malicious downloads";
                default: return "no restriction";
            }
        }

        static readonly System.Text.RegularExpressions.Regex DlReqRx = new System.Text.RegularExpressions.Regex(
            @"^DOWNLOADS-([0-9])-([0-9]{1,6})([mhd]?)\z",          // \z, not $: no trailing newline either
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // The request line exactly as the window sends it: "DOWNLOADS-3-90", "DOWNLOADS-2-4h", "DOWNLOADS-3-2d".
        // Level must be 1..4, time >= 1 (up to 6 digits), unit m (default) | h | d. Nothing else is accepted.
        static bool TryParseDownloadRequest(string request, out int level, out long minutes)
        {
            level = 0; minutes = 0;
            if (string.IsNullOrEmpty(request)) return false;
            System.Text.RegularExpressions.Match m = DlReqRx.Match(request);
            if (!m.Success) return false;
            level = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (level < 1 || level > 4) { level = 0; return false; }
            long n = long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (n < 1) return false;
            string u = m.Groups[3].Value;
            long mult = (u == "h") ? 60 : (u == "d" ? 1440 : 1);
            minutes = n * mult;
            return true;
        }

        static readonly System.Text.RegularExpressions.Regex DlDelayRx = new System.Text.RegularExpressions.Regex(
            @"^(DOWNLOADS-[0-9]-[0-9]{1,6}[mhd]?)-IN-([0-9]{1,5})\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

        // "DOWNLOADS-3-2h-IN-30": the immediate form plus "-IN-<minutes until it starts>" (0..99999).
        static bool TryParseDelayedDownloadRequest(string request, out int level, out long minutes, out long delayMinutes)
        {
            level = 0; minutes = 0; delayMinutes = 0;
            if (string.IsNullOrEmpty(request)) return false;
            System.Text.RegularExpressions.Match m = DlDelayRx.Match(request);
            if (!m.Success || !TryParseDownloadRequest(m.Groups[1].Value, out level, out minutes)) { level = 0; minutes = 0; return false; }
            delayMinutes = long.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture);
            return true;
        }

        // Strictest level among the still-active ones ('active' maps level -> expiry FILETIME).
        // 0 = none. 'until' = the expiry of the level picked.
        static int DlPick(Dictionary<int,long> active, out long until)
        {
            int best = 0; until = 0;
            foreach (KeyValuePair<int,long> kv in active)
                if (DlRank(kv.Key) > DlRank(best)) { best = kv.Key; until = kv.Value; }
            return best;
        }

        static bool DlLevelAllowed(DownloadRestrictPolicy d, int level)
        {
            if (level < 1 || level > 4) return false;
            if (d == null || d.AllowedLevels == null || d.AllowedLevels.Length == 0) return true;
            foreach (int a in d.AllowedLevels) if (a == level) return true;
            return false;
        }

        static long DlLong(object v)
        {
            try { return (v == null) ? 0 : Convert.ToInt64(v); } catch { return 0; }
        }

        // Raise (never lower) the expiry for one level in the ledger. Returns the stored expiry, or 0 on failure.
        static readonly object _ledgerGate = new object();   // DlRaise (worker) vs DlEffectiveLevel's prune (tick)

        static long DlRaise(string sid, int level, long candidateFt)
        {
            lock (_ledgerGate)
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(DlRegKey + @"\" + sid))
            {
                if (k == null) return 0;
                string name = "L" + level;
                long have = DlLong(k.GetValue(name));
                long want = (candidateFt > have) ? candidateFt : have;
                if (want != have) k.SetValue(name, want, RegistryValueKind.QWord);
                return want;
            }
        }

        // The strictest level whose expiry is still in the future (0 = none), pruning expired values.
        // Returns -1 if the ledger can't be read this tick (caller then leaves the live value alone).
        static int DlEffectiveLevel(string sid, long nowFt, out long untilFt)
        {
            untilFt = 0;
            try
            {
                lock (_ledgerGate)
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(DlRegKey + @"\" + sid, true))
                {
                    if (k == null) return 0;
                    DlPromoteDue(k, nowFt);                    // scheduled restrictions whose start has come
                    Dictionary<int,long> active = new Dictionary<int,long>();
                    for (int lv = 1; lv <= 4; lv++)
                    {
                        string name = "L" + lv;
                        object v = k.GetValue(name);
                        if (v == null) continue;
                        long ft = DlLong(v);
                        if (ft <= nowFt)
                        {
                            // Ended. Kept for DlKeepEndedDays so a clock briefly set ahead can't erase it for good.
                            if (ft <= nowFt - TimeSpan.FromDays(DlKeepEndedDays).Ticks) { try { k.DeleteValue(name, false); } catch { } }
                            continue;
                        }
                        active[lv] = ft;
                    }
                    return DlPick(active, out untilFt);
                }
            }
            catch { untilFt = 0; return -1; }
        }

        // ---- scheduled ("starts in x minutes") restrictions ----
        // Stored next to L1..L4 as P<level>-<startFt> = endFt. When a start comes, the tick PROMOTES it: L<level>
        // is raised to max(L<level>, end) and the P value is deleted (raise first, so there is never a gap). From
        // then on it is an ordinary restriction (Edge is closed on the rise, as for an immediate request).
        // Tighten-only like the rest: no request removes or shortens one; per level, scheduled blocks are kept
        // merged (overlaps become their union; past DlPendingPerLevel the two closest are joined -- only adds time).
        static bool TryParsePendingName(string name, out int level, out long startFt)
        {
            level = 0; startFt = 0;
            if (string.IsNullOrEmpty(name) || name.Length < 4 || name[0] != 'P' || name[2] != '-') return false;
            if (name[1] < '1' || name[1] > '4') return false;
            if (!long.TryParse(name.Substring(3), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out startFt) || startFt <= 0) return false;
            level = name[1] - '0';
            return true;
        }

        // A due entry always moves into L<level> (even one that already ended, within DlKeepEndedDays), so its
        // end time is kept: if the clock was set ahead, the restriction counts again once the clock is right
        // (and, if that is before its scheduled start, it simply starts early -- stricter, never looser).
        static void DlPromoteDue(RegistryKey k, long nowFt)
        {
            long cutoff = nowFt - TimeSpan.FromDays(DlKeepEndedDays).Ticks;
            foreach (string n in k.GetValueNames())
            {
                int lv; long start;
                if (!TryParsePendingName(n, out lv, out start) || start > nowFt) continue;
                long end = DlLong(k.GetValue(n));
                if (end > cutoff)
                {
                    string ln = "L" + lv;
                    if (end > DlLong(k.GetValue(ln))) k.SetValue(ln, end, RegistryValueKind.QWord);
                }
                try { k.DeleteValue(n, false); } catch { }
            }
        }

        // Record a scheduled restriction [startFt, endFt) at 'level' for 'sid'. Returns false on failure.
        static bool DlSchedule(string sid, int level, long startFt, long endFt, long nowFt)
        {
            lock (_ledgerGate)
            using (RegistryKey k = Registry.LocalMachine.CreateSubKey(DlRegKey + @"\" + sid))
            {
                if (k == null) return false;
                string prefix = "P" + level + "-";
                Dictionary<string,long> have = new Dictionary<string,long>(StringComparer.Ordinal);
                List<KeyValuePair<long,long>> live = new List<KeyValuePair<long,long>>();
                foreach (string n in k.GetValueNames())
                {
                    int lv; long start;
                    if (!TryParsePendingName(n, out lv, out start) || lv != level) continue;
                    long end = DlLong(k.GetValue(n));
                    have[n] = end;
                    if (end > nowFt && end > start) live.Add(new KeyValuePair<long,long>(start, end));
                }
                live.Add(new KeyValuePair<long,long>(startFt, endFt));
                List<KeyValuePair<long,long>> merged = MergeTempBlocks(live, DlPendingPerLevel);
                HashSet<string> keep = new HashSet<string>(StringComparer.Ordinal);
                foreach (KeyValuePair<long,long> b in merged)
                {
                    string n = prefix + b.Key.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    keep.Add(n);
                    long cur;
                    if (!have.TryGetValue(n, out cur) || b.Value > cur) k.SetValue(n, b.Value, RegistryValueKind.QWord);
                }
                foreach (KeyValuePair<string,long> kv in have)
                    if (!keep.Contains(kv.Key) && kv.Value > nowFt) { try { k.DeleteValue(kv.Key, false); } catch { } }   // absorbed; ended ones are left for DlPromoteDue
                return true;
            }
        }

        // State of DWORD 'name' under HKU\<sid>\...\Edge, kept OUT of the value channel (a value such as
        // 0xFFFFFFFE reads back as -2 and must not be mistaken for a marker):
        //   0 = hive not loaded (user not signed in), 1 = value absent, 2 = DWORD present ('value' set),
        //   3 = present but not a DWORD (Edge ignores it; we replace it).
        static int ReadUserEdgeDwordState(string sid, string name, out int value)
        {
            value = 0;
            using (RegistryKey hive = Registry.Users.OpenSubKey(sid, false))
            {
                if (hive == null) return 0;
                using (RegistryKey edge = hive.OpenSubKey(EdgePolicyKey, false))
                {
                    if (edge == null) return 1;
                    object v = edge.GetValue(name);
                    if (v == null) return 1;
                    if (v is int) { value = (int)v; return 2; }
                    return 3;
                }
            }
        }

        // Does the live state equal 'want' (-1 = absent)?
        static bool DlLiveMatches(int state, int value, int want)
        {
            return (want < 0) ? (state == 1) : (state == 2 && value == want);
        }

        // Set (level >= 0) or remove (level < 0) the DWORD. False if the hive isn't loaded.
        // When lockAcl is set the Edge key itself is locked so the user can't write/delete values in it.
        bool WriteUserEdgeDword(string sid, string name, int level, bool lockAcl)
        {
            using (RegistryKey hive = Registry.Users.OpenSubKey(sid, true))
            {
                if (hive == null) return false;
                using (RegistryKey edge = hive.CreateSubKey(EdgePolicyKey))
                {
                    if (edge == null) return false;
                    if (level < 0) { try { edge.DeleteValue(name, false); } catch { } }
                    else edge.SetValue(name, level, RegistryValueKind.DWord);
                }
                if (lockAcl && level >= 0)
                {
                    try { LockUserEdgeKeyAcl(hive, sid); }
                    catch (Exception ex) { Log("DownloadRestrict: Edge-key ACL lock failed for " + sid + ": " + ex.Message); }
                }
                return true;
            }
        }

        // Lock HKU\<sid>\...\Edge ITSELF (values live here, so a value can't be protected on its own):
        // protected DACL, SYSTEM + Administrators FullControl, the user + OWNER RIGHTS ReadKey (Edge,
        // running as the user, must read it). The SYSTEM/Admin/user ACEs inherit to subkeys so a list
        // key created later is readable by Edge until LockUserEdgeListAcl tightens it. RegistryKey.
        // SetAccessControl goes through SetSecurityInfo, which DOES push these inheritable ACEs into
        // existing subkeys that are not protected; the URLBlocklist/URLAllowlist keys are protected, so
        // they keep their own ACLs, and any other subkey only becomes read-only to the user (stricter).
        // Note: once this lock is on, setting LockUserPolicyAcl=false no longer makes newly created list
        // keys user-writable (they inherit this key's read-only ACE) -- fails toward stricter.
        void LockUserEdgeKeyAcl(RegistryKey hive, string sid)
        {
            RegistrySecurity rs = new RegistrySecurity();
            rs.SetAccessRuleProtection(true, false);
            SecurityIdentifier sys = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            SecurityIdentifier adm = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            SecurityIdentifier usr = new SecurityIdentifier(sid);
            SecurityIdentifier own = new SecurityIdentifier("S-1-3-4");           // OWNER RIGHTS
            InheritanceFlags inh = InheritanceFlags.ContainerInherit;
            rs.AddAccessRule(new RegistryAccessRule(sys, RegistryRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
            rs.AddAccessRule(new RegistryAccessRule(adm, RegistryRights.FullControl, inh, PropagationFlags.None, AccessControlType.Allow));
            rs.AddAccessRule(new RegistryAccessRule(usr, RegistryRights.ReadKey,     inh, PropagationFlags.None, AccessControlType.Allow));
            rs.AddAccessRule(new RegistryAccessRule(own, RegistryRights.ReadKey,     AccessControlType.Allow));
            using (RegistryKey k = hive.OpenSubKey(EdgePolicyKey, RegistryKeyPermissionCheck.ReadWriteSubTree,
                       RegistryRights.ChangePermissions | RegistryRights.ReadPermissions))
            {
                if (k != null) k.SetAccessControl(rs);
            }
        }

        // Make each listed user's Edge DownloadRestrictions equal the ledger's effective level. Accounts
        // that have a ledger entry but are no longer listed (or the whole DownloadRestrict section was
        // removed) are released, so taking someone off the list really turns it off for them.
        void EnforceDownloadRestrict(Policy p, bool selfPaused)
        {
            DownloadRestrictPolicy d = (p == null) ? null : p.DownloadRestrict;
            long nowFt = DateTime.UtcNow.ToFileTimeUtc();
            bool on = (d != null) && d.Enabled && !selfPaused;   // paused: values released; ledger time keeps running
            bool lockKey = (p != null) && p.LockUserPolicyAcl && (d == null || !d.NoEdgeKeyLock);
            HashSet<string> listed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            bool anyUnresolved = false;

            if (d != null && d.Users != null)
                foreach (string user in d.Users)
                {
                    if (string.IsNullOrEmpty(user)) continue;
                    string sid = SidForUser(user);
                    if (sid == null)
                    {
                        if (_dlSidWarned.Add(user)) Log("DownloadRestrict: cannot resolve account '" + user + "' to a SID; NOT enforced.");
                        anyUnresolved = true;
                        continue;
                    }
                    _dlSidWarned.Remove(user);
                    listed.Add(sid);
                    try
                    {
                        long until = 0;
                        int want = -1;                                 // -1 => value absent (unrestricted)
                        if (on)
                        {
                            int eff = DlEffectiveLevel(sid, nowFt, out until);
                            if (eff < 0) continue;                     // ledger unreadable: leave the live value alone this tick
                            if (eff > 0) want = eff;
                        }
                        ApplyDownloadValue(user, sid, want, until, lockKey, selfPaused ? "paused" : (on ? "expired" : "feature off"));
                    }
                    catch (Exception ex) { Log("DownloadRestrict(" + user + ") error: " + ex.Message); }
                }

            // If a listed name didn't resolve this tick we can't tell its SID from a de-listed one: skip
            // releases this tick rather than briefly lift a still-listed account's restriction.
            if (!anyUnresolved)
            foreach (string sid in DlLedgerSids())
            {
                if (listed.Contains(sid)) continue;
                try { ApplyDownloadValue(sid, sid, -1, 0, false, "account no longer listed"); }
                catch (Exception ex) { Log("DownloadRestrict(" + sid + ") release error: " + ex.Message); }
            }
        }

        // Make one account's live value equal 'want' (-1 = absent). Kills that account's Edge only when the
        // live restriction was RAISED by a write that verifiably stuck.
        void ApplyDownloadValue(string label, string sid, int want, long until, bool lockKey, string releaseWhy)
        {
            int have;
            int st = ReadUserEdgeDwordState(sid, DlValueName, out have);
            if (st == 0) return;                                       // not signed in: nothing live to fix
            if (DlLiveMatches(st, have, want))
            {
                _dlFailLogged.Remove(label);
                if (_dlKillAgain.Contains(label) && (DlRank(want) <= 0 || KillEdgeOfUser(label, null))) _dlKillAgain.Remove(label);   // see below
                return;
            }

            int haveRank = (st == 2) ? DlRank(have) : 0;
            bool tighten = DlRank(want) > haveRank;                    // raising the live restriction?
            if (!WriteUserEdgeDword(sid, DlValueName, want, lockKey && want >= 0)) return;

            int after;
            if (!DlLiveMatches(ReadUserEdgeDwordState(sid, DlValueName, out after), after, want))
            {
                if (_dlFailLogged.Add(label)) Log("DownloadRestrict: write for " + label + " did not stick; will retry.");
                return;                                                // no kill on a failed write (would just loop)
            }
            _dlFailLogged.Remove(label);

            DateTime last;
            DateTime nowUtc = DateTime.UtcNow;                         // UTC: a time-zone/DST change can't stall these timers
            if (!_dlLastLog.TryGetValue(label, out last) || nowUtc < last || (nowUtc - last).TotalSeconds >= 10)
            {
                _dlLastLog[label] = nowUtc;
                if (want < 0)
                    Log("DownloadRestrict: " + label + " released (" + releaseWhy + ").");
                else
                    Log("DownloadRestrict: " + label + " -> level " + want + " (" + DlName(want) + ") until "
                        + DateTime.FromFileTimeUtc(until).ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
                        + (st == 1 ? "." : " (live value was " + (st == 2 ? have.ToString() : "not a DWORD") + ", restored)."));
            }

            if (tighten)
            {
                DateTime lk;
                if (!_dlLastKill.TryGetValue(label, out lk) || nowUtc < lk || (nowUtc - lk).TotalSeconds >= DlKillMinGapSeconds)
                {
                    _dlLastKill[label] = nowUtc;
                    // close that account's Edge everywhere: tabs + policy re-read; if one may be left, try again next pass
                    if (KillEdgeOfUser(label, null)) _dlKillAgain.Remove(label); else _dlKillAgain.Add(label);
                }
            }
        }

        // SIDs that have a ledger subkey (anyone who ever made a request).
        static List<string> DlLedgerSids()
        {
            List<string> r = new List<string>();
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(DlRegKey, false))
                    if (k != null) foreach (string n in k.GetSubKeyNames()) if (n.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) r.Add(n);
            }
            catch { }
            return r;
        }

        // Service stopping: release the value we own (stopping is the admin's release valve, same as
        // the web blocks). The ledger stays, so a restart re-imposes whatever time is left.
        void ClearDownloadRestrictions()
        {
            Policy p; lock (_gate) { p = _policy; }
            DownloadRestrictPolicy d = (p == null) ? null : p.DownloadRestrict;
            HashSet<string> sids = new HashSet<string>(DlLedgerSids(), StringComparer.OrdinalIgnoreCase);
            if (d != null && d.Users != null)
                foreach (string user in d.Users)
                {
                    if (string.IsNullOrEmpty(user)) continue;
                    string sid = SidForUser(user);
                    if (sid != null) sids.Add(sid);
                }
            foreach (string sid in sids)
                try { WriteUserEdgeDword(sid, DlValueName, -1, false); } catch { }
        }

        // Request: the CALLER (identified by its process token) self-imposes a level for some minutes,
        // starting now (delayMinutes = 0) or in delayMinutes.
        string RequestDownloads(Policy p, string sid, string who, int level, long minutes, long delayMinutes)
        {
            DownloadRestrictPolicy d = p.DownloadRestrict;
            if (d == null || !d.Enabled) return "NO Download restriction is turned off in the rules.";
            string user = null;
            if (d.Users != null)
                foreach (string u in d.Users)
                {
                    if (string.IsNullOrEmpty(u)) continue;
                    string us = SidForUser(u);
                    if (us != null && string.Equals(us, sid, StringComparison.OrdinalIgnoreCase)) { user = u; break; }
                }
            if (user == null)
            {
                LogReq("DownloadRestrict: request from " + who + " refused (not one of DownloadRestrict.Users).");
                return "NO This account isn't listed for download restriction.";
            }
            return RecordDownloadRequest(d, sid, user, level, minutes, delayMinutes);
        }

        // The listed account 'user' (SID 'sid') asked for 'level' for 'minutes', starting in 'delayMinutes'.
        string RecordDownloadRequest(DownloadRestrictPolicy d, string sid, string user, int level, long minutes, long delayMinutes)
        {
            if (!DlLevelAllowed(d, level))
            {
                LogReq("DownloadRestrict: request from " + user + " refused (level " + level + " not in AllowedLevels).");
                return "NO That level isn't allowed by the rules.";
            }
            long max = (d.MaxMinutes > 0) ? d.MaxMinutes : DlDefaultMaxMinutes;
            bool clamped = false;
            if (minutes > max) { minutes = max; clamped = true; }
            long maxDelay = Math.Min(99999, (d.MaxDelayMinutes > 0) ? d.MaxDelayMinutes : DlDefaultMaxDelay);
            if (delayMinutes > maxDelay) return "NO The latest start allowed is in " + maxDelay + " minutes.";
            if (delayMinutes > 0)
            {
                DateTime startUtc = DateTime.UtcNow.AddMinutes(delayMinutes);
                long sFt = startUtc.ToFileTimeUtc(), eFt = startUtc.AddMinutes(minutes).ToFileTimeUtc();
                bool okSched;
                try { okSched = DlSchedule(sid, level, sFt, eFt, DateTime.UtcNow.ToFileTimeUtc()); }
                catch (Exception ex) { LogReq("DownloadRestrict: ledger write failed for " + user + ": " + ex.Message); return "NO Couldn't record it: " + ex.Message; }
                if (!okSched) { LogReq("DownloadRestrict: ledger write failed for " + user + "."); return "NO Couldn't record it."; }
                System.Globalization.CultureInfo inv = System.Globalization.CultureInfo.InvariantCulture;
                string from = startUtc.ToLocalTime().ToString("ddd d MMM HH:mm", inv), to = DateTime.FromFileTimeUtc(eFt).ToLocalTime().ToString("ddd d MMM HH:mm", inv);
                LogAccepted("DownloadRestrict: " + user + " scheduled level " + level + " (" + DlName(level) + ") from " + from + " to " + to
                    + (clamped ? " (clamped to MaxMinutes)" : "") + ".");
                return "OK " + char.ToUpperInvariant(DlName(level)[0]) + DlName(level).Substring(1) + " from " + from + " to " + to
                    + (clamped ? " (cut to the longest allowed)" : "") + ". This can't be undone.";
            }

            long want = DateTime.UtcNow.AddMinutes(minutes).ToFileTimeUtc(), stored;
            try { stored = DlRaise(sid, level, want); }
            catch (Exception ex) { LogReq("DownloadRestrict: ledger write failed for " + user + ": " + ex.Message); return "NO Couldn't record it: " + ex.Message; }
            if (stored == 0) { LogReq("DownloadRestrict: ledger write failed for " + user + "."); return "NO Couldn't record it."; }

            string until = DateTime.FromFileTimeUtc(stored).ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            LogAccepted("DownloadRestrict: " + user + " requested level " + level + " (" + DlName(level) + ") for " + minutes + " min"
                + (clamped ? " (clamped to MaxMinutes)" : "") + "; level now held until " + until + ".");
            return "OK " + char.ToUpperInvariant(DlName(level)[0]) + DlName(level).Substring(1) + " until " + until
                + (stored > want ? " (an earlier request already runs longer)" : clamped ? " (cut to the longest allowed)" : "") + ".";
        }

        // --------------------- title agent (per-session, HIGH) ----------------
        // A session-0 service cannot enumerate or close another session's windows.
        // So window-TITLE blocking runs in-session: this service launches
        // CTTitleAgent.exe into the active console session with a HIGH-integrity
        // token (DuplicateTokenEx -> set IL to S-1-16-12288 -> CreateProcessAsUser),
        // and relaunches it whenever it isn't running for the current console user.
        // The agent gets the SAME TitleBlocks (published by PublishAgentRules) and filters patterns to
        // its own session's user, so launching it into whatever session is active is
        // safe -- a user with no applicable patterns just idles.
        //
        // CEILING: window titles belong to the user's programs; this is a robust enforcer
        // on a soft signal. Only the active console session is covered (single-seat
        // threat model); a disconnected second session gets the agent when it becomes
        // the console session (and the Frozen rule already governs who may stay on).
        // The title agent's own rules -- TitleBlocks and Blocksets.ProtectedFolders -- published to an admin-only key the
        // agent reads (HKLM\SOFTWARE\CTEnforcer\AgentRules), so the agent never opens policy.json, which standard
        // accounts can open and hold. Rewritten whenever the loaded policy changes; "Ready" = 1 is written last, and the
        // agent closes nothing until it is there.
        const string AgentRulesRegKey = @"SOFTWARE\CTEnforcer\AgentRules";
        Policy _agentRulesFor; bool _agentRulesFailLogged;
        void PublishAgentRules(Policy p)
        {
            if (p == null || object.ReferenceEquals(p, _agentRulesFor)) return;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(AgentRulesRegKey))
                {
                    if (k == null) return;
                    k.DeleteValue("Ready", false);          // the agent pauses (closes nothing) while the rules are being replaced
                    List<string> names = new List<string>();
                    int n = 0;
                    if (p.TitleBlocks != null)
                        foreach (TitleBlock tb in p.TitleBlocks)
                        {
                            if (tb == null || tb.Patterns == null) continue;
                            List<string> us = new List<string>();
                            if (tb.Users != null)
                                foreach (string u in tb.Users)
                                    if (!string.IsNullOrEmpty(u) && u.Trim().Length > 0 && u.IndexOf(',') < 0 && u.IndexOf('\0') < 0) us.Add(u.Trim());
                            if (tb.Users != null && tb.Users.Length > 0 && us.Count == 0) continue;   // only unusable names: applies to nobody
                            List<string> v = new List<string>();
                            v.Add(us.Count == 0 ? "*" : string.Join(",", us.ToArray()));
                            foreach (string pat in tb.Patterns) if (!string.IsNullOrEmpty(pat) && pat.IndexOf('\0') < 0) v.Add(pat);
                            if (v.Count < 2) continue;
                            string name = "T" + (++n).ToString(System.Globalization.CultureInfo.InvariantCulture);
                            k.SetValue(name, v.ToArray(), RegistryValueKind.MultiString);
                            names.Add(name);
                        }
                    List<string> pf = new List<string>();
                    if (p.Blocksets != null && p.Blocksets.ProtectedFolders != null)
                        foreach (string f in p.Blocksets.ProtectedFolders) if (!string.IsNullOrEmpty(f) && f.IndexOf('\0') < 0) pf.Add(f);
                    k.SetValue("ProtectedFolders", pf.ToArray(), RegistryValueKind.MultiString);
                    foreach (string old in k.GetValueNames())
                        if (old.Length > 1 && old[0] == 'T' && !names.Contains(old)) k.DeleteValue(old, false);
                    k.SetValue("Ready", 1, RegistryValueKind.DWord);
                }
                _agentRulesFor = p;
                if (_agentRulesFailLogged) Log("TitleAgent: the agent's rules are published again.");
                _agentRulesFailLogged = false;
            }
            catch (Exception ex)
            {
                if (!_agentRulesFailLogged) Log("TitleAgent: couldn't publish the agent's rules (it may close nothing until this works; retrying every second): " + ex.Message);
                _agentRulesFailLogged = true;
            }
        }

        void EnsureTitleAgent(Policy p)
        {
            bool policyTitles = p != null && p.TitleBlocks != null && p.TitleBlocks.Length > 0;
            if (p == null || (!policyTitles && _liveTitleUsers.Count == 0)) return;        // nothing to enforce
            if (!File.Exists(AgentExe)) return;                                            // not installed yet

            uint sid = WTSGetActiveConsoleSessionId();
            if (sid == 0xFFFFFFFF || sid == 0) return;     // no console / session 0 is non-interactive
            string user = GetSessionUser(sid);
            if (string.IsNullOrEmpty(user)) return;        // login screen, nobody to protect
            if (!policyTitles && !_liveTitleUsers.Contains(user)) return;   // only blockset titles, none for this user now

            if (AgentRunningInSession(sid)) return;         // already up for this session

            // Debounce relaunch so a crash-looping agent isn't respawned every tick.
            if (_lastAgentLaunchTick != 0 && TickAge(_lastAgentLaunchTick) < AgentRelaunchSeconds * 1000) return;
            _lastAgentLaunchTick = Environment.TickCount | 1;

            LaunchAgentDetached(sid, user);
        }

        // Live check (not a stored pid): is OUR agent running in this session?
        // Three conditions, all required:
        //   - name "CTTitleAgent"                         (cheap filter)
        //   - image path == admin-only AgentExe           (as reported by the kernel, so a
        //     program that only shares the name doesn't count)
        //   - integrity level >= HIGH                     (only the service can start it at HIGH,
        //     so a copy that the user started doesn't count)
        // If any check can't be evaluated we return false -> the service launches the real
        // HIGH agent (fail-safe direction; a harmless brief double-launch at worst).
        bool AgentRunningInSession(uint sid)
        {
            try
            {
                foreach (Process pr in Process.GetProcessesByName("CTTitleAgent"))
                {
                    try
                    {
                        uint ps;
                        if (ProcessIdToSessionId((uint)pr.Id, out ps) && ps == sid)
                        {
                            string path = GetImagePath(pr.Id);
                            if (path != null && string.Equals(path, AgentExe, StringComparison.OrdinalIgnoreCase)
                                && GetProcessIntegrityLevel(pr.Id) >= SECURITY_MANDATORY_HIGH_RID)
                                return true;   // genuine HIGH agent from the admin-only path
                        }
                    }
                    catch { }
                    finally { try { pr.Dispose(); } catch { } }
                }
            }
            catch { }
            return false;
        }

        // Integrity RID of a process (SECURITY_MANDATORY_*_RID), or -1 if it can't be read.
        // SYSTEM can query any process's token; a user-started process is MEDIUM (0x2000),
        // the service-launched agent is HIGH (0x3000).
        // Integrity RID of a process through a handle the caller holds, or -1.
        static int IntegrityOfHandle(IntPtr h)
        {
            IntPtr tok = IntPtr.Zero;
            try { return OpenProcessToken(h, TOKEN_QUERY, out tok) ? TokenIntegrity(tok) : -1; }
            catch { return -1; }
            finally { if (tok != IntPtr.Zero) CloseHandle(tok); }
        }

        static int GetProcessIntegrityLevel(int pid)
        {
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return -1;
            IntPtr tok = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(h, TOKEN_QUERY, out tok)) return -1;
                return TokenIntegrity(tok);
            }
            catch { return -1; }
            finally { if (tok != IntPtr.Zero) CloseHandle(tok); CloseHandle(h); }
        }

        // Integrity RID of an open token, or -1.
        static int TokenIntegrity(IntPtr tok)
        {
            try
            {
                int len = 0;
                GetTokenInformation(tok, TokenIntegrityLevel, IntPtr.Zero, 0, out len);  // size probe
                if (len <= 0) return -1;
                IntPtr buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (!GetTokenInformation(tok, TokenIntegrityLevel, buf, len, out len)) return -1;
                    IntPtr pSid = Marshal.ReadIntPtr(buf);                 // TOKEN_MANDATORY_LABEL.Label.Sid
                    if (pSid == IntPtr.Zero) return -1;
                    int count = Marshal.ReadByte(pSid, 1);                 // SubAuthorityCount
                    if (count < 1) return -1;
                    return Marshal.ReadInt32(pSid, 8 + (count - 1) * 4);   // last subauthority = integrity RID
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch { return -1; }
        }

        // Terminate every title agent (used on admin service stop, for symmetry with
        // ClearWebBlocks: stopping the service -- an admin action -- relaxes enforcement).
        void KillAgents()
        {
            try
            {
                foreach (Process pr in Process.GetProcessesByName("CTTitleAgent"))
                {
                    try { pr.Kill(); } catch { } finally { try { pr.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        // Launch AgentExe into 'session' as that session's user, at HIGH integrity.
        bool LaunchAgentHigh(uint session)
        {
            IntPtr hUser = IntPtr.Zero, hDup = IntPtr.Zero, env = IntPtr.Zero, rawEnv = IntPtr.Zero,
                   pSid = IntPtr.Zero, pTml = IntPtr.Zero;
            try
            {
                if (!WTSQueryUserToken(session, out hUser) || hUser == IntPtr.Zero)
                { Log("TitleAgent: WTSQueryUserToken failed, err=" + Marshal.GetLastWin32Error()); return false; }

                if (!DuplicateTokenEx(hUser, MAXIMUM_ALLOWED, IntPtr.Zero,
                                      SecurityImpersonation, TokenPrimary, out hDup) || hDup == IntPtr.Zero)
                { Log("TitleAgent: DuplicateTokenEx failed, err=" + Marshal.GetLastWin32Error()); return false; }

                // Set integrity level HIGH (S-1-16-12288) on the duplicated primary token.
                if (!ConvertStringSidToSid("S-1-16-12288", out pSid) || pSid == IntPtr.Zero)
                { Log("TitleAgent: ConvertStringSidToSid failed, err=" + Marshal.GetLastWin32Error()); return false; }

                TOKEN_MANDATORY_LABEL tml = new TOKEN_MANDATORY_LABEL();
                tml.Label.Sid = pSid;
                tml.Label.Attributes = SE_GROUP_INTEGRITY;
                int tmlLen = Marshal.SizeOf(typeof(TOKEN_MANDATORY_LABEL)) + GetLengthSid(pSid);
                pTml = Marshal.AllocHGlobal(tmlLen);
                Marshal.StructureToPtr(tml, pTml, false);
                if (!SetTokenInformation(hDup, TokenIntegrityLevel, pTml, tmlLen))
                { Log("TitleAgent: SetTokenInformation(IL) failed, err=" + Marshal.GetLastWin32Error()); return false; }

                // Build the user environment, then pass a SANITIZED copy: the block also holds
                // settings that the user controls, and some of those change how a .NET program
                // starts. FilterEnvironmentBlock keeps only an allowlist. On filter failure we
                // leave env == Zero so CreateProcessAsUser uses the service's clean SYSTEM
                // environment -- NEVER the original block.
                if (CreateEnvironmentBlock(out rawEnv, hDup, false) && rawEnv != IntPtr.Zero)
                    env = FilterEnvironmentBlock(rawEnv);

                STARTUPINFO si = new STARTUPINFO();
                si.cb = Marshal.SizeOf(typeof(STARTUPINFO));
                si.lpDesktop = @"winsta0\default";
                PROCESS_INFORMATION pi = new PROCESS_INFORMATION();

                uint flags = CREATE_NO_WINDOW;
                if (env != IntPtr.Zero) flags |= CREATE_UNICODE_ENVIRONMENT;

                bool ok = CreateProcessAsUser(hDup, AgentExe, "\"" + AgentExe + "\"",
                                              IntPtr.Zero, IntPtr.Zero, false, flags, env, BaseDir, ref si, out pi);
                if (!ok) { Log("TitleAgent: CreateProcessAsUser failed, err=" + Marshal.GetLastWin32Error()); return false; }

                if (pi.hThread  != IntPtr.Zero) CloseHandle(pi.hThread);
                if (pi.hProcess != IntPtr.Zero) CloseHandle(pi.hProcess);
                return true;
            }
            finally
            {
                if (env    != IntPtr.Zero) Marshal.FreeHGlobal(env);                        // our sanitized copy
                if (rawEnv != IntPtr.Zero) { try { DestroyEnvironmentBlock(rawEnv); } catch { } }  // original user block
                if (pTml   != IntPtr.Zero) Marshal.FreeHGlobal(pTml);
                if (pSid   != IntPtr.Zero) LocalFree(pSid);
                if (hDup   != IntPtr.Zero) CloseHandle(hDup);
                if (hUser  != IntPtr.Zero) CloseHandle(hUser);
            }
        }

        // Copy a user environment block, keeping only allowlisted variables, so that
        // no user-set one that changes how .NET starts can reach the HIGH agent.
        // Returns a new Unicode block for CreateProcessAsUser (free with Marshal.FreeHGlobal),
        // or IntPtr.Zero on failure (caller then launches with the clean SYSTEM environment,
        // never the tainted original).
        static IntPtr FilterEnvironmentBlock(IntPtr src)
        {
            if (src == IntPtr.Zero) return IntPtr.Zero;
            try
            {
                List<string> keep = new List<string>();
                IntPtr p = src;
                while (true)
                {
                    string entry = Marshal.PtrToStringUni(p);
                    if (string.IsNullOrEmpty(entry)) break;             // double-NUL terminator
                    int eq = entry.IndexOf('=');
                    string name = (eq > 0) ? entry.Substring(0, eq) : "";
                    if (eq > 0 && UserEnvAllowed(name) && !IsDangerousEnv(name)) keep.Add(entry);   // only the user's own folders and names
                    p = (IntPtr)(p.ToInt64() + (long)(entry.Length + 1) * 2);  // advance past string + NUL (UTF-16)
                }
                // Everything about the machine (Windows folder, PATH, processor...) comes from the service's own
                // environment, which a standard account can't change.
                foreach (string n in MachineEnv)
                {
                    string v = Environment.GetEnvironmentVariable(n);
                    if (!string.IsNullOrEmpty(v)) keep.Add(n + "=" + v);
                }
                keep.Sort(delegate(string a, string b)
                {
                    string na = a.Substring(0, a.IndexOf('=')), nb = b.Substring(0, b.IndexOf('='));
                    return string.Compare(na, nb, StringComparison.OrdinalIgnoreCase);
                });
                StringBuilder sb = new StringBuilder();
                foreach (string e in keep) { sb.Append(e); sb.Append('\0'); }
                sb.Append('\0');                                        // final terminator
                byte[] bytes = Encoding.Unicode.GetBytes(sb.ToString());
                IntPtr block = Marshal.AllocHGlobal(bytes.Length);
                Marshal.Copy(bytes, 0, block, bytes.Length);
                return block;
            }
            catch { return IntPtr.Zero; }
        }

        // The agent gets ONLY these variables from the user's environment (which the user controls through
        // HKCU\Environment); a compatibility layer, a profiler or a changed PATH can't reach it.
        static readonly string[] UserEnvAllow = { "USERNAME", "USERDOMAIN", "USERDOMAIN_ROAMINGPROFILE", "USERPROFILE", "HOMEDRIVE",
            "HOMEPATH", "APPDATA", "LOCALAPPDATA", "TEMP", "TMP", "LOGONSERVER", "SESSIONNAME" };
        static readonly string[] MachineEnv = { "SystemRoot", "windir", "SystemDrive", "ComSpec", "PATH", "PATHEXT", "ProgramData",
            "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432", "CommonProgramFiles", "CommonProgramFiles(x86)", "CommonProgramW6432",
            "ALLUSERSPROFILE", "PUBLIC", "OS", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER",
            "PROCESSOR_LEVEL", "PROCESSOR_REVISION", "DriverData", "COMPUTERNAME" };
        static bool UserEnvAllowed(string name)
        {
            foreach (string a in UserEnvAllow) if (string.Equals(a, name, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        static bool IsDangerousEnv(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            string n = name.ToUpperInvariant();
            return n.StartsWith("COR_")             // COR_ENABLE_PROFILING / COR_PROFILER / COR_PROFILER_PATH*
                || n.StartsWith("COMPLUS_")         // COMPLUS_Version etc. (CLR behavior / sabotage)
                || n.StartsWith("CORECLR_")         // .NET Core profiler (harmless to strip here)
                || n.StartsWith("DOTNET_")          // .NET Core startup hooks / additional deps
                || n.StartsWith("APPDOMAIN_MANAGER"); // custom AppDomainManager injection
        }

        // ---- launcher interop (High token into the user session) ----
        // NOTE: WTSGetActiveConsoleSessionId, GetSessionUser/WTSQuerySessionInformation,
        // ProcessIdToSessionId, OpenProcess, CloseHandle are declared above and reused.
        const uint MAXIMUM_ALLOWED          = 0x02000000;
        const uint SE_GROUP_INTEGRITY       = 0x00000020;
        const uint CREATE_UNICODE_ENVIRONMENT = 0x00000400;
        const uint CREATE_NO_WINDOW         = 0x08000000;
        const int  SecurityImpersonation    = 2;   // SECURITY_IMPERSONATION_LEVEL
        const int  TokenPrimary             = 1;   // TOKEN_TYPE
        const int  TokenIntegrityLevel      = 25;  // TOKEN_INFORMATION_CLASS
        const int  SECURITY_MANDATORY_HIGH_RID = 0x3000;   // High integrity (Medium=0x2000, System=0x4000)

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int len, out int retLen);
        [DllImport("wtsapi32.dll", SetLastError = true)]
        static extern bool WTSQueryUserToken(uint sessionId, out IntPtr token);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool DuplicateTokenEx(IntPtr existing, uint access, IntPtr sa, int impLevel, int tokenType, out IntPtr newToken);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool SetTokenInformation(IntPtr token, int tokenInfoClass, IntPtr info, int len);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool CreateProcessAsUser(IntPtr token, string appName, string cmdLine,
            IntPtr procAttrs, IntPtr threadAttrs, bool inherit, uint flags, IntPtr env, string curDir,
            ref STARTUPINFO si, out PROCESS_INFORMATION pi);
        [DllImport("advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        static extern bool ConvertStringSidToSid(string sid, out IntPtr psid);
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern int GetLengthSid(IntPtr psid);
        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool CreateEnvironmentBlock(out IntPtr env, IntPtr token, bool inherit);
        [DllImport("userenv.dll", SetLastError = true)]
        static extern bool DestroyEnvironmentBlock(IntPtr env);
        [DllImport("kernel32.dll")]
        static extern IntPtr LocalFree(IntPtr p);

        [StructLayout(LayoutKind.Sequential)]
        struct SID_AND_ATTRIBUTES { public IntPtr Sid; public uint Attributes; }
        [StructLayout(LayoutKind.Sequential)]
        struct TOKEN_MANDATORY_LABEL { public SID_AND_ATTRIBUTES Label; }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        struct STARTUPINFO
        {
            public int cb; public string lpReserved; public string lpDesktop; public string lpTitle;
            public int dwX; public int dwY; public int dwXSize; public int dwYSize;
            public int dwXCountChars; public int dwYCountChars; public int dwFillAttribute;
            public int dwFlags; public short wShowWindow; public short cbReserved2;
            public IntPtr lpReserved2; public IntPtr hStdInput; public IntPtr hStdOutput; public IntPtr hStdError;
        }
        [StructLayout(LayoutKind.Sequential)]
        struct PROCESS_INFORMATION { public IntPtr hProcess; public IntPtr hThread; public int dwProcessId; public int dwThreadId; }

        // ------------------------------- host ---------------------------------
        static void Main() { ServiceBase.Run(new CTEnforcerService()); }
    }
}
