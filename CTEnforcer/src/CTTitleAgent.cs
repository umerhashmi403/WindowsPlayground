/*
 * CTTitleAgent  --  per-session, HIGH-integrity window-title blocker
 * ==========================================================================
 * Self-binding aid for the machine OWNER. Companion to CTEnforcer.
 *
 * WHY THIS EXISTS
 *   A session-0 service (CTEnforcer) cannot enumerate another session's windows
 *   -- window stations/desktops are per-session. So title blocking (e.g.
 *   "*Steam Browser*") must run INSIDE the user's interactive session. CTEnforcer
 *   (LocalSystem) launches this agent into the target session with a HIGH
 *   integrity token (DuplicateTokenEx -> set IL -> CreateProcessAsUser). Running HIGH
 *   means the Medium standard user can neither stop it nor change it (mandatory policy:
 *   no write-up).
 *
 * HONEST CEILING
 *   A window title belongs to the program that shows it, and closing a window is a
 *   request that the program can refuse. This agent is a robust ENFORCER on a SOFT
 *   signal. Prefer a capability/endpoint block (firewall/URLBlocklist) where one exists.
 *
 * WHAT IT DOES
 *   Every ~1 s: enumerate visible top-level windows, read each title, and for any
 *   title matching a configured glob pattern (* and ? wildcards, case-insensitive),
 *   PostMessage(WM_CLOSE). Patterns come from two admin-only places:
 *     - the admin's TitleBlocks from policy.json, filtered to the patterns that apply to THIS session's user. Since
 *       2026-12-13 the agent no longer opens policy.json (standard accounts can open that file too): CTEnforcer
 *       publishes TitleBlocks and Blocksets.ProtectedFolders under HKLM\SOFTWARE\CTEnforcer\AgentRules, and the
 *       agent closes nothing until they are there;
 *     - BLOCKSETS (2026-12-03): HKLM\SOFTWARE\CTEnforcer\LiveTitles, value = this user's name,
 *       REG_MULTI_SZ. CTEnforcer writes there the title patterns of the blocksets in force right now
 *       (it does the schedule, pause and lock logic). A blockset pattern NEVER closes a window whose
 *       process runs at HIGH integrity or above, lives under %SystemRoot%, can't be inspected, is a
 *       protected program, or lives in a protected folder (Cold Turkey's and CTEnforcer's, plus
 *       Blocksets.ProtectedFolders) -- CTBlocksets.cs, BlocksetLogic.IsProtected. TitleBlocks are the admin's own
 *       rules and are applied as before.
 *
 * BUILD: .NET Framework 4.8. C# 5 ONLY (in-box v4.0.30319 csc): no ?. , no $"" ,
 * no digit separators. Build as a WINDOWED exe so no console appears:
 *   csc /target:winexe /platform:x64 /out:CTTitleAgent.exe /reference:System.Web.Extensions.dll CTTitleAgent.cs CTBlocksets.cs
 * Place next to CTEnforcer.exe at C:\Program Files\CTEnforcer\CTTitleAgent.exe.
 * It logs to %LOCALAPPDATA%\CTTitleAgent\agent.log (the agent runs as the user,
 * at High integrity, so it cannot write Program Files -- its log lives in-profile).
 */

using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using CTEnforcerShared;

namespace CTTitleAgent
{
    static class Program
    {
        static string _logPath;
        static List<string> _patterns = new List<string>();
        static string[] _protectedFolders;                                      // Blocksets.ProtectedFolders, as published by the service
        static Dictionary<IntPtr, DateTime> _closeLogged = new Dictionary<IntPtr, DateTime>();   // hwnd -> last "closed" log (UTC)
        const long AgentLogMaxBytes = 1000000;                                   // trim the in-profile log past ~1 MB
        static readonly EnumWindowsProc _enumCb = EnumProc;   // keep delegate alive (no GC during EnumWindows)
        const string LiveTitlesKey = @"SOFTWARE\CTEnforcer\LiveTitles";
        static string[] _live = new string[0];                                  // blockset patterns in force for this user
        static string _liveShown = "";
        static string[] _liveFolded = new string[0];                            // _live, lowercased once
        static bool _liveReadLogged, _liveTypeLogged;
        static int _rot;                                                        // windows checked (for tests)
        static readonly Dictionary<IntPtr,string> _noMatch = new Dictionary<IntPtr,string>();   // hwnd -> title checked, no match
        static string _noMatchFor;                                              // the pattern set _noMatch was made for
        static readonly Dictionary<IntPtr,long> _checkedAt = new Dictionary<IntPtr,long>();   // hwnd -> pass it was last checked in
        static readonly Dictionary<IntPtr,long> _dueSince = new Dictionary<IntPtr,long>();    // hwnd -> pass since which it has waited to be checked
        static long _pass;
        [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
        static IntPtr Foreground() { try { return GetForegroundWindow(); } catch { return IntPtr.Zero; } }
        const int BlocksetBudgetMs = 300;                                       // blockset matching time per pass
        static readonly string _windowsDir = SafeWindowsDir();
        static readonly uint _selfPid = (uint)System.Diagnostics.Process.GetCurrentProcess().Id;

        static void Main()
        {
            // NO single-instance mutex here on purpose: the agent must not depend on a name
            // that a standard account can use too. CTEnforcer is the single-instance
            // authority instead (it only launches when no agent from the admin-only path is
            // already running in the session); a rare double-launch just double-closes the
            // same windows, which is harmless and idempotent.
            try
            {
                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CTTitleAgent");
                Directory.CreateDirectory(dir);
                _logPath = Path.Combine(dir, "agent.log");
            }
            catch { _logPath = null; }

            Log("CTTitleAgent started as " + SafeUser());
            while (true)
            {
                try { Tick(); } catch (Exception ex) { Log("tick error: " + ex.Message); }
                try { Thread.Sleep(1000); } catch { }
            }
        }

        static string SafeUser() { try { return Environment.UserName; } catch { return "?"; } }

        // The agent's own rules -- the admin's TitleBlocks and Blocksets.ProtectedFolders -- as CTEnforcer publishes
        // them under HKLM\SOFTWARE\CTEnforcer\AgentRules (admin-write only): "T<n>" = { "*" or "user1,user2", pattern,
        // pattern, ... }, "ProtectedFolders", and "Ready" = 1, written last. The agent never opens policy.json, which
        // standard accounts can open too (and hold, so that reading it would wait). Until the rules are published
        // nothing is closed, so a blockset title can never close a window of a protected folder's program early.
        // A read error keeps the previous rules.
        const string AgentRulesKey = @"SOFTWARE\CTEnforcer\AgentRules";
        static bool _rulesReady, _rulesReadLogged;
        static string _rulesShown;
        static void LoadAgentRules()
        {
            List<string> pats = new List<string>();
            string[] folders = null;
            bool ready = false;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(AgentRulesKey, false))
                {
                    object r = (k == null) ? null : k.GetValue("Ready");
                    if (r is int && (int)r == 1)
                    {
                        ready = true;
                        string me = SafeUser();
                        folders = k.GetValue("ProtectedFolders") as string[];
                        foreach (string n in k.GetValueNames())
                        {
                            if (n.Length < 2 || n[0] != 'T') continue;
                            string[] v = k.GetValue(n) as string[];
                            if (v == null || v.Length < 2) continue;
                            bool applies = (v[0] == "*");
                            if (!applies)
                                foreach (string u in v[0].Split(','))
                                    if (string.Equals(u.Trim(), me, StringComparison.OrdinalIgnoreCase)) { applies = true; break; }
                            if (!applies) continue;
                            for (int i = 1; i < v.Length; i++)
                                if (!string.IsNullOrEmpty(v[i]) && !pats.Contains(v[i])) pats.Add(v[i]);
                        }
                    }
                }
                if (_rulesReadLogged) { Log("AgentRules readable again."); _rulesReadLogged = false; }
            }
            catch (Exception ex)
            {
                if (!_rulesReadLogged) Log("couldn't read AgentRules (keeping the previous rules): " + ex.Message);
                _rulesReadLogged = true;
                return;
            }
            _patterns = pats; _protectedFolders = folders; _rulesReady = ready;
            string shown = (ready ? "R\n" : "-\n") + string.Join("\n", pats.ToArray()) + "\n|\n" + (folders == null ? "" : string.Join("\n", folders));
            if (shown != _rulesShown)
            {
                _rulesShown = shown;
                Log(ready ? ("rules for " + SafeUser() + ": " + pats.Count + " title pattern(s)" + (pats.Count == 0 ? "" : " (" + string.Join(" | ", pats.ToArray()) + ")")
                             + ", " + (folders == null ? 0 : folders.Length) + " protected folder(s)")
                          : "rules not published yet; nothing is closed until they are.");
            }
        }

        static string SafeWindowsDir() { try { return Environment.GetFolderPath(Environment.SpecialFolder.Windows); } catch { return null; } }

        // Blockset patterns in force for this user, as CTEnforcer published them. Key or value missing => none.
        // A read error keeps the previous list (the service is the one that ends a blockset).
        static void LoadLiveTitles()
        {
            string[] v;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(LiveTitlesKey, false))
                {
                    object raw = (k == null) ? null : k.GetValue(SafeUser());
                    v = raw as string[];
                    if (raw != null && v == null && !_liveTypeLogged) { Log("LiveTitles value for " + SafeUser() + " isn't a multi-string; ignored."); _liveTypeLogged = true; }
                }
                if (_liveReadLogged) { Log("LiveTitles readable again."); _liveReadLogged = false; }
            }
            catch (Exception ex)
            {
                if (!_liveReadLogged) Log("couldn't read LiveTitles (keeping the previous list): " + ex.Message);
                _liveReadLogged = true;
                return;
            }
            List<string> l = new List<string>();
            HashSet<string> seen = new HashSet<string>(BlocksetLogic.Folded);       // the same rule the service uses
            if (v != null)
                foreach (string pat in v)
                    if (!string.IsNullOrEmpty(pat) && pat.Length <= 200 && l.Count < 1000 && seen.Add(pat)) l.Add(pat);   // the service allows 1000 per account
            // _live and _liveFolded are always replaced together (index i of one is index i of the other). The change
            // key joins with a line break, which a pattern can't contain, so two different lists never look alike.
            string[] live = l.ToArray(), folded = new string[live.Length];
            for (int i = 0; i < live.Length; i++) folded[i] = live[i].ToLowerInvariant();
            _live = live; _liveFolded = folded;
            string key = string.Join("\n", live);
            if (key != _liveShown)
            {
                _liveShown = key;
                Log("blockset titles for " + SafeUser() + ": " + live.Length + (live.Length == 0 ? "" : " (" + string.Join(" | ", live) + ")"));
            }
        }

        static void Tick()
        {
            LoadAgentRules();
            LoadLiveTitles();
            if (!_rulesReady) return;                          // nothing is closed until the service has published the rules
            if (_patterns.Count == 0 && _live.Length == 0) return;
            _windows.Clear();
            EnumWindows(_enumCb, IntPtr.Zero);                 // collects visible titled windows
            MatchWindows();
        }

        // Match the collected windows (split out so it can be tested without a desktop).
        static void MatchWindows()
        {
            // 1. The admin's TitleBlocks, over every window.
            if (_patterns.Count > 0)
                foreach (KeyValuePair<IntPtr,string> w in _windows)
                    foreach (string pat in _patterns)
                        if (GlobMatch(w.Value, pat)) { Close(w.Key, w.Value, "pattern " + pat); break; }
            // 2. Blockset titles, under a time budget per pass: the account controls both the patterns and the
            //    titles, so this part must not be able to hold up the admin's rules. A window whose title was already
            //    checked against the current patterns without a match isn't checked again until its title changes;
            //    the rest are checked shortest title first (cheapest first), and a pass that runs out of time
            //    continues on the next pass.
            if (_live.Length > 0 && _windows.Count > 0)
            {
                if (_noMatchFor != _liveShown) { _noMatch.Clear(); _noMatchFor = _liveShown; }
                string[] live = _live, folded = _liveFolded;       // one consistent pair for the whole pass
                _pass++;
                IntPtr fg = Foreground();
                List<KeyValuePair<IntPtr,string>> todo = new List<KeyValuePair<IntPtr,string>>();
                HashSet<IntPtr> present = new HashSet<IntPtr>();
                foreach (KeyValuePair<IntPtr,string> w in _windows)
                {
                    present.Add(w.Key);
                    string seen;
                    if (_noMatch.TryGetValue(w.Key, out seen) && seen == w.Value) continue;   // unchanged, no match before
                    if (!_dueSince.ContainsKey(w.Key)) _dueSince[w.Key] = _pass;           // waiting to be checked since now
                    todo.Add(w);
                }
                List<IntPtr> gone = new List<IntPtr>();
                foreach (IntPtr h in _noMatch.Keys) if (!present.Contains(h)) gone.Add(h);
                foreach (IntPtr h in gone) _noMatch.Remove(h);
                gone.Clear();
                foreach (IntPtr h in _checkedAt.Keys) if (!present.Contains(h)) gone.Add(h);
                foreach (IntPtr h in gone) _checkedAt.Remove(h);
                gone.Clear();
                foreach (IntPtr h in _dueSince.Keys) if (!present.Contains(h)) gone.Add(h);
                foreach (IntPtr h in gone) _dueSince.Remove(h);
                // Order: the window in front first (always checked, even past the budget); then the windows that have
                // waited longest to be checked (since they appeared, or since their title changed after their last
                // check), so a pass that runs out of time continues where it stopped, and new windows -- even ones
                // re-created every second -- queue BEHIND those already waiting; shortest title first among equals.
                todo.Sort(delegate(KeyValuePair<IntPtr,string> x, KeyValuePair<IntPtr,string> y)
                {
                    bool xf = (x.Key == fg && fg != IntPtr.Zero), yf = (y.Key == fg && fg != IntPtr.Zero);
                    if (xf != yf) return xf ? -1 : 1;
                    long cx, cy; _dueSince.TryGetValue(x.Key, out cx); _dueSince.TryGetValue(y.Key, out cy);
                    int c = cx.CompareTo(cy);
                    return (c != 0) ? c : x.Value.Length.CompareTo(y.Value.Length);
                });
                System.Diagnostics.Stopwatch sw = System.Diagnostics.Stopwatch.StartNew();
                foreach (KeyValuePair<IntPtr,string> w in todo)
                {
                    if (sw.ElapsedMilliseconds > BlocksetBudgetMs && !(w.Key == fg && fg != IntPtr.Zero)) break;
                    string t = w.Value;
                    // a very long title is matched by its first and its last 512 characters
                    string head = ((t.Length > 1024) ? t.Substring(0, 512) : t).ToLowerInvariant();
                    string tail = (t.Length > 1024) ? t.Substring(t.Length - 512).ToLowerInvariant() : null;
                    bool hit = false;
                    for (int i = 0; i < folded.Length; i++)
                        if (BlocksetLogic.GlobMatchFolded(head, folded[i]) || (tail != null && BlocksetLogic.GlobMatchFolded(tail, folded[i])))
                        {
                            hit = true;
                            if (WindowIsProtected(w.Key))
                                LogOncePerMinute(w.Key, "left window '" + t + "' open (blockset pattern " + live[i] + "): its program runs elevated, is part of Windows, or is protected");
                            else
                                Close(w.Key, t, "blockset pattern " + live[i]);
                            break;
                        }
                    if (!hit) _noMatch[w.Key] = t;
                    _checkedAt[w.Key] = _pass;
                    _dueSince.Remove(w.Key);                           // checked: waits again only from its next change
                    _rot++;
                }
            }
            if (_closeLogged.Count > 500)
            {
                DateTime cut = DateTime.UtcNow.AddMinutes(-2);
                List<IntPtr> old = new List<IntPtr>();
                foreach (KeyValuePair<IntPtr,DateTime> kv in _closeLogged) if (kv.Value < cut) old.Add(kv.Key);
                foreach (IntPtr h in old) _closeLogged.Remove(h);
                if (_closeLogged.Count > 5000) _closeLogged.Clear();
            }
        }
        static readonly List<KeyValuePair<IntPtr,string>> _windows = new List<KeyValuePair<IntPtr,string>>();

        static void Close(IntPtr hWnd, string title, string what)
        {
            PostMessage(hWnd, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            // a window that ignores/vetoes WM_CLOSE is re-posted every second; log it once a minute
            LogOncePerMinute(hWnd, "closed window '" + title + "' (" + what + ")");
        }

        static void LogOncePerMinute(IntPtr hWnd, string msg)
        {
            DateTime last, now = DateTime.UtcNow;
            if (!_closeLogged.TryGetValue(hWnd, out last) || (now - last).TotalSeconds >= 60 || now < last)
            {
                _closeLogged[hWnd] = now;
                Log(msg);
            }
        }

        static bool EnumProc(IntPtr hWnd, IntPtr lParam)
        {
            try
            {
                if (!IsWindowVisible(hWnd)) return true;
                int len = GetWindowTextLength(hWnd);
                if (len <= 0) return true;
                StringBuilder sb = new StringBuilder(len + 2);
                GetWindowText(hWnd, sb, sb.Capacity);
                string title = sb.ToString();
                if (title.Length == 0) return true;
                _windows.Add(new KeyValuePair<IntPtr,string>(hWnd, title));
            }
            catch { }
            return true;   // keep enumerating
        }

        // Blockset titles never close a window of a protected process (see BlocksetLogic.IsProtected). Anything
        // that can't be read counts as protected. A Store app's window belongs to ApplicationFrameHost.exe (part of
        // Windows); the app itself owns a child window, so that child's process is the one judged.
        static bool WindowIsProtected(IntPtr hWnd)
        {
            uint pid;
            GetWindowThreadProcessId(hWnd, out pid);
            string path; int il;
            if (!Inspect(pid, out path, out il)) return true;
            if (path != null && _windowsDir != null
                && string.Equals(path, Path.Combine(_windowsDir, @"System32\ApplicationFrameHost.exe"), StringComparison.OrdinalIgnoreCase))
            {
                uint app = HostedAppPid(hWnd, pid);
                if (app == 0 || !Inspect(app, out path, out il)) return true;     // no app inside (or unreadable): leave it
            }
            return BlocksetLogic.IsProtected(path, null, il, _windowsDir, _protectedFolders, OwnerCached);
        }

        // Owner of a program file under %SystemRoot%, without ever waiting: the file is opened on the owner thread
        // (opening a file can be made to wait by whoever holds it open), and until the answer is in the window counts
        // as protected (BlocksetLogic.OwnerPending). Readable owners are kept; an unreadable one for a minute.
        static readonly Dictionary<string,string> _owners = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        static readonly Dictionary<string,DateTime> _ownerNone = new Dictionary<string,DateTime>(StringComparer.OrdinalIgnoreCase);
        static readonly Queue<string> _ownerQueue = new Queue<string>();
        static readonly HashSet<string> _ownerQueued = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        static readonly AutoResetEvent _ownerSignal = new AutoResetEvent(false);
        static Thread _ownerThread;
        static string OwnerCached(string path)
        {
            lock (_owners)
            {
                string o; DateTime seen;
                if (_owners.TryGetValue(path, out o)) return o;
                if (_ownerNone.TryGetValue(path, out seen))
                {
                    TimeSpan age = DateTime.UtcNow - seen;
                    if (age >= TimeSpan.Zero && age.TotalSeconds < 60) return null;
                    _ownerNone.Remove(path);
                }
                if (_ownerQueued.Count < 500 && _ownerQueued.Add(path)) _ownerQueue.Enqueue(path);
                if (_ownerThread == null)
                {
                    _ownerThread = new Thread(OwnerLoop);
                    _ownerThread.IsBackground = true;
                    _ownerThread.Start();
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
                lock (_owners) if (_ownerQueue.Count > 0) path = _ownerQueue.Dequeue();
                if (path == null) { try { _ownerSignal.WaitOne(5000); } catch { } continue; }
                string r = BlocksetLogic.FileOwnerSid(path);
                lock (_owners)
                {
                    _ownerQueued.Remove(path);
                    if (r != null) { if (_owners.Count > 2000) _owners.Clear(); _owners[path] = r; }
                    else { if (_ownerNone.Count > 2000) _ownerNone.Clear(); _ownerNone[path] = DateTime.UtcNow; }
                }
            }
        }

        static bool Inspect(uint pid, out string path, out int il)
        {
            path = null; il = -1;
            if (pid == 0 || pid == _selfPid) return false;
            IntPtr h = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (h == IntPtr.Zero) return false;
            try
            {
                StringBuilder sb = new StringBuilder(32768);
                int size = sb.Capacity;
                path = QueryFullProcessImageName(h, 0, sb, ref size) ? sb.ToString(0, size) : null;
                if (path != null && path.IndexOf('~') >= 0)
                {
                    // An 8.3 short name: use the file's real long name, read through an attribute-only handle (no folder
                    // listing, nothing that can be made to wait). If it can't be read, the window counts as protected.
                    string full = FinalPath(path);
                    if (full == null || full.IndexOf('~') >= 0) { il = -1; path = null; return true; }   // il -1 => protected
                    path = full;
                }
                il = IntegrityOf(h);
                return true;
            }
            catch { return false; }
            finally { CloseHandle(h); }
        }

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
                    int n = GetFinalPathNameByHandleW(h, sb, sb.Capacity, 0);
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

        // The process of the first child window that belongs to another process (a hosted Store app), or 0.
        static uint _hostPid, _foundPid;
        static readonly EnumWindowsProc _childCb = ChildProc;
        static uint HostedAppPid(IntPtr frame, uint framePid)
        {
            _hostPid = framePid; _foundPid = 0;
            EnumChildWindows(frame, _childCb, IntPtr.Zero);
            return _foundPid;
        }
        static bool ChildProc(IntPtr child, IntPtr lParam)
        {
            uint p;
            GetWindowThreadProcessId(child, out p);
            if (p != 0 && p != _hostPid) { _foundPid = p; return false; }
            return true;
        }

        // Integrity RID of an open process, or -1.
        static int IntegrityOf(IntPtr hProc)
        {
            IntPtr tok = IntPtr.Zero;
            try
            {
                if (!OpenProcessToken(hProc, TOKEN_QUERY, out tok)) return -1;
                int len = 0;
                GetTokenInformation(tok, TokenIntegrityLevel, IntPtr.Zero, 0, out len);
                if (len <= 0) return -1;
                IntPtr buf = Marshal.AllocHGlobal(len);
                try
                {
                    if (!GetTokenInformation(tok, TokenIntegrityLevel, buf, len, out len)) return -1;
                    IntPtr pSid = Marshal.ReadIntPtr(buf);
                    if (pSid == IntPtr.Zero) return -1;
                    int count = Marshal.ReadByte(pSid, 1);
                    if (count < 1) return -1;
                    return Marshal.ReadInt32(pSid, 8 + (count - 1) * 4);
                }
                finally { Marshal.FreeHGlobal(buf); }
            }
            catch { return -1; }
            finally { if (tok != IntPtr.Zero) CloseHandle(tok); }
        }

        // case-insensitive glob (* and ?) with linear backtracking (shared with the request window's checks)
        static bool GlobMatch(string text, string pat) { return BlocksetLogic.GlobMatch(text, pat); }

        // Lines go to a queue that a logger thread writes: the log is in the user's own profile, so the user could
        // hold the file open, and that must never hold up closing windows. Titles are shown with control characters
        // escaped and each line is capped. Past ~1 MB the log moves to agent.log.1 (one older copy is kept).
        static readonly Queue<string> _logQ = new Queue<string>();
        static readonly AutoResetEvent _logSignal = new AutoResetEvent(false);
        static Thread _logThread;
        static void Log(string m)
        {
            if (_logPath == null) return;
            StringBuilder sb = new StringBuilder(DateTime.Now.ToString("s") + "  ");
            foreach (char c in (m ?? ""))
            {
                if (sb.Length > 420) { sb.Append("..."); break; }
                System.Globalization.UnicodeCategory k = char.GetUnicodeCategory(c);
                if (char.IsControl(c) || k == System.Globalization.UnicodeCategory.Format || k == System.Globalization.UnicodeCategory.LineSeparator
                    || k == System.Globalization.UnicodeCategory.ParagraphSeparator) sb.Append("\\x").Append(((int)c).ToString("X4")); else sb.Append(c);
            }
            lock (_logQ)
            {
                if (_logQ.Count >= 1000) _logQ.Dequeue();          // a stuck log drops its oldest lines, never blocks
                _logQ.Enqueue(sb.ToString());
                if (_logThread == null)
                {
                    _logThread = new Thread(LogWriter);
                    _logThread.IsBackground = true;
                    _logThread.Start();
                }
            }
            _logSignal.Set();
        }
        static void LogWriter()
        {
            while (true)
            {
                _logSignal.WaitOne(5000);
                List<string> lines = new List<string>();
                lock (_logQ) { while (_logQ.Count > 0) lines.Add(_logQ.Dequeue()); }
                if (lines.Count == 0) continue;
                try
                {
                    FileInfo fi = new FileInfo(_logPath);
                    if (fi.Exists && fi.Length > AgentLogMaxBytes)
                    {
                        string old = _logPath + ".1";
                        try { if (File.Exists(old)) File.Delete(old); File.Move(_logPath, old); } catch { File.WriteAllText(_logPath, ""); }
                    }
                    File.AppendAllText(_logPath, string.Join(Environment.NewLine, lines.ToArray()) + Environment.NewLine);
                }
                catch { }
            }
        }

        // ------------------------------- interop -------------------------------
        const uint WM_CLOSE = 0x0010;
        delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lParam);
        [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowTextLength(IntPtr hWnd);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr hWnd, StringBuilder s, int max);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
        [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumWindowsProc cb, IntPtr lParam);
        const int PROCESS_QUERY_LIMITED_INFORMATION = 0x1000, TOKEN_QUERY = 0x8, TokenIntegrityLevel = 25;
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, uint pid);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(IntPtr h, int flags, StringBuilder name, ref int size);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool OpenProcessToken(IntPtr h, int access, out IntPtr tok);
        [DllImport("advapi32.dll", SetLastError = true)] static extern bool GetTokenInformation(IntPtr tok, int cls, IntPtr buf, int len, out int ret);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    }
}
