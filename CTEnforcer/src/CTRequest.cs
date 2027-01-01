/*
 * CTRequest  --  CTEnforcer's request window
 * ==========================================================================
 * Self-binding aid for the machine OWNER. Companion to CTEnforcer.
 *
 * FIVE TABS
 *   My requests  The two TIGHTEN-ONLY requests: forfeit next Saturday's extra time, and a timed Edge
 *                download restriction. Sent to CTEnforcer over its local pipe (see "REQUESTS" below).
 *   Block <name> TIGHTEN-ONLY: block the sign-in-schedule account(s) starting in x minutes for y minutes.
 *                Can't be cancelled or shortened once sent, not even before it starts.
 *   Blocksets    Lists of programs, window titles and websites blocked for UserA and/or UserB on a weekly
 *                grid of half-hours, or once (starts in x, lasts y). Any account can make one. While it is
 *                locked (until a date chosen when it is made; a one-time one until it ends) it can only be
 *                made stricter; "Unlock" needs the administrator password (an elevated copy of this window
 *                sends BLOCKSET-UNLOCK, which the service serves only to an elevated administrator).
 *   Pause        STARTING a pause needs an administrator: the window relaunches itself with the "runas"
 *                verb, Windows asks for the admin password, and only that elevated copy writes the
 *                admin-only key HKLM\SOFTWARE\CTEnforcer\Pause (one value, State). Its approval box is
 *                built only from checked numbers and the session's account name from Windows, and must
 *                be answered within 2 minutes. ENDING a pause early, or SHORTENING it, is open to anyone
 *                (both only tighten): "End pause now" sends ENDPAUSE and "Shorten" sends SHORTENPAUSE-<n>
 *                (end in n minutes, only if that is earlier) over the pipe.
 *   All rules    A read-only report of every rule for every account, with what is in force right now.
 *
 * REQUESTS
 *   This window is the ONLY way to make a request; there are no drop folders. It connects to
 *   \\.\pipe\CTEnforcer.Requests, checks that the other end is the process the Service Control Manager
 *   reports for the CTEnforcer service (so a look-alike pipe is refused before anything is sent), sends one line
 *   (FORFEIT | DOWNLOADS-<level>-<n>[m|h|d][-IN-<x>] | TEMPBLOCK-<x>-<y> | ENDPAUSE | SHORTENPAUSE-<n> | BLOCKSET-SAVE <base64> |
 *   BLOCKSET-DELETE <id> <rev> | BLOCKSET-UNLOCK <id> <rev>) and shows the one-line answer. The service serves
 *   only C:\Program Files\CTEnforcer\CTRequest.exe and takes the account from this process's token.
 *
 * WHY IT ADDS NO RISK
 *   Run normally it is the signed-in user at Medium integrity, with no privilege. Every request it can
 *   send only tightens, and CTEnforcer validates each one itself. It READS policy.json and the HKLM
 *   ledgers (all readable by Users). The loosening actions, starting a pause and unlocking a blockset, happen
 *   only in a copy that Windows has elevated with an admin's password (CTEnforcer caps a pause at
 *   Pause.MaxMinutes, and checks that an unlock comes from an elevated administrator).
 *
 * BUILD: .NET Framework 4.8. C# 5 ONLY (in-box v4.0.30319 csc): no ?. , no $"" , no exception filters.
 *   csc /target:winexe /platform:x64 /out:CTRequest.exe /reference:System.Windows.Forms.dll
 *       /reference:System.Drawing.dll /reference:System.Web.Extensions.dll CTRequest.cs CTBlocksets.cs
 * Place next to CTEnforcer.exe in C:\Program Files\CTEnforcer\ (allowed by AppLocker's default
 * Program Files rule). Do NOT register it as a service or task; the user starts it when wanted.
 */

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using Microsoft.Win32;
using CTEnforcerShared;

namespace CTRequest
{
    // The policy keys this window shows; unknown keys are ignored by the serializer.
    public sealed class UiPolicy
    {
        public string[] BlockedUsers { get; set; }
        public string FrozenAction { get; set; }
        public UiWindow[] FrozenSchedule { get; set; }
        public UiWindow[] AllowWindows { get; set; }
        public bool EnableSaturdayForfeit { get; set; }
        public UiWebRule[] UserWebRules { get; set; }
        public UiSiteBlock[] WebsiteBlocks { get; set; }
        public UiTitleBlock[] TitleBlocks { get; set; }
        public string[] BlockedPaths { get; set; }
        public string[] BlockedNames { get; set; }
        public UiWindow[] Schedule { get; set; }
        public UiDownloadRestrict DownloadRestrict { get; set; }
        public UiPause Pause { get; set; }
        public UiTempBlock TempBlock { get; set; }
        public UiBlocksets Blocksets { get; set; }
    }
    public sealed class UiBlocksets
    {
        public bool Enabled { get; set; }
        public string[] Users { get; set; }
        public int MaxLockDays { get; set; }
        public int MaxBlocksets { get; set; }
        public int MaxOnceDelayMinutes { get; set; }
        public int MaxOnceMinutes { get; set; }
    }
    public sealed class UiWindow
    {
        public int[] Days { get; set; }
        public string Start { get; set; }
        public string End { get; set; }
        public bool Forfeitable { get; set; }
    }
    public sealed class UiWebRule
    {
        public string _note { get; set; }
        public string User { get; set; }
        public string[] Users { get; set; }
        public string[] Domains { get; set; }
        public string[] Allow { get; set; }
        public UiWindow[] AllowWindows { get; set; }
    }
    public sealed class UiSiteBlock
    {
        public string[] Domains { get; set; }
        public UiWindow[] Windows { get; set; }
        public string Method { get; set; }
    }
    public sealed class UiTitleBlock
    {
        public string[] Patterns { get; set; }
        public string[] Users { get; set; }
    }
    public sealed class UiDownloadRestrict
    {
        public bool Enabled { get; set; }
        public string[] Users { get; set; }
        public int[] AllowedLevels { get; set; }
        public int MaxMinutes { get; set; }
        public int MaxDelayMinutes { get; set; }
    }
    public sealed class UiTempBlock
    {
        public bool Enabled { get; set; }
        public int MaxDelayMinutes { get; set; }
        public int MaxMinutes { get; set; }
    }
    public sealed class UiPause
    {
        public bool Enabled { get; set; }
        public int MaxMinutes { get; set; }
    }

    static class Program
    {
        [STAThread]
        static int Main(string[] args)
        {
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            if (args != null && args.Length > 0 && args[0] == "--set-pause")
                return RequestForm.SetPauseElevated(args);   // the elevated copy: write the pause and exit
            if (args != null && args.Length > 0 && args[0] == "--blockset-unlock")
                return RequestForm.UnlockBlocksetElevated(args);   // the elevated copy: ask the service to unlock, then exit
            Application.Run(new RequestForm());
            return 0;
        }
    }

    sealed class RequestForm : Form
    {
        // Same paths and names the service uses (CTEnforcerService.cs).
        const string PolicyPath   = @"C:\Program Files\CTEnforcer\policy.json";
        const string PipeName     = "CTEnforcer.Requests";
        const string ForfeitKey   = @"SOFTWARE\CTEnforcer\Forfeits";
        const string DlKey        = @"SOFTWARE\CTEnforcer\DownloadRestrict";
        const string TempBlockKey = @"SOFTWARE\CTEnforcer\TempBlocks";
        const string PauseKey     = @"SOFTWARE\CTEnforcer\Pause";
        const int    DefaultMaxMinutes = 10080;
        const int    DefaultPauseMaxMinutes = 1440;
        const int PauseWeb = 1, PauseFrozen = 2, PauseTitle = 4, PauseSelf = 8, PauseApps = 16, PauseAll = 31;
        static readonly int[] LevelOrder = { 3, 2, 1, 4 };   // strictest first (service rank: 4 < 1 < 2 < 3)
        static readonly string[] DayNames = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };

        UiPolicy _policy;
        string _policyError;
        readonly string _me = SafeUserName();
        readonly string _mySid = SafeSid();

        TabControl _tabs;
        Label _forfeitStatus, _dlStatus, _result, _pauseStatus, _tbStatus, _tbNote;
        Button _forfeitButton, _dlButton, _pauseButton, _endPauseButton, _shortenButton, _tbButton;
        ComboBox _level, _unit, _pauseUnit, _shortenUnit, _tbDelayUnit, _tbUnit, _dlDelayUnit;
        NumericUpDown _amount, _pauseAmount, _shortenAmount, _tbDelay, _tbAmount, _dlDelay;
        GroupBox _tbGroup;
        TabPage _tbPage, _rulesPage;
        CheckBox _pWeb, _pFrozen, _pTitle, _pApps, _pSelf;
        TextBox _rules;
        Timer _watch;
        DateTime _watchStart;       // when the admin step for a pause started
        Process _elevated;          // the elevated copy setting a pause
        string _pauseBefore;        // the pause record before the admin step (to tell a new pause from an old one)

        public RequestForm()
        {
            Text = "CTEnforcer requests";
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false;
            StartPosition = FormStartPosition.CenterScreen;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            Font = new Font("Segoe UI", 9F);
            ClientSize = new Size(500, 520);

            _tabs = new TabControl();
            _tabs.SetBounds(8, 8, 484, 440);
            Controls.Add(_tabs);
            TabPage tReq = new TabPage("My requests");
            TabPage tBlock = new TabPage("Temporary block");
            TabPage tSets = new TabPage("Blocksets");
            TabPage tPause = new TabPage("Pause");
            TabPage tRules = new TabPage("All rules");
            _tbPage = tBlock; _rulesPage = tRules;
            _tabs.TabPages.Add(tReq); _tabs.TabPages.Add(tBlock); _tabs.TabPages.Add(tSets); _tabs.TabPages.Add(tPause); _tabs.TabPages.Add(tRules);
            _tabs.SelectedIndexChanged += delegate
            {
                if (_tabs.SelectedTab == tRules) RefreshRules();
                if (_tabs.SelectedTab == tSets) RefreshBlocksets();
            };

            BuildRequestsTab(tReq);
            BuildTempBlockTab(tBlock);
            BuildBlocksetsTab(tSets);
            BuildPauseTab(tPause);
            BuildRulesTab(tRules);

            // ---- bottom ----
            _result = new Label();
            _result.SetBounds(12, 454, 310, 60);
            Controls.Add(_result);
            Button refresh = new Button(); refresh.Text = "Refresh"; refresh.SetBounds(330, 486, 78, 26);
            refresh.Click += delegate { LoadPolicy(); RefreshAll(); };
            Controls.Add(refresh);
            Button close = new Button(); close.Text = "Close"; close.SetBounds(414, 486, 78, 26);
            close.Click += delegate { Close(); };
            Controls.Add(close);
            CancelButton = close;

            _watch = new Timer();
            _watch.Interval = 500;
            _watch.Tick += OnWatchTick;

            LoadPolicy();
            RefreshAll();
        }

        // =============================== layout ===============================
        void BuildRequestsTab(TabPage pg)
        {
            Label intro = new Label();
            intro.Text = "Signed in as " + _me + ". Both requests only make your rules stricter. Neither can be shortened or cancelled from this account.";
            intro.SetBounds(8, 8, 456, 34);
            pg.Controls.Add(intro);

            GroupBox gf = new GroupBox();
            gf.Text = "Give up next Saturday's extra time";
            gf.SetBounds(8, 44, 456, 114);
            pg.Controls.Add(gf);
            _forfeitStatus = new Label();
            _forfeitStatus.SetBounds(12, 22, 432, 54);
            gf.Controls.Add(_forfeitStatus);
            _forfeitButton = new Button();
            _forfeitButton.SetBounds(12, 80, 280, 28);
            _forfeitButton.Click += OnForfeit;
            gf.Controls.Add(_forfeitButton);

            GroupBox gd = new GroupBox();
            gd.Text = "Restrict Edge downloads";
            gd.SetBounds(8, 164, 456, 244);
            pg.Controls.Add(gd);
            Label lb = new Label(); lb.Text = "Block:"; lb.SetBounds(12, 27, 50, 20); gd.Controls.Add(lb);
            _level = new ComboBox();
            _level.DropDownStyle = ComboBoxStyle.DropDownList;
            _level.SetBounds(70, 24, 374, 24);
            gd.Controls.Add(_level);
            Label lw = new Label(); lw.Text = "Starts in:"; lw.SetBounds(12, 59, 58, 20); gd.Controls.Add(lw);
            _dlDelay = NewAmount(1); _dlDelay.Minimum = 0; _dlDelay.Value = 0;   // NewAmount's minimum is 1: lower it before setting 0
            _dlDelay.SetBounds(70, 56, 90, 24); gd.Controls.Add(_dlDelay);
            _dlDelayUnit = NewUnit(); _dlDelayUnit.SelectedIndex = 0; _dlDelayUnit.SetBounds(168, 56, 110, 24); gd.Controls.Add(_dlDelayUnit);
            Label lwn = new Label(); lwn.Text = "(0 = now)"; lwn.SetBounds(286, 59, 150, 20); gd.Controls.Add(lwn);
            Label lf = new Label(); lf.Text = "For:"; lf.SetBounds(12, 91, 50, 20); gd.Controls.Add(lf);
            _amount = NewAmount(2); _amount.SetBounds(70, 88, 90, 24); gd.Controls.Add(_amount);
            _unit = NewUnit(); _unit.SetBounds(168, 88, 110, 24); gd.Controls.Add(_unit);
            _dlStatus = new Label();
            _dlStatus.SetBounds(12, 118, 432, 80);
            gd.Controls.Add(_dlStatus);
            _dlButton = new Button();
            _dlButton.Text = "Apply restriction...";
            _dlButton.SetBounds(12, 204, 200, 28);
            _dlButton.Click += OnDownload;
            gd.Controls.Add(_dlButton);
            Label note = new Label();
            note.Text = "Edge closes when it starts.";
            note.SetBounds(220, 210, 224, 20);
            gd.Controls.Add(note);
        }

        void BuildTempBlockTab(TabPage pg)
        {
            _tbStatus = new Label();
            _tbStatus.SetBounds(8, 8, 456, 80);
            pg.Controls.Add(_tbStatus);

            _tbGroup = new GroupBox();
            _tbGroup.Text = "New block";
            _tbGroup.SetBounds(8, 92, 456, 132);
            pg.Controls.Add(_tbGroup);
            Label ls = new Label(); ls.Text = "Starts in:"; ls.SetBounds(12, 29, 70, 20); _tbGroup.Controls.Add(ls);
            _tbDelay = NewAmount(30); _tbDelay.Minimum = 0; _tbDelay.SetBounds(86, 26, 90, 24); _tbGroup.Controls.Add(_tbDelay);
            _tbDelayUnit = NewUnit(); _tbDelayUnit.SelectedIndex = 0; _tbDelayUnit.SetBounds(184, 26, 110, 24); _tbGroup.Controls.Add(_tbDelayUnit);
            Label lf = new Label(); lf.Text = "Lasts:"; lf.SetBounds(12, 61, 70, 20); _tbGroup.Controls.Add(lf);
            _tbAmount = NewAmount(2); _tbAmount.SetBounds(86, 58, 90, 24); _tbGroup.Controls.Add(_tbAmount);
            _tbUnit = NewUnit(); _tbUnit.SetBounds(184, 58, 110, 24); _tbGroup.Controls.Add(_tbUnit);
            _tbButton = new Button();
            _tbButton.SetBounds(12, 92, 280, 28);
            _tbButton.Click += OnTempBlock;
            _tbGroup.Controls.Add(_tbButton);

            _tbNote = new Label();
            _tbNote.SetBounds(8, 232, 456, 110);
            pg.Controls.Add(_tbNote);
        }

        void BuildPauseTab(TabPage pg)
        {
            _pauseStatus = new Label();
            _pauseStatus.SetBounds(8, 8, 456, 62);
            pg.Controls.Add(_pauseStatus);

            GroupBox gs = new GroupBox();
            gs.Text = "What to pause";
            gs.SetBounds(8, 72, 456, 152);
            pg.Controls.Add(gs);
            _pWeb    = NewCheck(gs, 22,  "Website blocks (every site and browser page, all accounts)", true);
            _pFrozen = NewCheck(gs, 47,  "Sign-in schedule shutdown", true);
            _pTitle  = NewCheck(gs, 72,  "Window-title blocking", true);
            _pApps   = NewCheck(gs, 97,  "App blocking", true);
            _pSelf   = NewCheck(gs, 122, "Self-set commitments (downloads, forfeits, blocks, blocksets)", false);

            Label lf = new Label(); lf.Text = "Pause for:"; lf.SetBounds(10, 236, 70, 20); pg.Controls.Add(lf);
            _pauseAmount = NewAmount(1); _pauseAmount.SetBounds(84, 233, 74, 24); pg.Controls.Add(_pauseAmount);
            _pauseUnit = NewUnit(); _pauseUnit.SetBounds(166, 233, 90, 24); pg.Controls.Add(_pauseUnit);
            _pauseButton = new Button();
            _pauseButton.Text = "Pause... (admin password)";
            _pauseButton.SetBounds(264, 231, 200, 28);
            _pauseButton.Click += OnPause;
            pg.Controls.Add(_pauseButton);

            // While a pause runs: make it end sooner, or end it now. No password: both only tighten.
            Label le = new Label(); le.Text = "End it in:"; le.SetBounds(10, 276, 70, 20); pg.Controls.Add(le);
            _shortenAmount = NewAmount(30); _shortenAmount.SetBounds(84, 273, 74, 24); pg.Controls.Add(_shortenAmount);
            _shortenUnit = NewUnit(); _shortenUnit.SelectedIndex = 0; _shortenUnit.SetBounds(166, 273, 90, 24); pg.Controls.Add(_shortenUnit);
            _shortenButton = new Button();
            _shortenButton.Text = "Shorten...";
            _shortenButton.SetBounds(264, 271, 86, 28);
            _shortenButton.Click += OnShortenPause;
            pg.Controls.Add(_shortenButton);
            _endPauseButton = new Button();
            _endPauseButton.Text = "End pause now";
            _endPauseButton.SetBounds(356, 271, 108, 28);
            _endPauseButton.Click += OnEndPause;
            pg.Controls.Add(_endPauseButton);

            Label note = new Label();
            note.Text = "Starting a pause needs the administrator password; Windows will ask for it. "
                + "Any account can shorten a pause or end it now, without a password. A pause can't be made longer; "
                + "that takes a new one.\n\nWhen a pause ends, everything paused comes back at once: "
                + "Edge closes, and a blocked account outside its hours is shut down.";
            note.SetBounds(8, 308, 456, 96);
            pg.Controls.Add(note);
        }

        void BuildRulesTab(TabPage pg)
        {
            _rules = new TextBox();
            _rules.Multiline = true;
            _rules.ReadOnly = true;
            _rules.ScrollBars = ScrollBars.Vertical;
            _rules.WordWrap = true;
            _rules.Font = new Font("Consolas", 8.5F);
            _rules.SetBounds(6, 6, 462, 400);
            pg.Controls.Add(_rules);
        }

        internal static NumericUpDown NewAmount(int v)
        {
            NumericUpDown n = new NumericUpDown();
            n.Minimum = 1; n.Maximum = 999999; n.Value = v;
            return n;
        }
        internal static ComboBox NewUnit()
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.Items.AddRange(new object[] { "minutes", "hours", "days" });
            c.SelectedIndex = 1;
            return c;
        }
        static CheckBox NewCheck(Control parent, int y, string text, bool on)
        {
            CheckBox c = new CheckBox();
            c.Text = text; c.Checked = on;
            c.SetBounds(12, y, 430, 22);
            parent.Controls.Add(c);
            return c;
        }
        internal static long Minutes(NumericUpDown n, ComboBox unit)
        {
            string u = (string)unit.SelectedItem;
            return (long)n.Value * (u == "days" ? 1440 : u == "hours" ? 60 : 1);
        }

        // ============================== policy ===============================
        void LoadPolicy()
        {
            _policyError = null;
            _policy = LoadPolicyFile(out _policyError);
        }
        static UiPolicy LoadPolicyFile(out string error)
        {
            error = null;
            try { return new JavaScriptSerializer().Deserialize<UiPolicy>(File.ReadAllText(PolicyPath)); }
            catch (Exception ex) { error = ex.Message; return null; }
        }

        bool ForfeitEnabled()   { return _policy == null || _policy.EnableSaturdayForfeit; }   // unknown policy: let the service decide
        bool DownloadEnabled()
        {
            if (_policy == null) return true;
            UiDownloadRestrict d = _policy.DownloadRestrict;
            if (d == null || !d.Enabled || d.Users == null) return false;
            foreach (string u in d.Users) if (string.Equals(u, _me, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        bool LevelAllowed(int lv)
        {
            if (_policy == null || _policy.DownloadRestrict == null) return true;
            int[] a = _policy.DownloadRestrict.AllowedLevels;
            if (a == null || a.Length == 0) return true;
            foreach (int x in a) if (x == lv) return true;
            return false;
        }
        int MaxMinutes()
        {
            if (_policy == null || _policy.DownloadRestrict == null || _policy.DownloadRestrict.MaxMinutes <= 0) return DefaultMaxMinutes;
            return _policy.DownloadRestrict.MaxMinutes;
        }
        static bool PauseEnabled(UiPolicy p) { return p != null && p.Pause != null && p.Pause.Enabled; }
        static int PauseMax(UiPolicy p)
        {
            return (p != null && p.Pause != null && p.Pause.MaxMinutes > 0) ? p.Pause.MaxMinutes : DefaultPauseMaxMinutes;
        }

        // ============================== status ===============================
        void RefreshAll()
        {
            RefreshForfeit();
            RefreshDownload();
            RefreshTempBlock();
            RefreshPause();
            if (_tabs.SelectedTab == _rulesPage) RefreshRules();
            RefreshBlocksets();
            if (_policyError != null && _result.Text.Length == 0)
                _result.Text = "Couldn't read the rules file, so all options are shown; the service still checks every request.";
        }

        void RefreshForfeit()
        {
            DateTime next = NextForfeitableSaturday(DateTime.Now);
            List<string> forfeited = ForfeitedDates();
            string who = (_policy != null && _policy.BlockedUsers != null && _policy.BlockedUsers.Length > 0)
                ? string.Join(", ", _policy.BlockedUsers) : "the scheduled account";
            if (!ForfeitEnabled())
            {
                _forfeitStatus.Text = "Saturday forfeit is turned off in the rules.";
                _forfeitButton.Text = "Forfeit unavailable";
                _forfeitButton.Enabled = false;
                return;
            }
            string nextKey = next.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            bool already = forfeited.Contains(nextKey);
            _forfeitStatus.Text = "Applies to the sign-in schedule of " + who + ". The daily slots stay open.\n"
                + "Already forfeited: " + (forfeited.Count == 0 ? "none" : string.Join(", ", forfeited.ToArray()));
            _forfeitButton.Text = already ? "Saturday " + LongDate(next) + " already forfeited"
                                          : "Forfeit Saturday " + LongDate(next) + "...";
            _forfeitButton.Enabled = !already && !Busy();
        }

        void RefreshDownload()
        {
            object keep = _level.SelectedItem;
            _level.Items.Clear();
            foreach (int lv in LevelOrder) if (LevelAllowed(lv)) _level.Items.Add(new LevelItem(lv));
            if (keep != null) foreach (object o in _level.Items) if (o.ToString() == keep.ToString()) _level.SelectedItem = o;
            if (_level.SelectedIndex < 0 && _level.Items.Count > 0) _level.SelectedIndex = 0;

            bool on = DownloadEnabled();
            _level.Enabled = _amount.Enabled = _unit.Enabled = _dlDelay.Enabled = _dlDelayUnit.Enabled = on;
            _dlButton.Enabled = on && _level.Items.Count > 0 && !Busy();
            if (!on)
            {
                _dlStatus.Text = "Download restriction isn't available to " + _me + " (turned off or account not listed in the rules).";
                return;
            }
            string active = DescribeLevels(ActiveLevels(_mySid));
            List<ScheduledLevel> sched = ScheduledLevels(_mySid);
            PauseState dps = ReadPause(_policy);
            if ((dps.Scope & PauseSelf) != 0)
                active += " [PAUSED by an administrator until " + dps.Until.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + "]";
            _dlStatus.Text = "In force now: " + active
                + (sched.Count > 0 ? "\nScheduled: " + DescribeScheduled(sched) : "")
                + "\nLongest: " + DescribeMinutes(MaxMinutes()) + "; latest start: in " + DescribeMinutes(DlMaxDelay(_policy))
                + ". Requests can't be cancelled, even before they start.";
        }

        void RefreshPause()
        {
            PauseState ps = ReadPause(_policy);
            bool enabled = PauseEnabled(_policy) || _policy == null;
            if (!enabled)
                _pauseStatus.Text = "Pausing is turned off in the rules (Pause.Enabled is false or missing).";
            else if (ps.Scope != 0)
                _pauseStatus.Text = "PAUSED until " + ps.Until.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + ": "
                    + ScopeText(ps.Scope) + ".\nSet by " + SetByText(ps)
                    + (string.IsNullOrEmpty(ps.From) ? "" : " (from " + ps.From + ")") + ".";
            else
                _pauseStatus.Text = "Not paused. Longest pause: " + DescribeMinutes(PauseMax(_policy)) + ".";
            _pauseButton.Enabled = enabled && !Busy();
            _endPauseButton.Enabled = _shortenButton.Enabled = ps.Scope != 0 && !Busy();
            _shortenAmount.Enabled = _shortenUnit.Enabled = ps.Scope != 0;
            _pWeb.Enabled = _pFrozen.Enabled = _pTitle.Enabled = _pApps.Enabled = _pSelf.Enabled = enabled;
            _pauseAmount.Enabled = _pauseUnit.Enabled = enabled;
        }

        void RefreshRules()
        {
            try { _rules.Text = BuildReport(_policy, _policyError, DateTime.Now); }
            catch (Exception ex) { _rules.Text = "Couldn't build the report: " + ex.Message; }
            _rules.SelectionStart = 0; _rules.SelectionLength = 0;
        }

        bool Busy() { return _elevated != null || _unlockProc != null; }

        // ========================= temporary block =========================
        bool TempBlockEnabled() { return _policy == null || (_policy.TempBlock != null && _policy.TempBlock.Enabled); }   // unknown policy: let the service decide
        // Same limits as the service, never above 99999 (5 digits: what the request line can carry).
        static int TempMaxDelay(UiPolicy p)   { return Math.Min(99999, (p != null && p.TempBlock != null && p.TempBlock.MaxDelayMinutes > 0) ? p.TempBlock.MaxDelayMinutes : 1440); }
        static int TempMaxMinutes(UiPolicy p) { return Math.Min(99999, (p != null && p.TempBlock != null && p.TempBlock.MaxMinutes > 0) ? p.TempBlock.MaxMinutes : 10080); }
        static string BlockedNames(UiPolicy p)
        {
            return (p != null && p.BlockedUsers != null && p.BlockedUsers.Length > 0) ? string.Join("/", p.BlockedUsers) : "the scheduled account";
        }

        // The recorded blocks that haven't ended, as local times, earliest first.
        static List<KeyValuePair<DateTime, DateTime>> TempBlocks()
        {
            List<KeyValuePair<DateTime, DateTime>> r = new List<KeyValuePair<DateTime, DateTime>>();
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(TempBlockKey, false))
                    if (k != null)
                    {
                        long now = DateTime.UtcNow.ToFileTimeUtc();
                        foreach (string n in k.GetValueNames())
                        {
                            long start;
                            if (!long.TryParse(n, NumberStyles.None, CultureInfo.InvariantCulture, out start) || start <= 0) continue;
                            long end;
                            try { end = Convert.ToInt64(k.GetValue(n), CultureInfo.InvariantCulture); } catch { continue; }
                            if (end <= now || end <= start) continue;
                            r.Add(new KeyValuePair<DateTime, DateTime>(DateTime.FromFileTimeUtc(start).ToLocalTime(), DateTime.FromFileTimeUtc(end).ToLocalTime()));
                        }
                    }
            }
            catch { }
            r.Sort(delegate(KeyValuePair<DateTime, DateTime> a, KeyValuePair<DateTime, DateTime> b) { return a.Key.CompareTo(b.Key); });
            return r;
        }
        static string DescribeBlocks(List<KeyValuePair<DateTime, DateTime>> blocks, DateTime now)
        {
            if (blocks.Count == 0) return "none";
            List<string> parts = new List<string>();
            foreach (KeyValuePair<DateTime, DateTime> b in blocks)
                parts.Add(b.Key.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + " to " + b.Value.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture)
                          + (b.Key <= now ? " (IN FORCE)" : ""));
            return string.Join("; ", parts.ToArray());
        }

        void RefreshTempBlock()
        {
            string who = BlockedNames(_policy);
            _tbPage.Text = "Block " + who;
            bool on = TempBlockEnabled() && (_policy == null || (_policy.BlockedUsers != null && _policy.BlockedUsers.Length > 0));
            List<KeyValuePair<DateTime, DateTime>> blocks = TempBlocks();
            PauseState ps = ReadPause(_policy);
            _tbStatus.Text = (on ? "" : "Temporary blocks are turned off in the rules.\n")
                + "Blocks of " + who + ": " + DescribeBlocks(blocks, DateTime.Now)
                + ((ps.Scope & (PauseSelf | PauseFrozen)) != 0 && blocks.Count > 0 ? "\n[PAUSED by an administrator until " + ps.Until.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + "]" : "");
            _tbButton.Text = "Block " + who + "...";
            _tbDelay.Enabled = _tbDelayUnit.Enabled = _tbAmount.Enabled = _tbUnit.Enabled = on;
            _tbButton.Enabled = on && !Busy();
            string action = (_policy != null && string.Equals(_policy.FrozenAction, "shutdown", StringComparison.OrdinalIgnoreCase)) ? "the PC shuts down" : "it is signed out";
            _tbNote.Text = "During a block, " + who + " can't use the PC at any hour: if " + who + " is the account signed in at the PC, " + action
                + ", the same as outside the allowed hours.\n\nOnce set, a block can't be cancelled or shortened from any standard account, "
                + "not even before it starts. A new block only adds time.\nLatest start: in " + DescribeMinutes(TempMaxDelay(_policy))
                + ". Longest block: " + DescribeMinutes(TempMaxMinutes(_policy)) + ".";
        }

        void OnTempBlock(object sender, EventArgs e)
        {
            string who = BlockedNames(_policy);
            long delay = Minutes(_tbDelay, _tbDelayUnit), span = Minutes(_tbAmount, _tbUnit);
            if (delay > TempMaxDelay(_policy))
            {
                MessageBox.Show(this, "The latest start is in " + DescribeMinutes(TempMaxDelay(_policy)) + ".", "Too far ahead", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (span > TempMaxMinutes(_policy))
            {
                MessageBox.Show(this, "The longest block is " + DescribeMinutes(TempMaxMinutes(_policy)) + ".", "Too long", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            // Worked out in UTC (right across a daylight-saving change); the service's answer shows the exact times.
            DateTime startUtc = DateTime.UtcNow.AddMinutes(delay);
            DateTime start = startUtc.ToLocalTime(), end = startUtc.AddMinutes(span).ToLocalTime();
            DialogResult r = MessageBox.Show(this,
                "Block " + who + " starting in " + (delay == 0 ? "0 minutes (now)" : DescribeMinutes((int)delay))
                + " for " + DescribeMinutes((int)span) + "?\n(about " + start.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture)
                + " to " + end.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + ")\n\n"
                + "During it, a signed-in " + who + " is acted on at once, whatever the usual allowed hours.\n"
                + "This can't be cancelled or shortened, not even before it starts.",
                "Confirm temporary block", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            DoRequest(TempBlockRequestLine(delay, span));
        }

        // The request line exactly as CTEnforcer parses it ("TEMPBLOCK-30-120": start in 30 min, last 120 min).
        internal static string TempBlockRequestLine(long delayMinutes, long minutes)
        {
            return "TEMPBLOCK-" + delayMinutes.ToString(CultureInfo.InvariantCulture) + "-" + minutes.ToString(CultureInfo.InvariantCulture);
        }

        // ============================== blocksets ==============================
        // The list shows every blockset (all accounts see all of them). New/Edit open BlocksetEditor; Delete and
        // Edit go to the service, which re-checks everything (tighten-only while locked). Unlock relaunches this
        // program elevated (--blockset-unlock <id> <revision>); that copy shows what will be unlocked and sends the request.
        Label _bsIntro;
        ListView _bsList;
        TextBox _bsDetail;
        Button _bsNew, _bsEdit, _bsDelete, _bsUnlock;
        List<Blockset> _bsAll = new List<Blockset>();
        string _bsReadError;
        Process _unlockProc;
        Timer _unlockWatch;
        string _unlockId;

        void BuildBlocksetsTab(TabPage pg)
        {
            _bsIntro = new Label();
            _bsIntro.SetBounds(8, 6, 456, 34);
            pg.Controls.Add(_bsIntro);
            _bsList = new ListView();
            _bsList.View = View.Details; _bsList.FullRowSelect = true; _bsList.MultiSelect = false; _bsList.HideSelection = false;
            _bsList.SetBounds(8, 42, 456, 190);
            _bsList.Columns.Add("Now", 38); _bsList.Columns.Add("Name", 118); _bsList.Columns.Add("For", 82);
            _bsList.Columns.Add("When", 108); _bsList.Columns.Add("Locked until", 106);
            _bsList.SelectedIndexChanged += delegate { RefreshBsButtons(); };
            _bsList.DoubleClick += OnBsEdit;
            pg.Controls.Add(_bsList);
            _bsDetail = new TextBox();
            _bsDetail.Multiline = true; _bsDetail.ReadOnly = true; _bsDetail.ScrollBars = ScrollBars.Vertical; _bsDetail.WordWrap = true;
            _bsDetail.SetBounds(8, 238, 456, 124);
            pg.Controls.Add(_bsDetail);
            _bsNew = new Button(); _bsNew.Text = "New..."; _bsNew.SetBounds(8, 370, 96, 28); _bsNew.Click += OnBsNew; pg.Controls.Add(_bsNew);
            _bsEdit = new Button(); _bsEdit.Text = "Edit..."; _bsEdit.SetBounds(110, 370, 96, 28); _bsEdit.Click += OnBsEdit; pg.Controls.Add(_bsEdit);
            _bsDelete = new Button(); _bsDelete.Text = "Delete"; _bsDelete.SetBounds(212, 370, 96, 28); _bsDelete.Click += OnBsDelete; pg.Controls.Add(_bsDelete);
            _bsUnlock = new Button(); _bsUnlock.Text = "Unlock (admin)..."; _bsUnlock.SetBounds(314, 370, 150, 28); _bsUnlock.Click += OnBsUnlock; pg.Controls.Add(_bsUnlock);
            _unlockWatch = new Timer();
            _unlockWatch.Interval = 500;
            _unlockWatch.Tick += OnUnlockWatchTick;
        }

        bool BlocksetsEnabled() { return _policy == null || (_policy.Blocksets != null && _policy.Blocksets.Enabled); }   // unknown policy: let the service decide
        string[] BlocksetAccounts()
        {
            if (_policy == null || _policy.Blocksets == null || _policy.Blocksets.Users == null) return new string[0];
            List<string> r = new List<string>();
            foreach (string u in _policy.Blocksets.Users) if (!string.IsNullOrEmpty(u) && !r.Contains(u)) r.Add(u);
            return r.ToArray();
        }
        static long UtcNowFt() { return DateTime.UtcNow.ToFileTimeUtc(); }
        static string LocalText(long ft)
        {
            try { return DateTime.FromFileTimeUtc(ft).ToLocalTime().ToString("ddd d MMM yyyy HH:mm", CultureInfo.CurrentCulture); } catch { return "?"; }
        }

        static List<Blockset> ReadBlocksets(out string error)
        {
            error = null;
            try { return BlocksetLogic.ReadAll(); }
            catch (Exception ex) { error = ex.Message; return new List<Blockset>(); }
        }

        Blockset SelectedBs()
        {
            if (_bsList.SelectedItems.Count == 0) return null;
            return _bsList.SelectedItems[0].Tag as Blockset;
        }

        // Parts of a blockset an admin pause has switched off right now (programs / titles / websites).
        static string PausedParts(int scope)
        {
            List<string> p = new List<string>();
            if ((scope & (PauseApps | PauseSelf)) != 0) p.Add("programs");
            if ((scope & (PauseTitle | PauseSelf)) != 0) p.Add("titles");
            if ((scope & (PauseWeb | PauseSelf)) != 0) p.Add("websites");
            return string.Join(", ", p.ToArray());
        }

        static string WhenShort(Blockset b)
        {
            if (b.Kind == "once") return "once " + (b.StartUtc > 0 ? DateTime.FromFileTimeUtc(b.StartUtc).ToLocalTime().ToString("d MMM HH:mm", CultureInfo.CurrentCulture) : "?");
            ulong[] days;
            if (!BlocksetLogic.TryParseWeek(b.Week, out days)) return "weekly (?)";
            int slots = 0;
            foreach (ulong d in days) for (int i = 0; i < BlocksetLogic.Slots; i++) if (((d >> i) & 1UL) != 0) slots++;
            return "weekly, " + (slots / 2.0).ToString("0.#", CultureInfo.CurrentCulture) + " h/wk";
        }

        static string DescribeBlocksetLong(Blockset b, int pauseScope, long nowFt)
        {
            StringBuilder sb = new StringBuilder();
            bool on = BlocksetLogic.ActiveAt(b, DateTime.Now, nowFt);
            sb.Append("\"" + b.Name + "\" for " + string.Join(", ", b.Users ?? new string[0]) + ". ");
            if (on) sb.Append("IN FORCE NOW" + (PausedParts(pauseScope).Length > 0 ? " [PAUSED by an administrator: " + PausedParts(pauseScope) + "]" : "") + ".");
            else sb.Append(b.Kind == "once" && b.EndUtc <= nowFt ? "Ended." : "Not in force right now.");
            sb.Append("\r\nWhen: " + (b.Kind == "once" ? "once, " + LocalText(b.StartUtc) + " to " + LocalText(b.EndUtc) : "every week, " + BlocksetLogic.DescribeWeek(b.Week)));
            sb.Append("\r\nLock: " + (BlocksetLogic.IsLocked(b, nowFt) ? "locked until " + LocalText(b.LockUntilUtc) + " (it can only be made stricter; delete or loosen it after that, or with the admin password)" : "not locked (any account can change or delete it)"));
            sb.Append("\r\nPrograms: " + ListText(b.Apps));
            sb.Append("\r\nWindow titles: " + ListText(b.Titles));
            sb.Append("\r\nWebsites: " + ListText(b.Sites));
            sb.Append("\r\nId " + b.Id + ", revision " + b.Rev + ". Made by " + (b.CreatedBy ?? "?") + " on " + LocalText(b.CreatedUtc));
            if (b.Rev > 1) sb.Append("; last changed by " + (b.ChangedBy ?? "?") + " on " + LocalText(b.ChangedUtc));
            sb.Append(".");
            return sb.ToString();
        }
        // "23 Dec 20:57" (or "23 Dec 2027" when it is far off); the full date is in the details below the list.
        static string LockShort(Blockset b, long nowFt)
        {
            if (!BlocksetLogic.IsLocked(b, nowFt)) return "not locked";
            DateTime t = DateTime.FromFileTimeUtc(b.LockUntilUtc).ToLocalTime();
            return t.ToString((t - DateTime.Now).TotalDays > 300 ? "d MMM yyyy" : "d MMM HH:mm", CultureInfo.CurrentCulture);
        }
        // Each item in quotes, so one item that contains ", " can't pass for two.
        static string ListText(string[] a)
        {
            if (a == null || a.Length == 0) return "-";
            List<string> q = new List<string>();
            foreach (string x in a) q.Add("\"" + x + "\"");
            return string.Join(", ", q.ToArray());
        }
        static int Count(string[] a) { return a == null ? 0 : a.Length; }
        static string Trunc(string s, int n) { return (s == null || s.Length <= n) ? s : s.Substring(0, n) + "..."; }

        void RefreshBlocksets()
        {
            Blockset keep = SelectedBs();
            string keepId = (keep == null) ? null : keep.Id;
            _bsAll = ReadBlocksets(out _bsReadError);
            bool on = BlocksetsEnabled();
            string[] acc = BlocksetAccounts();
            _bsIntro.Text = !on ? "Blocksets are turned off in the rules. Recorded ones are listed but not enforced."
                : "Block programs, window titles and websites for " + (acc.Length == 0 ? "the listed accounts" : string.Join(" and/or ", acc))
                  + ". Any account can add one. While locked, it can only be made stricter.";
            PauseState ps = ReadPause(_policy);
            long now = UtcNowFt();
            _bsList.BeginUpdate();
            _bsList.Items.Clear();
            foreach (Blockset b in _bsAll)
            {
                bool act = on && BlocksetLogic.ActiveAt(b, DateTime.Now, now);
                ListViewItem it = new ListViewItem(act ? (PausedParts(ps.Scope).Length > 0 ? "ON*" : "ON") : "");
                it.SubItems.Add(b.Name);
                it.SubItems.Add(string.Join(", ", b.Users ?? new string[0]));
                it.SubItems.Add(WhenShort(b));
                it.SubItems.Add(LockShort(b, now));
                it.Tag = b;
                _bsList.Items.Add(it);
                if (b.Id == keepId) it.Selected = true;
            }
            _bsList.EndUpdate();
            RefreshBsButtons();
        }

        void RefreshBsButtons()
        {
            Blockset b = SelectedBs();
            bool on = BlocksetsEnabled();
            long now = UtcNowFt();
            bool locked = b != null && BlocksetLogic.IsLocked(b, now);
            _bsNew.Enabled = on && !Busy();
            _bsEdit.Enabled = on && b != null && !Busy();
            _bsEdit.Text = locked ? "Make stricter..." : "Edit...";
            _bsDelete.Enabled = on && b != null && !locked && !Busy();
            _bsUnlock.Enabled = locked && !Busy();
            if (b != null) _bsDetail.Text = DescribeBlocksetLong(b, ReadPause(_policy).Scope, now);
            else if (_bsReadError != null) _bsDetail.Text = "Couldn't read the blocksets: " + _bsReadError;
            else _bsDetail.Text = (_bsAll.Count == 0 ? "No blocksets yet. Press New... to make one." : "Select a blockset to see everything it blocks.")
                + "\r\n\r\nPrograms and windows that run as administrator or as part of Windows are never blocked."
                + " \"ON*\" means an administrator has paused part of it.";
        }

        int BsMaxLockDays() { return Math.Min(3650, (_policy != null && _policy.Blocksets != null && _policy.Blocksets.MaxLockDays > 0) ? _policy.Blocksets.MaxLockDays : 365); }
        int BsMaxOnceDelay() { return Math.Min(99999, (_policy != null && _policy.Blocksets != null && _policy.Blocksets.MaxOnceDelayMinutes > 0) ? _policy.Blocksets.MaxOnceDelayMinutes : 1440); }
        int BsMaxOnceMinutes() { return Math.Min(99999, (_policy != null && _policy.Blocksets != null && _policy.Blocksets.MaxOnceMinutes > 0) ? _policy.Blocksets.MaxOnceMinutes : 10080); }

        void OpenEditor(Blockset existing)
        {
            string[] acc = BlocksetAccounts();
            if (acc.Length == 0)
            {
                MessageBox.Show(this, "No accounts are listed for blocksets in the rules (Blocksets.Users), so there is nobody to block.",
                                "Blocksets", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            using (BlocksetEditor ed = new BlocksetEditor(existing, acc, _me, BsMaxLockDays(), BsMaxOnceDelay(), BsMaxOnceMinutes()))
            {
                if (ed.ShowDialog(this) == DialogResult.OK) _result.Text = ed.Reply;
            }
            LoadPolicy();
            RefreshAll();
        }

        void OnBsNew(object sender, EventArgs e) { OpenEditor(null); }

        void OnBsEdit(object sender, EventArgs e)
        {
            Blockset b = SelectedBs();
            if (b == null || !_bsEdit.Enabled) return;
            OpenEditor(BlocksetLogic.FromJson(BlocksetLogic.ToJson(b)));   // a copy
        }

        void OnBsDelete(object sender, EventArgs e)
        {
            Blockset b = SelectedBs();
            if (b == null) return;
            DialogResult r = MessageBox.Show(this, "Delete the blockset \"" + b.Name + "\"?\n\nEverything it blocks is unblocked at once.",
                "Delete blockset", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            DoRequest("BLOCKSET-DELETE " + b.Id + " " + b.Rev.ToString(CultureInfo.InvariantCulture));
        }

        void OnBsUnlock(object sender, EventArgs e)
        {
            Blockset b = SelectedBs();
            if (b == null) return;
            DialogResult r = MessageBox.Show(this,
                "Unlock the blockset \"" + b.Name + "\" now? It is locked until " + LocalText(b.LockUntilUtc) + ".\n\n"
                + "Windows will ask for the administrator password. Administrator: before typing it, click \"Show more details\" and check "
                + "that Program location is " + Application.ExecutablePath + " and that the command line reads --blockset-unlock " + b.Id + " " + b.Rev + ".\n\n"
                + "After unlocking, any account can change or delete it.",
                "Unlock blockset", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath,
                    "--blockset-unlock " + b.Id + " " + b.Rev.ToString(CultureInfo.InvariantCulture));
                psi.UseShellExecute = true;
                psi.Verb = "runas";                                     // Windows asks for an admin's password
                _unlockProc = Process.Start(psi);
            }
            catch (Win32Exception ex)
            {
                _result.Text = (ex.NativeErrorCode == 1223) ? "Unlock cancelled (no administrator password given)." : "Couldn't start the admin step: " + ex.Message;
                return;
            }
            catch (Exception ex) { _result.Text = "Couldn't start the admin step: " + ex.Message; return; }
            if (_unlockProc == null) { _result.Text = "Couldn't start the admin step."; return; }
            _unlockId = b.Id;
            _result.Text = "Waiting for the administrator step...";
            RefreshAll();
            _unlockWatch.Start();
        }

        void OnUnlockWatchTick(object sender, EventArgs e)
        {
            bool running;
            try { running = _unlockProc != null && !_unlockProc.HasExited; } catch { running = false; }
            if (running) return;
            try { _unlockProc.Dispose(); } catch { }
            _unlockProc = null;
            _unlockWatch.Stop();
            string err;
            Blockset now = null;
            foreach (Blockset b in ReadBlocksets(out err)) if (b.Id == _unlockId) now = b;
            _result.Text = (now != null && !BlocksetLogic.IsLocked(now, UtcNowFt())) ? "Unlocked \"" + now.Name + "\". Any account can now change or delete it."
                                                                                    : "The blockset wasn't unlocked (see the message from the admin step).";
            LoadPolicy();
            RefreshAll();
        }

        // The elevated copy ("--blockset-unlock <id> <revision>"): show the administrator what will be unlocked (read from the
        // admin-only ledger, not from the argument), then ask the service. The service checks for itself that this
        // process runs elevated as an administrator.
        internal static int UnlockBlocksetElevated(string[] a)
        {
            const string title = "CTEnforcer blockset";
            try
            {
                int rev;
                if (a.Length < 3 || !System.Text.RegularExpressions.Regex.IsMatch(a[1] ?? "", @"^B[0-9]{1,19}\z")
                    || !System.Text.RegularExpressions.Regex.IsMatch(a[2] ?? "", @"^[0-9]{1,9}\z") || !int.TryParse(a[2], NumberStyles.None, CultureInfo.InvariantCulture, out rev))
                { MessageBox.Show("Bad arguments.", title, MessageBoxButtons.OK, MessageBoxIcon.Warning); return 2; }
                string err;
                Blockset b = null;
                foreach (Blockset x in ReadBlocksets(out err)) if (x.Id == a[1]) b = x;
                if (b == null) { MessageBox.Show("That blockset no longer exists.", title, MessageBoxButtons.OK, MessageBoxIcon.Information); return 3; }
                if (!BlocksetLogic.UnlockRevisionOk(b, rev)) { MessageBox.Show("\"" + b.Name + "\" was changed after the unlock was asked for. Ask again from the Blocksets tab.", title, MessageBoxButtons.OK, MessageBoxIcon.Information); return 3; }
                if (!BlocksetLogic.IsLocked(b, UtcNowFt())) { MessageBox.Show("\"" + b.Name + "\" isn't locked.", title, MessageBoxButtons.OK, MessageBoxIcon.Information); return 0; }
                string from = SessionUserName() ?? "?";
                // Everything shown comes from the admin-only ledger (validated by the service: no control or invisible
                // characters, unique names), and the Id and revision match the command line Windows showed.
                DialogResult ok = MessageBox.Show(
                    "Administrator approval\n\nUnlock this blockset now?\n\n"
                    + "Name: \"" + b.Name + "\"   (Id " + b.Id + ", revision " + b.Rev + ")\n"
                    + "For: " + string.Join(", ", b.Users ?? new string[0]) + "\n"
                    + "Made by " + (b.CreatedBy ?? "?") + "; locked until " + LocalText(b.LockUntilUtc) + "\n"
                    + "When: " + (b.Kind == "once" ? "once, " + LocalText(b.StartUtc) + " to " + LocalText(b.EndUtc) : "weekly, " + Trunc(BlocksetLogic.DescribeWeek(b.Week), 160)) + "\n"
                    + "Programs (" + Count(b.Apps) + "): " + Trunc(ListText(b.Apps), 160) + "\n"
                    + "Window titles (" + Count(b.Titles) + "): " + Trunc(ListText(b.Titles), 160) + "\n"
                    + "Websites (" + Count(b.Sites) + "): " + Trunc(ListText(b.Sites), 160) + "\n\n"
                    + "Requested in the session of " + from + ".\n"
                    + (b.Rev == rev ? "" : "It was asked for at revision " + rev.ToString(CultureInfo.InvariantCulture) + "; since then it has only been made stricter.\n")
                    + "After unlocking, any account can change or delete it.",
                    title, MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (ok != DialogResult.Yes) return 4;
                string reply;
                bool done = SendRequest("BLOCKSET-UNLOCK " + b.Id + " " + b.Rev.ToString(CultureInfo.InvariantCulture), out reply);
                if (reply.StartsWith("OK ", StringComparison.Ordinal) || reply.StartsWith("NO ", StringComparison.Ordinal)) reply = reply.Substring(3);
                MessageBox.Show(reply, title, MessageBoxButtons.OK, done ? MessageBoxIcon.Information : MessageBoxIcon.Warning);
                return done ? 0 : 1;
            }
            catch (Exception ex) { MessageBox.Show("Couldn't unlock: " + ex.Message, title, MessageBoxButtons.OK, MessageBoxIcon.Warning); return 1; }
        }

        // "All rules" section.
        static void AppendBlocksetReport(StringBuilder sb, UiPolicy p, PauseState ps, DateTime now)
        {
            sb.Append("\r\n== BLOCKSETS (programs, titles, websites; any account can add; locked ones only get stricter) ==\r\n");
            bool on = p.Blocksets != null && p.Blocksets.Enabled;
            string err;
            List<Blockset> all = ReadBlocksets(out err);
            if (!on) sb.Append("  Feature off" + (all.Count > 0 ? " (" + all.Count + " recorded, not enforced)" : "") + ".\r\n");
            else sb.Append("  For: " + (p.Blocksets.Users == null || p.Blocksets.Users.Length == 0 ? "nobody listed" : string.Join(", ", p.Blocksets.Users))
                           + ". Elevated programs and Windows' own programs are never blocked.\r\n");
            if (err != null) sb.Append("  Couldn't read the blocksets: " + err + "\r\n");
            else if (all.Count == 0) sb.Append("  none\r\n");
            long nowFt = now.ToUniversalTime().ToFileTimeUtc();
            foreach (Blockset b in all)
            {
                bool act = on && BlocksetLogic.ActiveAt(b, now, nowFt);
                string paused = act ? PausedParts(ps.Scope) : "";
                sb.Append("\r\n  \"" + b.Name + "\" for " + string.Join(", ", b.Users ?? new string[0]) + ": "
                          + (act ? "IN FORCE NOW" + (paused.Length > 0 ? "  [PAUSED: " + paused + "]" : "") : (b.Kind == "once" && b.EndUtc <= nowFt ? "ended" : "not in force now")) + "\r\n");
                sb.Append("    When: " + (b.Kind == "once" ? "once, " + LocalText(b.StartUtc) + " to " + LocalText(b.EndUtc) : "weekly, " + BlocksetLogic.DescribeWeek(b.Week)) + "\r\n");
                sb.Append("    Lock: " + (BlocksetLogic.IsLocked(b, nowFt) ? "until " + LocalText(b.LockUntilUtc) : "not locked") + "\r\n");
                sb.Append("    Programs: " + ListText(b.Apps) + "\r\n    Titles: " + ListText(b.Titles) + "\r\n    Websites: " + ListText(b.Sites) + "\r\n");
            }
        }

        // ============================== actions ==============================
        void OnForfeit(object sender, EventArgs e)
        {
            DateTime next = NextForfeitableSaturday(DateTime.Now);
            DialogResult r = MessageBox.Show(this,
                "Give up the extra time on Saturday " + LongDate(next) + "?\n\nOnly the daily slots stay open that day. This can't be undone.",
                "Confirm forfeit", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            DoRequest("FORFEIT");
        }

        void OnDownload(object sender, EventArgs e)
        {
            LevelItem li = _level.SelectedItem as LevelItem;
            if (li == null) return;
            long n = (long)_amount.Value;
            string unit = (string)_unit.SelectedItem;
            long minutes = Minutes(_amount, _unit);
            long delay = Minutes(_dlDelay, _dlDelayUnit);
            if (minutes > MaxMinutes())
            {
                MessageBox.Show(this, "The longest single request is " + DescribeMinutes(MaxMinutes()) + ".", "Too long",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            if (delay > DlMaxDelay(_policy))
            {
                MessageBox.Show(this, "The latest start is in " + DescribeMinutes(DlMaxDelay(_policy)) + ".", "Too far ahead",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            string span = n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? unit.TrimEnd('s') : unit);
            string what = "Block " + LevelItem.Describe(li.Level).ToLowerInvariant() + " in Edge";
            string text;
            if (delay == 0)
                text = what + " for " + span + "?\n\nEdge will close now. This can't be shortened or cancelled.";
            else
            {
                DateTime startUtc = DateTime.UtcNow.AddMinutes(delay);   // UTC: right across a daylight-saving change
                text = what + " starting in " + DescribeMinutes((int)delay) + " for " + span + "?\n(about "
                     + startUtc.ToLocalTime().ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + " to "
                     + startUtc.AddMinutes(minutes).ToLocalTime().ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + ")\n\n"
                     + "Edge will close when it starts. This can't be cancelled or shortened, not even before it starts.";
            }
            DialogResult r = MessageBox.Show(this, text,
                "Confirm download restriction", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            DoRequest(DownloadRequestLine(li.Level, n, unit) + (delay > 0 ? "-IN-" + delay.ToString(CultureInfo.InvariantCulture) : ""));
        }

        void OnPause(object sender, EventArgs e)
        {
            int scope = (_pWeb.Checked ? PauseWeb : 0) | (_pFrozen.Checked ? PauseFrozen : 0) | (_pTitle.Checked ? PauseTitle : 0)
                      | (_pApps.Checked ? PauseApps : 0) | (_pSelf.Checked ? PauseSelf : 0);
            if (scope == 0) { _result.Text = "Tick at least one thing to pause."; return; }
            long minutes = Minutes(_pauseAmount, _pauseUnit);
            if (minutes > PauseMax(_policy))
            {
                MessageBox.Show(this, "The longest pause is " + DescribeMinutes(PauseMax(_policy)) + ".", "Too long",
                                MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DialogResult r = MessageBox.Show(this,
                "Pause " + ScopeText(scope) + " for " + DescribeMinutes((int)minutes) + "?\n\n"
                + "Windows will ask for the administrator password. Administrator: before typing it, click "
                + "\"Show more details\" and check that Program location is " + Application.ExecutablePath
                + " and that the command line reads --set-pause " + minutes.ToString(CultureInfo.InvariantCulture) + "min "
                + ScopeArg(scope) + ".\n\nAny account can end the pause early or shorten it. When it ends, everything comes back at once.",
                "Confirm pause", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            try
            {
                // Readable in the UAC prompt's details: "--set-pause 60min web,signin,titles,apps UserA".
                _pauseBefore = RawPauseState();
                ProcessStartInfo psi = new ProcessStartInfo(Application.ExecutablePath,
                    "--set-pause " + minutes.ToString(CultureInfo.InvariantCulture) + "min " + ScopeArg(scope)
                    + " " + SafeAccountText(_me, false));
                psi.UseShellExecute = true;
                psi.Verb = "runas";                                     // Windows asks for an admin's password
                _elevated = Process.Start(psi);
            }
            catch (Win32Exception ex)
            {
                _result.Text = (ex.NativeErrorCode == 1223) ? "Pause cancelled (no administrator password given)."
                                                            : "Couldn't start the admin step: " + ex.Message;
                return;
            }
            catch (Exception ex) { _result.Text = "Couldn't start the admin step: " + ex.Message; return; }
            if (_elevated == null) { _result.Text = "Couldn't start the admin step."; return; }
            _watchStart = DateTime.UtcNow;
            _result.Text = "Waiting for the administrator step...";
            RefreshAll();
            _watch.Start();
        }

        void OnEndPause(object sender, EventArgs e)
        {
            DialogResult r = MessageBox.Show(this, "End the pause now? Everything paused comes back at once.",
                "End pause", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            DoRequest("ENDPAUSE");
        }

        // Make the running pause end sooner. The service only accepts an earlier end; the check here is just to say so
        // before asking.
        void OnShortenPause(object sender, EventArgs e)
        {
            PauseState ps = ReadPause(_policy);
            if (ps.Scope == 0) { _result.Text = "Nothing is paused right now."; RefreshAll(); return; }
            long minutes = Minutes(_shortenAmount, _shortenUnit);
            DateTime endUtc = (minutes > 99999) ? DateTime.MaxValue : DateTime.UtcNow.AddMinutes(minutes);
            if (endUtc >= ps.Until.ToUniversalTime())
            {
                MessageBox.Show(this, "The pause already ends sooner than that, at " + ps.Until.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture)
                    + ". It can be shortened, not lengthened.", "Not shorter", MessageBoxButtons.OK, MessageBoxIcon.Information);
                return;
            }
            DialogResult r = MessageBox.Show(this,
                "End the pause in " + DescribeMinutes((int)minutes) + " (about " + endUtc.ToLocalTime().ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture)
                + ") instead of at " + ps.Until.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + "?\n\n"
                + "It can't be made longer again without the administrator password.",
                "Shorten pause", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2);
            if (r != DialogResult.Yes) return;
            DoRequest(ShortenPauseRequestLine(minutes));
        }
        // The request line exactly as CTEnforcer parses it ("SHORTENPAUSE-30": end the pause in 30 minutes).
        internal static string ShortenPauseRequestLine(long minutes) { return "SHORTENPAUSE-" + minutes.ToString(CultureInfo.InvariantCulture); }

        // The request line for a download restriction, exactly as CTEnforcer parses it ("DOWNLOADS-3-2h").
        internal static string DownloadRequestLine(int level, long n, string unit)
        {
            string suffix = unit == "days" ? "d" : unit == "hours" ? "h" : "m";
            return "DOWNLOADS-" + level.ToString(CultureInfo.InvariantCulture) + "-" + n.ToString(CultureInfo.InvariantCulture) + suffix;
        }

        // Send one request and show CTEnforcer's answer. The answer comes back at once (or an error within
        // a few seconds if the service isn't running), so this simply waits with a busy cursor.
        void DoRequest(string line)
        {
            string reply;
            Cursor = Cursors.WaitCursor;
            try { SendRequest(line, out reply); }
            finally { Cursor = Cursors.Default; }
            if (reply.StartsWith("OK ", StringComparison.Ordinal) || reply.StartsWith("NO ", StringComparison.Ordinal)) reply = reply.Substring(3);
            _result.Text = reply;
            LoadPolicy();
            RefreshAll();
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        static extern bool WaitNamedPipeW(string name, uint timeoutMs);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        static extern IntPtr OpenSCManagerW(string machine, string database, uint access);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        static extern IntPtr OpenServiceW(IntPtr scm, string name, uint access);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool QueryServiceStatusEx(IntPtr service, int infoLevel, byte[] buffer, int size, out int needed);
        [System.Runtime.InteropServices.DllImport("advapi32.dll", SetLastError = true)]
        static extern bool CloseServiceHandle(IntPtr handle);
        const uint SC_MANAGER_CONNECT = 0x1, SERVICE_QUERY_STATUS = 0x4;
        const int SC_STATUS_PROCESS_INFO = 0;
        const string ServiceName = "CTEnforcer";

        // The process ID the Service Control Manager reports for the CTEnforcer service (0 = not running or
        // unknown). By default every locally signed-in account may query a service's status.
        static uint ServicePid()
        {
            IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
            if (scm == IntPtr.Zero) return 0;
            try
            {
                IntPtr svc = OpenServiceW(scm, ServiceName, SERVICE_QUERY_STATUS);
                if (svc == IntPtr.Zero) return 0;
                try
                {
                    byte[] buf = new byte[36];                       // SERVICE_STATUS_PROCESS: 9 DWORDs; dwProcessId at offset 28
                    int needed;
                    if (!QueryServiceStatusEx(svc, SC_STATUS_PROCESS_INFO, buf, buf.Length, out needed)) return 0;
                    return BitConverter.ToUInt32(buf, 28);
                }
                finally { CloseServiceHandle(svc); }
            }
            finally { CloseServiceHandle(scm); }
        }

        // One request/answer over the service's pipe. The access asked for is read + write DATA only:
        // the pipe doesn't grant users more (in particular not the right to create pipe instances).
        internal static bool SendRequest(string line, out string reply)
        {
            reply = "NO Couldn't reach CTEnforcer.";
            try
            {
                // A missing pipe (service stopped) fails here at once instead of spinning in Connect.
                if (!WaitNamedPipeW(@"\\.\pipe\" + PipeName, 3000))
                {
                    reply = "NO CTEnforcer isn't answering. The service may be stopped.";
                    return false;
                }
                using (NamedPipeClientStream c = new NamedPipeClientStream(".", PipeName,
                           PipeAccessRights.ReadData | PipeAccessRights.WriteData | PipeAccessRights.ReadAttributes,
                           PipeOptions.Asynchronous, TokenImpersonationLevel.Identification, HandleInheritability.None))
                {
                    c.Connect(2000);
                    // Talk only to the CTEnforcer service itself: the pipe's server process must be the one the
                    // Service Control Manager reports for the service (no handle to the service process needed).
                    uint pid, svcPid = ServicePid();
                    if (svcPid == 0 || !GetNamedPipeServerProcessId(c.SafePipeHandle, out pid) || pid != svcPid)
                    {
                        reply = "NO The program answering isn't the CTEnforcer service; nothing was sent.";
                        return false;
                    }
                    byte[] b = Encoding.ASCII.GetBytes(line + "\n");
                    c.Write(b, 0, b.Length);
                    c.Flush();
                    string got = ReadLine(c, 1024, 8000);
                    if (got == null) { reply = "NO CTEnforcer didn't answer in time. The request may still go through; press Refresh in a moment to check."; return false; }
                    reply = got;
                    return got.StartsWith("OK ", StringComparison.Ordinal);
                }
            }
            catch (TimeoutException) { reply = "NO CTEnforcer isn't answering. The service may be stopped."; return false; }
            catch (Exception ex) { reply = "NO Couldn't reach CTEnforcer: " + ex.Message; return false; }
        }

        static string ReadLine(Stream s, int max, int timeoutMs)
        {
            byte[] buf = new byte[max];
            int n = 0;
            Stopwatch sw = Stopwatch.StartNew();
            while (n < buf.Length)
            {
                int left = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (left <= 0) return null;
                IAsyncResult ar = s.BeginRead(buf, n, buf.Length - n, null, null);
                if (!ar.AsyncWaitHandle.WaitOne(left)) return null;
                int got = s.EndRead(ar);
                if (got <= 0) break;
                n += got;
                for (int i = 0; i < n; i++) if (buf[i] == (byte)'\n') return Encoding.UTF8.GetString(buf, 0, i).TrimEnd('\r');
            }
            return null;
        }

        // Watches the elevated admin step that sets a pause.
        void OnWatchTick(object sender, EventArgs e)
        {
            bool running;
            try { running = _elevated != null && !_elevated.HasExited; }
            catch
            {
                // Can't ask Windows about the elevated copy: wait until a pause shows up in the record,
                // or for the approval time plus a margin.
                running = string.Equals(RawPauseState(), _pauseBefore, StringComparison.Ordinal)
                          && (DateTime.UtcNow - _watchStart).TotalSeconds < ApprovalSeconds + 60;
            }
            if (running) return;                                    // the admin may take a while to type
            int code = -1;
            try { code = _elevated.ExitCode; } catch { }
            try { _elevated.Dispose(); } catch { }
            _elevated = null;
            _watch.Stop();
            LoadPolicy();
            PauseState ps = ReadPause(_policy);
            bool changed = !string.Equals(RawPauseState(), _pauseBefore, StringComparison.Ordinal);
            // Judge by what is actually recorded (an elevated child's exit code isn't always readable).
            _result.Text = (ps.Scope != 0 && changed)
                ? "Paused until " + ps.Until.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + ". CTEnforcer applies it within a second or two."
                : (code == 0 ? "The pause was written but isn't in force; check that Pause is enabled in the rules." : "The pause wasn't set (see the message from the admin step).");
            RefreshAll();
        }

        // ============================ elevated copy ============================
        // Runs only when Windows has elevated this program with an administrator's password
        // ("--set-pause <N>min <web,signin,titles,self,apps> [<requesting account>]"). Writes the admin-only key and exits.
        const int ApprovalSeconds = 120;   // the admin must answer within 2 minutes of the approval box opening
        internal static int SetPauseElevated(string[] a)
        {
            try
            {
                if (a.Length < 3) { Tell("Missing arguments."); return 2; }
                int minutes, scope = ScopeFromArg(a[2]);
                string m = a[1] ?? "";
                if (!m.EndsWith("min", StringComparison.Ordinal)
                    || !int.TryParse(m.Substring(0, m.Length - 3), NumberStyles.None, CultureInfo.InvariantCulture, out minutes)
                    || scope == 0) { Tell("Bad arguments."); return 2; }
                string err;
                UiPolicy pol = LoadPolicyFile(out err);
                if (!PauseEnabled(pol)) { Tell("Pausing is turned off in the rules (Pause.Enabled)."); return 3; }
                if (minutes < 1 || minutes > PauseMax(pol)) { Tell("The pause must be 1 to " + PauseMax(pol) + " minutes."); return 2; }
                if (scope <= 0 || (scope & ~PauseAll) != 0) { Tell("Nothing valid was chosen to pause."); return 2; }

                // Who asked: the account signed in to THIS session, as Windows reports it -- not the argument,
                // which whoever started the program can set to any text. Fallback: the argument, cut down to a
                // plain account-name shape (no line breaks, max 20 characters) and marked unverified.
                string from = SessionUserName();
                if (from == null) from = SafeAccountText((a.Length > 3) ? a[3] : null, false) + " (unverified)";

                // The administrator confirms HERE, in the elevated copy. Every line of the box is built from
                // numbers this copy checked and names Windows supplied, so hand-made arguments can't make it say
                // something other than what will be written. (It is an ordinary window: check the UAC prompt's
                // "Show more details" -> Program location is C:\Program Files\CTEnforcer\CTRequest.exe.)
                DateTime asked = DateTime.UtcNow;
                DateTime until = asked.AddMinutes(minutes);
                bool webPart = (scope & PauseWeb) != 0;
                DialogResult ok = MessageBox.Show(
                    "Administrator approval\n\nPause " + ScopeText(scope) + "\nfor " + DescribeMinutes(minutes)
                    + " (until " + until.ToLocalTime().ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + ")"
                    + "\nrequested in the session of " + from + "?"
                    + (webPart ? "\n\nWebsite blocks include browser pages (edge://, extensions, file://)." : "")
                    + "\n\nAnswer within 2 minutes.",
                    "CTEnforcer pause", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
                if (ok != DialogResult.Yes) return 4;

                DateTime now = DateTime.UtcNow;
                if (now < asked || (now - asked).TotalSeconds > ApprovalSeconds)
                {
                    Tell("More than 2 minutes passed, so the time shown is out of date. Nothing was set; start again.");
                    return 6;
                }
                // ONE value holds the whole pause, written over any earlier one (no delete first, so there is
                // never a moment with no record and never half a record). The end is the time that was shown.
                string state = "1;" + scope.ToString(CultureInfo.InvariantCulture) + ";"
                             + now.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture) + ";"
                             + until.ToFileTimeUtc().ToString(CultureInfo.InvariantCulture);
                using (RegistryKey k = Registry.LocalMachine.CreateSubKey(PauseKey))
                {
                    if (k == null) { Tell("Couldn't create the pause key."); return 1; }
                    k.SetValue("SetBy", SafeAccountText(Environment.UserName, true), RegistryValueKind.String);
                    k.SetValue("RequestedFrom", from, RegistryValueKind.String);
                    k.SetValue("State", state, RegistryValueKind.String);      // last: this is what the service reads
                }
                return 0;
            }
            catch (UnauthorizedAccessException) { Tell("This needs an administrator account."); return 5; }
            catch (System.Security.SecurityException) { Tell("This needs an administrator account."); return 5; }
            catch (Exception ex) { Tell("Couldn't set the pause: " + ex.Message); return 1; }
        }
        static void Tell(string m) { MessageBox.Show(m, "CTEnforcer pause", MessageBoxButtons.OK, MessageBoxIcon.Warning); }

        // Text that is shown inside the approval box or stored: letters, digits . _ - only (and a space when
        // the name came from Windows, e.g. "Sample User"), 1..20 long. Anything else => "?".
        internal static string SafeAccountText(string s, bool allowSpace)
        {
            if (string.IsNullOrEmpty(s) || s.Length > 20) return "?";
            foreach (char c in s)
                if (!((c >= 'A' && c <= 'Z') || (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9') || c == '.' || c == '_' || c == '-'
                      || (allowSpace && c == ' ')))
                    return "?";
            return s.Trim().Length == 0 ? "?" : s;
        }

        // The pause scope as words for the command line, and back. Unknown or repeated words => 0 (refused).
        static readonly string[] ScopeWords = { "web", "signin", "titles", "self", "apps" };   // bits 1, 2, 4, 8, 16
        internal static string ScopeArg(int scope)
        {
            List<string> w = new List<string>();
            for (int i = 0; i < ScopeWords.Length; i++) if ((scope & (1 << i)) != 0) w.Add(ScopeWords[i]);
            return string.Join(",", w.ToArray());
        }
        internal static int ScopeFromArg(string arg)
        {
            if (string.IsNullOrEmpty(arg) || arg.Length > 40) return 0;
            int scope = 0;
            foreach (string part in arg.Split(','))
            {
                int i = Array.IndexOf(ScopeWords, part);
                if (i < 0 || (scope & (1 << i)) != 0) return 0;
                scope |= 1 << i;
            }
            return scope;
        }

        [System.Runtime.InteropServices.DllImport("wtsapi32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode, SetLastError = true)]
        static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);
        [System.Runtime.InteropServices.DllImport("wtsapi32.dll")]
        static extern void WTSFreeMemory(IntPtr memory);
        const int WTSUserName = 5;

        // The account signed in to the session this process runs in (an elevated copy stays in the
        // requester's session), or null. Passed through SafeAccountText like anything else shown.
        internal static string SessionUserName()
        {
            IntPtr buf = IntPtr.Zero;
            try
            {
                int bytes;
                if (!WTSQuerySessionInformationW(IntPtr.Zero, Process.GetCurrentProcess().SessionId, WTSUserName, out buf, out bytes)
                    || buf == IntPtr.Zero) return null;
                string u = System.Runtime.InteropServices.Marshal.PtrToStringUni(buf);
                if (string.IsNullOrEmpty(u)) return null;
                string safe = SafeAccountText(u, true);
                return safe == "?" ? null : safe;
            }
            catch { return null; }
            finally { if (buf != IntPtr.Zero) { try { WTSFreeMemory(buf); } catch { } } }
        }

        // ========================= ledgers (read-only) =========================
        static List<string> ForfeitedDates()
        {
            List<string> r = new List<string>();
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(ForfeitKey, false))
                    if (k != null)
                    {
                        string today = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        foreach (string n in k.GetValueNames())
                            if (string.CompareOrdinal(n, today) >= 0) r.Add(n);   // ISO dates sort as strings
                    }
            }
            catch { }
            r.Sort(StringComparer.Ordinal);
            return r;
        }

        static int DlMaxDelay(UiPolicy p)
        {
            return Math.Min(99999, (p != null && p.DownloadRestrict != null && p.DownloadRestrict.MaxDelayMinutes > 0) ? p.DownloadRestrict.MaxDelayMinutes : 1440);
        }

        // A scheduled restriction (P<level>-<startFt> = endFt in the ledger) that hasn't started yet.
        struct ScheduledLevel { public int Level; public DateTime Start, End; }
        static List<ScheduledLevel> ScheduledLevels(string sid)
        {
            List<ScheduledLevel> r = new List<ScheduledLevel>();
            if (sid == null) return r;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(DlKey + @"\" + sid, false))
                    if (k != null)
                    {
                        long now = DateTime.UtcNow.ToFileTimeUtc();
                        foreach (string n in k.GetValueNames())
                        {
                            int lv; long start, end;
                            if (!PendingName(n, out lv, out start) || start <= now) continue;
                            try { end = Convert.ToInt64(k.GetValue(n), CultureInfo.InvariantCulture); } catch { continue; }
                            if (end <= start) continue;
                            ScheduledLevel x; x.Level = lv; x.Start = DateTime.FromFileTimeUtc(start).ToLocalTime(); x.End = DateTime.FromFileTimeUtc(end).ToLocalTime();
                            r.Add(x);
                        }
                    }
            }
            catch { }
            r.Sort(delegate(ScheduledLevel a, ScheduledLevel b) { return a.Start.CompareTo(b.Start); });
            return r;
        }
        // Mirror of CTEnforcerService.TryParsePendingName.
        static bool PendingName(string name, out int level, out long startFt)
        {
            level = 0; startFt = 0;
            if (string.IsNullOrEmpty(name) || name.Length < 4 || name[0] != 'P' || name[2] != '-') return false;
            if (name[1] < '1' || name[1] > '4') return false;
            if (!long.TryParse(name.Substring(3), NumberStyles.None, CultureInfo.InvariantCulture, out startFt) || startFt <= 0) return false;
            level = name[1] - '0';
            return true;
        }
        static string DescribeScheduled(List<ScheduledLevel> sched)
        {
            List<string> parts = new List<string>();
            foreach (ScheduledLevel x in sched)
                parts.Add(LevelItem.Describe(x.Level) + " " + x.Start.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture)
                          + " to " + x.End.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture));
            return string.Join("; ", parts.ToArray()) + ".";
        }

        // In force now: L1..L4 expiries, plus any scheduled one whose start has come (the service promotes it
        // within a second).
        static Dictionary<int, DateTime> ActiveLevels(string sid)
        {
            Dictionary<int, DateTime> act = new Dictionary<int, DateTime>();
            if (sid == null) return act;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(DlKey + @"\" + sid, false))
                    if (k != null)
                    {
                        long now = DateTime.UtcNow.ToFileTimeUtc();
                        for (int lv = 1; lv <= 4; lv++)
                        {
                            object v = k.GetValue("L" + lv);
                            if (v == null) continue;
                            long ft;
                            try { ft = Convert.ToInt64(v, CultureInfo.InvariantCulture); } catch { continue; }
                            if (ft > now) act[lv] = DateTime.FromFileTimeUtc(ft).ToLocalTime();
                        }
                        foreach (string n in k.GetValueNames())
                        {
                            int lv; long start, end;
                            if (!PendingName(n, out lv, out start) || start > now) continue;
                            try { end = Convert.ToInt64(k.GetValue(n), CultureInfo.InvariantCulture); } catch { continue; }
                            if (end <= now) continue;
                            DateTime e = DateTime.FromFileTimeUtc(end).ToLocalTime(), have;
                            if (!act.TryGetValue(lv, out have) || e > have) act[lv] = e;
                        }
                    }
            }
            catch { }
            return act;
        }
        static string DescribeLevels(Dictionary<int, DateTime> act)
        {
            if (act.Count == 0) return "nothing.";
            List<string> parts = new List<string>();
            foreach (int lv in LevelOrder)
            {
                DateTime until;
                if (act.TryGetValue(lv, out until))
                    parts.Add(LevelItem.Describe(lv) + " until " + until.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture));
            }
            return string.Join("; ", parts.ToArray()) + ".";
        }

        struct PauseState { public int Scope; public DateTime Until; public string SetBy, From; }
        static string SetByText(PauseState ps) { return string.IsNullOrEmpty(ps.SetBy) ? "an administrator" : ps.SetBy; }

        // Same rule as the service: honoured only if Pause.Enabled, never past SetAtUtc + MaxMinutes, and never past
        // the earlier end an account may have set (PauseShorten).
        static PauseState ReadPause(UiPolicy p)
        {
            PauseState ps = new PauseState();
            if (p != null && !PauseEnabled(p)) return ps;
            try
            {
                using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PauseKey, false))
                {
                    if (k == null) return ps;
                    int scope; long setAt, until, eff;
                    string raw = k.GetValue("State") as string;
                    if (!ParsePauseState(raw, out scope, out setAt, out until)) return ps;
                    until = Math.Min(until, PauseShorten.EndFor(raw, k.GetValue(PauseShorten.ValueName)));
                    ps.Scope = PauseScopeNow(scope, until, setAt, PauseMax(p), DateTime.UtcNow.ToFileTimeUtc(), out eff);
                    if (ps.Scope != 0) ps.Until = DateTime.FromFileTimeUtc(eff).ToLocalTime();
                    ps.SetBy = Convert.ToString(k.GetValue("SetBy"), CultureInfo.InvariantCulture);
                    ps.From = Convert.ToString(k.GetValue("RequestedFrom"), CultureInfo.InvariantCulture);
                }
            }
            catch { ps.Scope = 0; }
            return ps;
        }
        // Mirror of CTEnforcerService.PauseScopeNow (keep identical).
        static int PauseScopeNow(int scope, long untilFt, long setAtFt, int maxMinutes, long nowFt, out long effUntilFt)
        {
            effUntilFt = 0;
            scope &= PauseAll;
            if (scope == 0 || untilFt <= 0 || setAtFt <= 0) return 0;
            if (setAtFt > nowFt + TimeSpan.TicksPerMinute * 5) return 0;
            long maxTicks = (long)((maxMinutes > 0) ? maxMinutes : DefaultPauseMaxMinutes) * TimeSpan.TicksPerMinute;
            long cap = setAtFt + maxTicks;
            effUntilFt = (untilFt < cap) ? untilFt : cap;
            return (nowFt < effUntilFt) ? scope : 0;
        }
        static string RawPauseState()
        {
            try { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(PauseKey, false)) return k == null ? null : (k.GetValue("State") as string); }
            catch { return null; }
        }
        // Mirror of CTEnforcerService.ParsePauseState (keep identical).
        static bool ParsePauseState(string s, out int scope, out long setAtFt, out long untilFt)
        {
            scope = 0; setAtFt = 0; untilFt = 0;
            if (string.IsNullOrEmpty(s) || s.Length > 64) return false;
            string[] f = s.Split(';');
            if (f.Length != 4 || f[0] != "1") return false;
            NumberStyles ns = NumberStyles.None;
            CultureInfo ci = CultureInfo.InvariantCulture;
            long sc, sa, un;
            if (!long.TryParse(f[1], ns, ci, out sc) || !long.TryParse(f[2], ns, ci, out sa) || !long.TryParse(f[3], ns, ci, out un))
                return false;
            if (sc <= 0 || sc > PauseAll || sa <= 0 || un <= 0) return false;
            scope = (int)sc; setAtFt = sa; untilFt = un;
            return true;
        }
        static string ScopeText(int scope)
        {
            List<string> parts = new List<string>();
            if ((scope & PauseWeb) != 0)    parts.Add("website blocks");
            if ((scope & PauseFrozen) != 0) parts.Add("sign-in schedule");
            if ((scope & PauseTitle) != 0)  parts.Add("window-title blocking");
            if ((scope & PauseApps) != 0)   parts.Add("app blocking");
            if ((scope & PauseSelf) != 0)   parts.Add("self-set commitments (download limits, forfeits, temporary blocks, blocksets)");
            return parts.Count == 0 ? "nothing" : string.Join(", ", parts.ToArray());
        }

        // ============================ "All rules" =============================
        static string BuildReport(UiPolicy p, string policyError, DateTime now)
        {
            StringBuilder sb = new StringBuilder();
            sb.Append("CTEnforcer rules as of " + now.ToString("ddd d MMM yyyy HH:mm", CultureInfo.CurrentCulture) + "\r\n");
            sb.Append("Read from policy.json and the service's records. CTEnforcer itself decides what is enforced.\r\n");
            if (p == null) { sb.Append("\r\nCouldn't read policy.json: " + policyError + "\r\n"); return sb.ToString(); }

            PauseState ps = ReadPause(p);
            sb.Append("\r\n== PAUSE ==\r\n");
            if (!PauseEnabled(p)) sb.Append("  Pausing is turned off in the rules.\r\n");
            else if (ps.Scope == 0) sb.Append("  Not paused. (Longest pause: " + DescribeMinutes(PauseMax(p)) + "; starting one needs the admin password.)\r\n");
            else sb.Append("  PAUSED until " + ps.Until.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture) + ": " + ScopeText(ps.Scope)
                           + ". Set by " + SetByText(ps) + (string.IsNullOrEmpty(ps.From) ? "" : " (from " + ps.From + ")") + ".\r\n");

            // ---- sign-in schedule ----
            sb.Append("\r\n== SIGN-IN SCHEDULE ==\r\n");
            if (p.BlockedUsers == null || p.BlockedUsers.Length == 0) sb.Append("  Not used (no accounts listed).\r\n");
            else
            {
                sb.Append("  Applies to: " + string.Join(", ", p.BlockedUsers) + ". Outside allowed times: "
                          + (string.IsNullOrEmpty(p.FrozenAction) ? "logoff" : p.FrozenAction) + ".\r\n");
                if (p.FrozenSchedule != null && p.FrozenSchedule.Length > 0)
                    sb.Append("  Only acts during: " + DescribeWindows(p.FrozenSchedule) + "\r\n");
                sb.Append("  Allowed windows:\r\n");
                if (p.AllowWindows == null || p.AllowWindows.Length == 0) sb.Append("    none (never allowed)\r\n");
                else foreach (UiWindow w in p.AllowWindows) if (w != null) sb.Append("    - " + DescribeWindow(w) + "\r\n");
                List<string> f = ForfeitedDates();
                sb.Append("  Saturday forfeit: " + (p.EnableSaturdayForfeit ? "on" : "off")
                          + ". Forfeited Saturdays: " + (f.Count == 0 ? "none" : string.Join(", ", f.ToArray())) + "\r\n");
                List<KeyValuePair<DateTime, DateTime>> tb = TempBlocks();
                bool tbOn = p.TempBlock != null && p.TempBlock.Enabled;
                sb.Append("  Temporary blocks (self-set, can't be undone): " + (tbOn ? DescribeBlocks(tb, now) : "feature off")
                          + (tbOn && tb.Count > 0 && (ps.Scope & (PauseSelf | PauseFrozen)) != 0 ? "  [PAUSED]" : "") + "\r\n");
                bool tbNow = false;
                if (tbOn && (ps.Scope & (PauseSelf | PauseFrozen)) == 0) foreach (KeyValuePair<DateTime, DateTime> b in tb) if (b.Key <= now && now < b.Value) tbNow = true;
                bool forfeitToday = p.EnableSaturdayForfeit && (ps.Scope & PauseSelf) == 0
                                    && f.Contains(now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
                bool allowed = InAnyWindow(p.AllowWindows, now);
                if (allowed && forfeitToday && !InAnyWindow(NonForfeitable(p.AllowWindows), now)) allowed = false;
                bool acting = tbNow || p.FrozenSchedule == null || p.FrozenSchedule.Length == 0 || InAnyWindow(p.FrozenSchedule, now);
                if (tbNow) allowed = false;
                string state = !acting ? "outside the times it acts" : allowed ? "allowed (inside an allowed window)"
                             : "NOT allowed" + (tbNow ? " (temporary block)" : "") + ": a signed-in " + string.Join("/", p.BlockedUsers) + " would be acted on";
                sb.Append("  Right now: " + state + ((ps.Scope & PauseFrozen) != 0 ? "  [PAUSED]" : "") + "\r\n");
            }

            // ---- per-account website rules ----
            sb.Append("\r\n== WEBSITE BLOCKS (per account, Edge) ==\r\n");
            if (p.UserWebRules == null || p.UserWebRules.Length == 0) sb.Append("  none\r\n");
            else
            {
                Dictionary<string, int> blockedNow = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                bool webPaused = (ps.Scope & PauseWeb) != 0;
                int i = 0;
                foreach (UiWebRule r in p.UserWebRules)
                {
                    if (r == null) continue;
                    i++;
                    List<string> users = RuleUsers(r);
                    int n = r.Domains == null ? 0 : r.Domains.Length;
                    int kept = webPaused ? 0 : n;                               // what the service writes right now
                    bool open = InAnyWindow(r.AllowWindows, now);          // empty => never open => always blocked
                    string state = open ? "open (inside an allowed window)" : "BLOCKED";
                    if (webPaused && !open) state = "PAUSED - nothing blocked";
                    else if (webPaused) state += "  [PAUSED]";
                    sb.Append("\r\n  Rule " + i + (string.IsNullOrEmpty(r._note) ? "" : ": " + r._note) + "\r\n");
                    sb.Append("    Applies to: " + (users.Count == 0 ? "nobody" : string.Join(", ", users.ToArray())) + "\r\n");
                    sb.Append("    Blocked: " + (r.AllowWindows == null || r.AllowWindows.Length == 0 ? "always"
                              : "except " + DescribeWindows(r.AllowWindows)) + "\r\n");
                    sb.Append("    Right now: " + state + "\r\n");
                    sb.Append("    " + n + (n == 1 ? " entry: " : " entries: ") + (n == 0 ? "-" : string.Join(", ", r.Domains)) + "\r\n");
                    sb.Append("    Allowed pages: " + (r.Allow == null || r.Allow.Length == 0 ? "none" : string.Join(", ", r.Allow)) + "\r\n");
                    if (!open) foreach (string u in users) { int c; blockedNow.TryGetValue(u, out c); blockedNow[u] = c + kept; }
                }
                sb.Append("\r\n  Entries blocked right now by these rules (a site in two rules counts twice; blockset sites are listed under BLOCKSETS): ");
                List<string> sum = new List<string>();
                foreach (KeyValuePair<string, int> kv in blockedNow) sum.Add(kv.Key + " " + kv.Value);
                sb.Append(sum.Count == 0 ? "none" : string.Join(", ", sum.ToArray()));
                sb.Append(webPaused ? "  (pause in force)\r\n" : "\r\n");
            }

            // ---- titles ----
            sb.Append("\r\n== WINDOW TITLES (closed by the title agent) ==\r\n");
            if (p.TitleBlocks == null || p.TitleBlocks.Length == 0) sb.Append("  none\r\n");
            else foreach (UiTitleBlock t in p.TitleBlocks)
                {
                    if (t == null || t.Patterns == null) continue;
                    sb.Append("  " + (t.Users == null || t.Users.Length == 0 ? "all accounts" : string.Join(", ", t.Users)) + ": "
                              + string.Join(", ", t.Patterns) + ((ps.Scope & PauseTitle) != 0 ? "  [PAUSED]" : "") + "\r\n");
                }

            // ---- downloads ----
            sb.Append("\r\n== DOWNLOAD RESTRICTIONS (self-set, Edge) ==\r\n");
            UiDownloadRestrict d = p.DownloadRestrict;
            if (d == null || !d.Enabled || d.Users == null || d.Users.Length == 0) sb.Append("  Feature off.\r\n");
            else
            {
                sb.Append("  Available to: " + string.Join(", ", d.Users) + " (levels "
                          + (d.AllowedLevels == null || d.AllowedLevels.Length == 0 ? "1-4" : JoinInts(d.AllowedLevels))
                          + ", up to " + DescribeMinutes(d.MaxMinutes > 0 ? d.MaxMinutes : DefaultMaxMinutes) + " per request)\r\n");
                foreach (string u in d.Users)
                {
                    string usid = SidFor(u);
                    List<ScheduledLevel> sched = ScheduledLevels(usid);
                    sb.Append("  " + u + " - in force now: " + DescribeLevels(ActiveLevels(usid))
                              + (sched.Count > 0 ? " Scheduled: " + DescribeScheduled(sched) : "")
                              + ((ps.Scope & PauseSelf) != 0 ? "  [PAUSED]" : "") + "\r\n");
                }
            }

            // ---- blocksets ----
            AppendBlocksetReport(sb, p, ps, now);

            // ---- apps ----
            sb.Append("\r\n== APP BLOCKING ==\r\n");
            bool names = p.BlockedNames != null && p.BlockedNames.Length > 0, paths = p.BlockedPaths != null && p.BlockedPaths.Length > 0;
            if (!names && !paths) sb.Append("  none\r\n");
            else
            {
                if (names) sb.Append("  Names: " + string.Join(", ", p.BlockedNames) + "\r\n");
                if (paths) sb.Append("  Paths: " + string.Join(", ", p.BlockedPaths) + "\r\n");
                sb.Append("  When: " + (p.Schedule == null || p.Schedule.Length == 0 ? "always" : DescribeWindows(p.Schedule))
                          + ((ps.Scope & PauseApps) != 0 ? "  [PAUSED]" : "") + "\r\n");
            }

            // ---- whole-PC sites ----
            sb.Append("\r\n== WHOLE-PC WEBSITE BLOCKS ==\r\n");
            if (p.WebsiteBlocks == null || p.WebsiteBlocks.Length == 0) sb.Append("  none\r\n");
            else foreach (UiSiteBlock b in p.WebsiteBlocks)
                {
                    if (b == null) continue;
                    sb.Append("  " + (b.Domains == null ? "-" : string.Join(", ", b.Domains)) + " | when: "
                              + (b.Windows == null || b.Windows.Length == 0 ? "always" : DescribeWindows(b.Windows))
                              + " | method: " + (string.IsNullOrEmpty(b.Method) ? "both" : b.Method)
                              + ((ps.Scope & PauseWeb) != 0 ? "  [PAUSED - nothing blocked]" : "") + "\r\n");
                }
            return sb.ToString();
        }

        static List<string> RuleUsers(UiWebRule r)
        {
            List<string> u = new List<string>();
            if (r.Users != null && r.Users.Length > 0) { foreach (string x in r.Users) if (!string.IsNullOrEmpty(x)) u.Add(x); }
            else if (!string.IsNullOrEmpty(r.User)) u.Add(r.User);
            return u;
        }
        static string SidFor(string user)
        {
            try { return ((SecurityIdentifier)new NTAccount(user).Translate(typeof(SecurityIdentifier))).Value; } catch { return null; }
        }
        static string JoinInts(int[] a)
        {
            List<string> s = new List<string>();
            foreach (int x in a) s.Add(x.ToString(CultureInfo.InvariantCulture));
            return string.Join(", ", s.ToArray());
        }
        static string DescribeWindows(UiWindow[] ws)
        {
            List<string> s = new List<string>();
            if (ws != null) foreach (UiWindow w in ws) if (w != null) s.Add(DescribeWindow(w));
            return string.Join("; ", s.ToArray());
        }
        static string DescribeWindow(UiWindow w)
        {
            TimeSpan a, b;
            bool spans = TryParseHm(w.Start, out a) && TryParseHm(w.End, out b) && b <= a;
            return DescribeDays(w.Days) + " " + w.Start + "-" + w.End + (spans ? " (into next day)" : "") + (w.Forfeitable ? " [forfeitable]" : "");
        }
        static string DescribeDays(int[] days)
        {
            if (days == null || days.Length == 0) return "every day";
            bool[] on = new bool[7];
            foreach (int d in days) if (d >= 0 && d < 7) on[d] = true;
            List<string> s = new List<string>();
            for (int i = 0; i < 7; i++) if (on[i]) s.Add(DayNames[i]);
            return s.Count == 7 ? "every day" : string.Join("/", s.ToArray());
        }

        // Mirrors of the service's schedule logic (CTEnforcerService.InAnyWindow / TryParseHm / NonForfeitable).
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
        static bool InAnyWindow(UiWindow[] windows, DateTime now)
        {
            if (windows == null || windows.Length == 0) return false;
            foreach (UiWindow w in windows)
            {
                if (w == null) continue;
                TimeSpan s, e;
                if (!TryParseHm(w.Start, out s) || !TryParseHm(w.End, out e)) continue;
                TimeSpan t = now.TimeOfDay;
                int startDay;
                if (s <= e) { if (!(t >= s && t < e)) continue; startDay = (int)now.DayOfWeek; }
                else if (t >= s) startDay = (int)now.DayOfWeek;
                else if (t < e)  startDay = ((int)now.DayOfWeek + 6) % 7;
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
        static UiWindow[] NonForfeitable(UiWindow[] windows)
        {
            if (windows == null || windows.Length == 0) return windows;
            List<UiWindow> keep = new List<UiWindow>();
            foreach (UiWindow w in windows) if (w != null && !w.Forfeitable) keep.Add(w);
            return keep.ToArray();
        }

        // ============================== helpers ==============================
        // Same rule as the service: the coming Saturday; on a Saturday at or after the fixed 03:00 cut-off, next week's.
        static DateTime NextForfeitableSaturday(DateTime now)
        {
            int days = ((int)DayOfWeek.Saturday - (int)now.DayOfWeek + 7) % 7;
            DateTime sat = now.Date.AddDays(days);
            if (days == 0 && now.TimeOfDay >= new TimeSpan(3, 0, 0)) sat = sat.AddDays(7);
            return sat;
        }
        static string LongDate(DateTime d) { return d.ToString("d MMM yyyy", CultureInfo.CurrentCulture); }
        internal static string DescribeMinutes(int m)
        {
            if (m % 1440 == 0) return (m / 1440) + (m == 1440 ? " day" : " days");
            if (m % 60 == 0) return (m / 60) + (m == 60 ? " hour" : " hours");
            return m + (m == 1 ? " minute" : " minutes");
        }
        static string SafeUserName() { try { return Environment.UserName; } catch { return "?"; } }
        static string SafeSid()
        {
            try { using (WindowsIdentity id = WindowsIdentity.GetCurrent()) return id.User == null ? null : id.User.Value; }
            catch { return null; }
        }

        sealed class LevelItem
        {
            public readonly int Level;
            public LevelItem(int lv) { Level = lv; }
            public static string Describe(int lv)
            {
                switch (lv)
                {
                    case 3: return "All downloads";
                    case 2: return "Potentially dangerous downloads";
                    case 1: return "Dangerous downloads";
                    case 4: return "Malicious downloads";
                    default: return "Level " + lv;
                }
            }
            public override string ToString() { return Describe(Level) + " (level " + Level + ")"; }
        }
    }

    // ============================ blockset editor ============================
    // New blockset, or a change to one. For a LOCKED blockset the dialog only lets things get stricter: the
    // original accounts can't be unticked, its blocked half-hours can't be freed (shown darker), the lock can
    // only move later, and its kind and times are fixed. Removing a program, title or website is caught by the
    // same check the service runs (BlocksetLogic.CheckStricter) before anything is sent. The service re-checks
    // everything; this dialog is only the friendly front.
    sealed class BlocksetEditor : Form
    {
        readonly Blockset _orig;          // null = new
        readonly bool _locked;
        readonly string[] _accounts;
        readonly int _maxLockDays, _maxOnceDelay, _maxOnceMinutes;
        public string Reply = "";

        TextBox _name, _apps, _titles, _sites;
        readonly List<CheckBox> _users = new List<CheckBox>();
        RadioButton _weekly, _once;
        GroupBox _gWeek, _gOnce;
        WeekGrid _grid;
        ComboBox _from, _to;
        readonly CheckBox[] _days = new CheckBox[7];
        CheckBox _lockOn;
        DateTimePicker _lockDate;
        Label _gridCount, _onceInfo, _info;
        NumericUpDown _onceDelay, _onceLen;
        ComboBox _onceDelayUnit, _onceLenUnit;

        public BlocksetEditor(Blockset orig, string[] accounts, string me, int maxLockDays, int maxOnceDelay, int maxOnceMinutes)
        {
            _orig = orig; _accounts = accounts;
            _maxLockDays = maxLockDays; _maxOnceDelay = maxOnceDelay; _maxOnceMinutes = maxOnceMinutes;
            long now = DateTime.UtcNow.ToFileTimeUtc();
            _locked = orig != null && BlocksetLogic.IsLocked(orig, now);

            Text = orig == null ? "New blockset" : (_locked ? "Make blockset stricter" : "Edit blockset");
            FormBorderStyle = FormBorderStyle.FixedDialog;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            StartPosition = FormStartPosition.CenterParent;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            Font = new Font("Segoe UI", 9F);
            ClientSize = new Size(720, 640);

            Label ln = new Label(); ln.Text = "Name:"; ln.SetBounds(12, 14, 50, 20); Controls.Add(ln);
            _name = new TextBox(); _name.MaxLength = BlocksetLogic.MaxNameLen; _name.SetBounds(64, 11, 290, 23); Controls.Add(_name);
            Label lf = new Label(); lf.Text = "For:"; lf.SetBounds(372, 14, 34, 20); Controls.Add(lf);
            int x = 408;
            foreach (string u in accounts)
            {
                CheckBox c = new CheckBox(); c.Text = u; c.Tag = u; c.SetBounds(x, 12, 96, 22);
                Controls.Add(c); _users.Add(c); x += 100;
            }

            _apps   = ListBox(12,  "Programs (one per line)",      "steam.exe, or a full path such as C:\\Games\\game.exe");
            _titles = ListBox(250, "Window titles (one per line)", "* = any text, ? = one character. Example: *Steam Browser*");
            _sites  = ListBox(488, "Websites (one per line)",      "Example: youtube.com (covers its subdomains). Edge only.");

            _weekly = new RadioButton(); _weekly.Text = "Weekly schedule"; _weekly.SetBounds(12, 214, 150, 22); Controls.Add(_weekly);
            _once = new RadioButton(); _once.Text = "One time: starts in x, lasts y"; _once.SetBounds(170, 214, 260, 22); Controls.Add(_once);
            _weekly.CheckedChanged += delegate { ShowKind(); };

            // ---- weekly ----
            _gWeek = new GroupBox(); _gWeek.Text = "Blocked half-hours (red), this PC's local time"; _gWeek.SetBounds(12, 240, 696, 292); Controls.Add(_gWeek);
            _grid = new WeekGrid(); _grid.Location = new Point(10, 20); _grid.Size = new Size(WeekGrid.WidthNeeded, WeekGrid.HeightNeeded);
            _grid.Changed += delegate { UpdateCount(); };
            _gWeek.Controls.Add(_grid);
            int y = 196;
            Label lfr = new Label(); lfr.Text = "From"; lfr.SetBounds(10, y + 3, 36, 20); _gWeek.Controls.Add(lfr);
            _from = TimeCombo(false); _from.SetBounds(48, y, 64, 24); _gWeek.Controls.Add(_from);
            Label lto = new Label(); lto.Text = "to"; lto.SetBounds(116, y + 3, 18, 20); _gWeek.Controls.Add(lto);
            _to = TimeCombo(true); _to.SetBounds(136, y, 64, 24); _gWeek.Controls.Add(_to);
            _from.SelectedIndex = 18; _to.SelectedIndex = 23;   // 09:00 to 12:00
            string[] dn = { "Su", "Mo", "Tu", "We", "Th", "Fr", "Sa" };
            for (int d = 0; d < 7; d++)
            {
                _days[d] = new CheckBox(); _days[d].Text = dn[d]; _days[d].SetBounds(208 + d * 40, y + 1, 40, 22);
                _days[d].Checked = d >= 1 && d <= 5;
                _gWeek.Controls.Add(_days[d]);
            }
            Button bBlock = new Button(); bBlock.Text = "Block"; bBlock.SetBounds(492, y - 1, 86, 26); bBlock.Click += delegate { Mark(true); }; _gWeek.Controls.Add(bBlock);
            Button bFree = new Button(); bFree.Text = "Free"; bFree.SetBounds(584, y - 1, 86, 26); bFree.Click += delegate { Mark(false); }; _gWeek.Controls.Add(bFree);
            y = 230;
            _lockOn = new CheckBox(); _lockOn.Text = "Locked until"; _lockOn.SetBounds(10, y + 1, 104, 22); _gWeek.Controls.Add(_lockOn);
            _lockDate = new DateTimePicker(); _lockDate.Format = DateTimePickerFormat.Custom; _lockDate.CustomFormat = "ddd d MMM yyyy  HH:mm";
            _lockDate.SetBounds(116, y, 200, 24); _gWeek.Controls.Add(_lockDate);
            _lockOn.CheckedChanged += delegate { _lockDate.Enabled = _lockOn.Checked; };
            _lockDate.MaxDate = DateTime.UtcNow.AddDays(maxLockDays).AddMinutes(-1).ToLocalTime();   // same limit as the check (UTC)
            Label ll = new Label(); ll.Text = "at most " + maxLockDays + " days ahead. Until then it can only be made stricter.";
            ll.SetBounds(324, y + 3, 360, 20); _gWeek.Controls.Add(ll);
            _gridCount = new Label(); _gridCount.SetBounds(10, 262, 670, 20); _gridCount.ForeColor = SystemColors.GrayText; _gWeek.Controls.Add(_gridCount);

            // ---- once ----
            _gOnce = new GroupBox(); _gOnce.Text = "One time"; _gOnce.SetBounds(12, 240, 696, 292); Controls.Add(_gOnce);
            Label ls = new Label(); ls.Text = "Starts in:"; ls.SetBounds(12, 31, 70, 20); _gOnce.Controls.Add(ls);
            _onceDelay = RequestForm.NewAmount(1); _onceDelay.Minimum = 0; _onceDelay.Value = 0; _onceDelay.SetBounds(86, 28, 90, 24); _gOnce.Controls.Add(_onceDelay);
            _onceDelayUnit = RequestForm.NewUnit(); _onceDelayUnit.SelectedIndex = 0; _onceDelayUnit.SetBounds(184, 28, 110, 24); _gOnce.Controls.Add(_onceDelayUnit);
            Label l0 = new Label(); l0.Text = "(0 = now)"; l0.SetBounds(302, 31, 120, 20); _gOnce.Controls.Add(l0);
            Label lla = new Label(); lla.Text = "Lasts:"; lla.SetBounds(12, 63, 70, 20); _gOnce.Controls.Add(lla);
            _onceLen = RequestForm.NewAmount(2); _onceLen.SetBounds(86, 60, 90, 24); _gOnce.Controls.Add(_onceLen);
            _onceLenUnit = RequestForm.NewUnit(); _onceLenUnit.SetBounds(184, 60, 110, 24); _gOnce.Controls.Add(_onceLenUnit);
            _onceInfo = new Label(); _onceInfo.SetBounds(12, 98, 670, 120); _gOnce.Controls.Add(_onceInfo);

            _info = new Label(); _info.SetBounds(12, 540, 696, 50); Controls.Add(_info);
            Button save = new Button(); save.Text = "Save..."; save.SetBounds(520, 600, 90, 28); save.Click += OnSave; Controls.Add(save);
            Button cancel = new Button(); cancel.Text = "Cancel"; cancel.SetBounds(618, 600, 90, 28); cancel.DialogResult = DialogResult.Cancel; Controls.Add(cancel);
            CancelButton = cancel;

            Fill(me, now);
        }

        TextBox ListBox(int x, string label, string hint)
        {
            Label l = new Label(); l.Text = label; l.SetBounds(x, 44, 220, 18); Controls.Add(l);
            TextBox t = new TextBox();
            t.Multiline = true; t.AcceptsReturn = true; t.WordWrap = false; t.ScrollBars = ScrollBars.Both;
            t.SetBounds(x, 64, 220, 112);
            Controls.Add(t);
            Label h = new Label(); h.Text = hint; h.SetBounds(x, 178, 220, 32); h.ForeColor = SystemColors.GrayText;
            h.Font = new Font("Segoe UI", 8F);
            Controls.Add(h);
            return t;
        }

        static ComboBox TimeCombo(bool ends)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            for (int i = ends ? 1 : 0; i <= (ends ? 48 : 47); i++)
                c.Items.Add((i / 2).ToString("00", CultureInfo.InvariantCulture) + ":" + (i % 2 == 0 ? "00" : "30"));
            return c;
        }

        void Fill(string me, long now)
        {
            if (_orig == null)
            {
                foreach (CheckBox c in _users) c.Checked = string.Equals((string)c.Tag, me, StringComparison.OrdinalIgnoreCase);
                _weekly.Checked = true;
                _lockOn.Checked = true;
                DateTime d = DateTime.Now.AddDays(Math.Min(7, _maxLockDays));
                DateTime v = new DateTime(d.Year, d.Month, d.Day, d.Hour, 0, 0);   // a week ahead, on the hour
                _lockDate.Value = (v > _lockDate.MaxDate) ? _lockDate.MaxDate : v;
                _info.Text = "Any account can make a blockset. Once it is locked, it can only be made stricter until the lock date; "
                           + "only the administrator password can unlock it sooner. Programs and windows that run as administrator, "
                           + "or as part of Windows, are never blocked.";
                ShowKind();
                return;
            }
            _name.Text = _orig.Name;
            if (_locked) _name.ReadOnly = true;                          // the name stays as it was while locked
            foreach (CheckBox c in _users)
            {
                bool had = BlocksetLogic.Has(_orig.Users, (string)c.Tag);
                c.Checked = had;
                if (had && _locked) c.Enabled = false;                 // can't be removed while locked
            }
            _apps.Text   = string.Join("\r\n", _orig.Apps ?? new string[0]);
            _titles.Text = string.Join("\r\n", _orig.Titles ?? new string[0]);
            _sites.Text  = string.Join("\r\n", _orig.Sites ?? new string[0]);
            _weekly.Checked = _orig.Kind != "once";
            _once.Checked = _orig.Kind == "once";
            _weekly.Enabled = _once.Enabled = false;                    // the kind never changes
            if (_orig.Kind == "once")
            {
                foreach (Control c in _gOnce.Controls) if (c != _onceInfo) c.Visible = false;   // the times are fixed: show them as text only
                _onceInfo.Top = 30;
                _onceInfo.Text = "From " + RequestFormText(_orig.StartUtc) + " to " + RequestFormText(_orig.EndUtc) + ". The times can't change.";
            }
            else
            {
                ulong[] days;
                if (BlocksetLogic.TryParseWeek(_orig.Week, out days))
                {
                    Array.Copy(days, _grid.Days, 7);
                    if (_locked) Array.Copy(days, _grid.Fixed, 7);   // can't be freed while locked
                }
                bool hasLock = _orig.LockUntilUtc > now;
                DateTime lockLocal = hasLock ? DateTime.FromFileTimeUtc(_orig.LockUntilUtc).ToLocalTime() : DateTime.Now.AddDays(Math.Min(7, _maxLockDays));
                if (lockLocal > _lockDate.MaxDate) _lockDate.MaxDate = lockLocal;   // never refuse to show the current lock
                if (hasLock) _lockDate.MinDate = lockLocal;                        // can only move later
                _lockDate.Value = lockLocal;
                _lockOn.Checked = hasLock;
                _lockOn.Enabled = !_locked;
            }
            if (_orig.Kind == "once")
                _info.Text = _locked ? "Locked until it ends (" + RequestFormText(_orig.LockUntilUtc) + "). You can add programs, titles, websites and accounts, but not remove any."
                                     : "Not locked: any account can change or delete it.";
            else
                _info.Text = _locked
                    ? "Locked until " + RequestFormText(_orig.LockUntilUtc) + ". You can add programs, titles, websites and accounts, "
                      + "block more half-hours, or lock it for longer. You can't remove, free or rename anything until then (darker cells are fixed)."
                    : "Not locked: any account can change or delete it. Lock it to make it binding.";
            ShowKind();
        }
        static string RequestFormText(long ft)
        {
            try { return DateTime.FromFileTimeUtc(ft).ToLocalTime().ToString("ddd d MMM yyyy HH:mm", CultureInfo.CurrentCulture); } catch { return "?"; }
        }

        void ShowKind()
        {
            _gWeek.Visible = _weekly.Checked;
            _gOnce.Visible = !_weekly.Checked;
            _lockDate.Enabled = _lockOn.Checked;
            if (!_weekly.Checked && _orig == null)
                _onceInfo.Text = "It is locked until it ends: it can't be cancelled or shortened, not even before it starts.\n"
                               + "Latest start: in " + RequestForm.DescribeMinutes(_maxOnceDelay) + ". Longest: " + RequestForm.DescribeMinutes(_maxOnceMinutes) + ".";
            UpdateCount();
        }

        void UpdateCount()
        {
            int n = 0;
            for (int d = 0; d < 7; d++) for (int i = 0; i < BlocksetLogic.Slots; i++) if (((_grid.Days[d] >> i) & 1UL) != 0) n++;
            _gridCount.Text = "Blocked: " + (n / 2.0).ToString("0.#", CultureInfo.CurrentCulture) + " hours a week. Click or drag on the grid to block or free half-hours.";
        }

        void Mark(bool on)
        {
            int a = _from.SelectedIndex, b = _to.SelectedIndex + 1;   // [a, b) in half-hours
            if (b <= a) { MessageBox.Show(this, "The end must be after the start (24:00 = midnight at the end of the day).", "Blocksets", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            bool any = false, kept = false;
            for (int d = 0; d < 7; d++)
                if (_days[d].Checked)
                {
                    any = true;
                    for (int i = a; i < b; i++)
                    {
                        if (!on && ((_grid.Fixed[d] >> i) & 1UL) != 0) kept = true;
                        _grid.SetSlot(d, i, on);
                    }
                }
            if (!any) { MessageBox.Show(this, "Tick at least one day.", "Blocksets", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            _grid.Invalidate();
            UpdateCount();
            if (kept) MessageBox.Show(this, "Some of those half-hours are locked, so they stay blocked.", "Blocksets", MessageBoxButtons.OK, MessageBoxIcon.Information);
        }

        static string[] Lines(TextBox t)
        {
            List<string> r = new List<string>();
            foreach (string l in t.Text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.None)) if (l.Trim().Length > 0) r.Add(l.Trim());
            return r.ToArray();
        }

        // Builds what will be sent; null and a message if it can't be.
        BlocksetEdit Collect(long nowFt, out Blockset probe, out string err)
        {
            probe = null; err = null;
            BlocksetEdit e = new BlocksetEdit();
            e.Id = (_orig == null) ? null : _orig.Id;
            e.Rev = (_orig == null) ? 0 : _orig.Rev;
            e.Name = _name.Text;
            List<string> users = new List<string>();
            foreach (CheckBox c in _users) if (c.Checked) users.Add((string)c.Tag);
            e.Users = users.ToArray();
            e.Apps = Lines(_apps); e.Titles = Lines(_titles); e.Sites = Lines(_sites);
            e.Kind = _weekly.Checked ? "weekly" : "once";
            Blockset b = new Blockset();
            b.Name = e.Name; b.Users = e.Users; b.Apps = e.Apps; b.Titles = e.Titles; b.Sites = e.Sites; b.Kind = e.Kind;
            if (e.Kind == "weekly")
            {
                e.Week = BlocksetLogic.FormatWeek(_grid.Days);
                long pick = 0;
                if (_lockOn.Checked)
                {
                    pick = _lockDate.Value.ToUniversalTime().ToFileTimeUtc();
                    if (_orig != null && _orig.LockUntilUtc > 0 && Math.Abs(pick - _orig.LockUntilUtc) < TimeSpan.TicksPerMinute) pick = _orig.LockUntilUtc;   // unchanged
                    bool changed = _orig == null || pick != _orig.LockUntilUtc;
                    if (changed && (pick <= nowFt || pick > nowFt + TimeSpan.FromDays(_maxLockDays).Ticks))
                    { err = "The lock date must be in the future and at most " + _maxLockDays + " days away."; return null; }
                }
                e.LockUntilUtc = pick;
                b.Week = e.Week; b.LockUntilUtc = pick;
            }
            else if (_orig == null)
            {
                long delay = RequestForm.Minutes(_onceDelay, _onceDelayUnit), len = RequestForm.Minutes(_onceLen, _onceLenUnit);
                if (delay > _maxOnceDelay) { err = "The latest start is in " + RequestForm.DescribeMinutes(_maxOnceDelay) + "."; return null; }
                if (len < 1 || len > _maxOnceMinutes) { err = "The longest one-time blockset is " + RequestForm.DescribeMinutes(_maxOnceMinutes) + "."; return null; }
                e.StartInMinutes = (int)delay; e.Minutes = (int)len;
                b.StartUtc = nowFt + delay * TimeSpan.TicksPerMinute; b.EndUtc = b.StartUtc + len * TimeSpan.TicksPerMinute; b.LockUntilUtc = b.EndUtc;
            }
            else { b.StartUtc = _orig.StartUtc; b.EndUtc = _orig.EndUtc; b.LockUntilUtc = _orig.LockUntilUtc; }
            err = BlocksetLogic.Normalize(b, _accounts);
            if (err == null && _locked)
            {
                string why = BlocksetLogic.CheckStricter(_orig, b);
                if (why != null) err = "It's locked until " + RequestFormText(_orig.LockUntilUtc) + ", so it can only be made stricter: " + why + ".";
            }
            if (err != null) return null;
            probe = b;
            return e;
        }

        void OnSave(object sender, EventArgs ev)
        {
            long now = DateTime.UtcNow.ToFileTimeUtc();
            Blockset probe; string err;
            BlocksetEdit e = Collect(now, out probe, out err);
            if (e == null) { MessageBox.Show(this, err, "Can't save yet", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            string q;
            if (_orig == null && e.Kind == "once")
                q = "Block these for " + string.Join(", ", e.Users) + " starting in " + (e.StartInMinutes == 0 ? "0 minutes (now)" : RequestForm.DescribeMinutes(e.StartInMinutes))
                  + " for " + RequestForm.DescribeMinutes(e.Minutes) + "?\n(about " + RequestFormText(probe.StartUtc) + " to " + RequestFormText(probe.EndUtc) + ")\n\n"
                  + "This can't be cancelled or shortened, not even before it starts.";
            else if (_orig == null)
                q = "Save \"" + probe.Name + "\" for " + string.Join(", ", e.Users) + "?\n\n"
                  + (e.LockUntilUtc > 0 ? "It will be locked until " + RequestFormText(e.LockUntilUtc) + ". Until then nothing can be removed from it and it can't be deleted without the administrator password; it can only be made stricter."
                                        : "It isn't locked, so any account can change or delete it.");
            else
                q = "Save the changes to \"" + probe.Name + "\"?" + (_locked || (probe.Kind == "weekly" && e.LockUntilUtc > now)
                    ? "\n\nIt is locked until " + RequestFormText(probe.Kind == "weekly" ? e.LockUntilUtc : _orig.LockUntilUtc) + "; what you add can't be removed before then." : "");
            if (MessageBox.Show(this, q, "Confirm blockset", MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2) != DialogResult.Yes) return;
            string line = "BLOCKSET-SAVE " + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(e)));
            if (line.Length > 262000) { MessageBox.Show(this, "That's too much text for one blockset. Split it into two.", "Too long", MessageBoxButtons.OK, MessageBoxIcon.Information); return; }
            string reply;
            Cursor = Cursors.WaitCursor;
            bool ok;
            try { ok = RequestForm.SendRequest(line, out reply); }
            finally { Cursor = Cursors.Default; }
            if (reply.StartsWith("OK ", StringComparison.Ordinal) || reply.StartsWith("NO ", StringComparison.Ordinal)) reply = reply.Substring(3);
            if (!ok) { MessageBox.Show(this, reply, "Not saved", MessageBoxButtons.OK, MessageBoxIcon.Warning); return; }
            Reply = reply;
            DialogResult = DialogResult.OK;
            Close();
        }
    }

    // A 7 x 48 grid of half-hours (rows Sun..Sat). Click or drag to block (red) or free; cells in Fixed
    // (a locked blockset's blocked slots) can't be freed and are drawn darker.
    sealed class WeekGrid : Control
    {
        const int LeftPad = 40, TopPad = 18, CellW = 13, CellH = 21;
        public const int WidthNeeded = LeftPad + 48 * CellW + 2, HeightNeeded = TopPad + 7 * CellH + 2;
        public readonly ulong[] Days = new ulong[7];
        public readonly ulong[] Fixed = new ulong[7];
        public event EventHandler Changed;
        bool _drag, _paintOn;
        static readonly string[] Names = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };

        public WeekGrid()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            BackColor = SystemColors.Window;
        }

        public bool IsOn(int d, int i) { return ((Days[d] >> i) & 1UL) != 0; }
        public bool SetSlot(int d, int i, bool on)
        {
            if (d < 0 || d > 6 || i < 0 || i >= 48) return false;
            ulong bit = 1UL << i;
            if (!on && (Fixed[d] & bit) != 0) return false;          // locked: can't be freed
            ulong old = Days[d];
            Days[d] = on ? (old | bit) : (old & ~bit);
            return old != Days[d];
        }

        int Hit(Point p)
        {
            int i = (p.X - LeftPad) / CellW, d = (p.Y - TopPad) / CellH;
            if (p.X < LeftPad || p.Y < TopPad || i < 0 || i >= 48 || d < 0 || d >= 7) return -1;
            return d * 48 + i;
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
            int c = Hit(e.Location);
            if (c < 0 || e.Button != MouseButtons.Left) return;
            _drag = true;
            _paintOn = !IsOn(c / 48, c % 48);
            Apply(c);
        }
        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);
            if (!_drag) return;
            int c = Hit(e.Location);
            if (c >= 0) Apply(c);
        }
        protected override void OnMouseUp(MouseEventArgs e) { base.OnMouseUp(e); _drag = false; }
        void Apply(int c)
        {
            if (SetSlot(c / 48, c % 48, _paintOn))
            {
                Invalidate(new Rectangle(LeftPad + (c % 48) * CellW, TopPad + (c / 48) * CellH, CellW + 1, CellH + 1));
                if (Changed != null) Changed(this, EventArgs.Empty);
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.Clear(BackColor);
            using (Font f = new Font("Segoe UI", 7.5F))
            using (SolidBrush on = new SolidBrush(Color.FromArgb(214, 60, 60)))
            using (SolidBrush fixedOn = new SolidBrush(Color.FromArgb(128, 24, 24)))
            using (SolidBrush alt = new SolidBrush(Color.FromArgb(244, 244, 244)))
            using (Pen thin = new Pen(Color.FromArgb(222, 222, 222)))
            using (Pen hour = new Pen(Color.FromArgb(170, 170, 170)))
            using (Pen six = new Pen(Color.FromArgb(90, 90, 90)))
            {
                for (int h = 0; h < 24; h += 2)
                    g.DrawString(h.ToString("00", CultureInfo.InvariantCulture), f, SystemBrushes.GrayText, LeftPad + h * 2 * CellW - 3, 2);
                for (int d = 0; d < 7; d++)
                {
                    g.DrawString(Names[d], f, SystemBrushes.ControlText, 4, TopPad + d * CellH + 4);
                    for (int i = 0; i < 48; i++)
                    {
                        Rectangle r = new Rectangle(LeftPad + i * CellW, TopPad + d * CellH, CellW, CellH);
                        if (((Fixed[d] >> i) & 1UL) != 0) g.FillRectangle(fixedOn, r);
                        else if (IsOn(d, i)) g.FillRectangle(on, r);
                        else if ((i / 2) % 2 == 1) g.FillRectangle(alt, r);
                    }
                }
                int right = LeftPad + 48 * CellW, bottom = TopPad + 7 * CellH;
                for (int i = 0; i <= 48; i++)
                    g.DrawLine(i % 12 == 0 ? six : (i % 2 == 0 ? hour : thin), LeftPad + i * CellW, TopPad, LeftPad + i * CellW, bottom);
                for (int d = 0; d <= 7; d++) g.DrawLine(hour, LeftPad, TopPad + d * CellH, right, TopPad + d * CellH);
            }
        }
    }
}
