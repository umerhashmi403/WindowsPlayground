/*
 * CTBlocksets  --  shared blockset logic for CTEnforcer, CTRequest and CTTitleAgent
 * ==========================================================================
 * Compiled INTO each of the three programs (one more file on each csc line), so
 * the service, the request window and the title agent use the very same rules.
 *
 * A blockset (made by ANY account from the request window, for UserA and/or UserB):
 *   - targets: programs (file name "steam.exe" or full path), window-title patterns
 *     (* and ? wildcards) and websites (Edge URLBlocklist filters);
 *   - Kind "weekly": a 7-day grid of half-hour slots (on = blocked) and a LOCK-UNTIL
 *     date. While locked, a change is accepted only if it is at least as strict
 *     (CheckStricter); after the date anyone may change or delete it; before it only
 *     an administrator can unlock it (elevated CTRequest);
 *   - Kind "once": starts in x minutes, lasts y minutes; locked until it ends, so it
 *     can't be cancelled or shortened, not even before it starts.
 * Stored as ONE JSON string value per blockset under HKLM\SOFTWARE\CTEnforcer\Blocksets
 * (admin-write only; Users read), so a reader never sees half of an edit.
 *
 * PROTECTION (IsProtected): a blockset never stops a program, or closes a window of a
 * program, that runs at HIGH integrity or above, is Windows' own (under %SystemRoot%, outside
 * the folders users can write to, owned by TrustedInstaller/SYSTEM/Administrators), has a path
 * or integrity that can't be read, is one of CTEnforcer's or Cold Turkey's programs where they
 * are installed, or lives in a protected folder (CTEnforcer's and Cold Turkey's install folders
 * always; more from policy.json Blocksets.ProtectedFolders). Otherwise a blockset -- which any
 * standard account can make -- would be a way to stop the other self-binding tools.
 *
 * Also here: PauseShorten, the rule for a pause that was shortened (used by the service and the window).
 *
 * BUILD: C# 5 only (in-box v4.0.30319 csc): no ?. , no $"" , no exception filters.
 */

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Web.Script.Serialization;
using Microsoft.Win32;

namespace CTEnforcerShared
{
    // One blockset. Public properties so JavaScriptSerializer stores and reads it.
    public sealed class Blockset
    {
        public string   Id { get; set; }            // "B<created FILETIME>"
        public int      Rev { get; set; }           // +1 on every saved change (stale edits are refused)
        public string   Name { get; set; }
        public string[] Users { get; set; }
        public string[] Apps { get; set; }
        public string[] Titles { get; set; }
        public string[] Sites { get; set; }
        public string   Kind { get; set; }          // "weekly" | "once"
        public string   Week { get; set; }          // weekly: 7 groups of 12 hex digits (Sun..Sat), ';'-separated; bit i = half-hour slot i
        public long     StartUtc { get; set; }      // once: FILETIME UTC
        public long     EndUtc { get; set; }        // once: FILETIME UTC (exclusive)
        public long     LockUntilUtc { get; set; }  // weekly: chosen (0 = not locked); once: = EndUtc
        public string   CreatedBy { get; set; }
        public long     CreatedUtc { get; set; }
        public string   ChangedBy { get; set; }
        public long     ChangedUtc { get; set; }
        // Who added each item FOR EACH ACCOUNT ("<account>:" + "a:"/"t:"/"s:" + the item as compared), kept by the
        // service: each account's share of an account's limits counts the items IT added for that account, whichever
        // blockset they are in -- so adding an account to someone else's blockset charges its items to the one who
        // added the account. (Keys without "<account>:" are from 4 Dec and are still read.)
        public Dictionary<string, string> AddedBy { get; set; }
        // The revision at which the current, unbroken lock began (0 = not locked, or not known). While locked a
        // blockset only gets stricter, so an administrator's approval of any revision since then still applies.
        public int LockedFromRev { get; set; }
    }

    // What the window sends to save a blockset (new: Id empty).
    public sealed class BlocksetEdit
    {
        public string   Id { get; set; }
        public int      Rev { get; set; }
        public string   Name { get; set; }
        public string[] Users { get; set; }
        public string[] Apps { get; set; }
        public string[] Titles { get; set; }
        public string[] Sites { get; set; }
        public string   Kind { get; set; }
        public string   Week { get; set; }
        public int      StartInMinutes { get; set; } // once, new only
        public int      Minutes { get; set; }        // once, new only
        public long     LockUntilUtc { get; set; }   // weekly
    }

    // An admin-set pause that an account has SHORTENED (2026-12-25). The admin's record (State) is never rewritten:
    // the earlier end is a separate value next to it, EndBy = "<that exact State>|<FILETIME>". The service and the
    // window both take whichever end comes first, so
    //   - an earlier end can only shorten the pause it was made for, never lengthen one;
    //   - a new pause (a different State) is untouched by an old EndBy, whatever order the writes land in;
    //   - the clock guard's mark (Seen), which is tied to the same State, carries on.
    public static class PauseShorten
    {
        public const string ValueName = "EndBy";
        public static string Format(string state, long endFt) { return state + "|" + endFt.ToString(CultureInfo.InvariantCulture); }

        // The end EndBy sets for the pause 'state': long.MaxValue = not shortened (no EndBy, or one made for another
        // pause); 0 = made for this pause but unreadable, which counts as over.
        public static long EndFor(string state, object endBy)
        {
            string v = endBy as string;
            if (v == null || string.IsNullOrEmpty(state) || !v.StartsWith(state + "|", StringComparison.Ordinal)) return long.MaxValue;
            long ft;
            return (long.TryParse(v.Substring(state.Length + 1), NumberStyles.None, CultureInfo.InvariantCulture, out ft) && ft > 0) ? ft : 0;
        }
    }

    public static class BlocksetLogic
    {
        public const string RegKey   = @"SOFTWARE\CTEnforcer\Blocksets";
        public const int    Slots    = 48;           // half-hours in a day
        public const int    MaxItems = 100, MaxNameLen = 60, MaxPathLen = 260, MaxPatternLen = 200;
        public const int    MaxTextPerBlockset = 40000;   // all items of one blockset together, in characters
        public const int    MaxStoredJson = 250000;       // a save whose stored form would be longer is refused (FromJson reads up to 1,000,000)
        public const int    KeepEndedDays = 30;      // a "once" blockset is removed 30 days after it ends
        const ulong DayMask = (1UL << Slots) - 1;

        // ------------------------------- week grid -------------------------------
        public static bool TryParseWeek(string s, out ulong[] days)
        {
            days = null;
            if (string.IsNullOrEmpty(s) || s.Length != 7 * 12 + 6) return false;
            string[] f = s.Split(';');
            if (f.Length != 7) return false;
            ulong[] d = new ulong[7];
            for (int i = 0; i < 7; i++)
            {
                if (f[i].Length != 12) return false;
                ulong v;
                if (!ulong.TryParse(f[i], NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out v)) return false;
                if ((v & ~DayMask) != 0) return false;
                d[i] = v;
            }
            days = d;
            return true;
        }

        public static string FormatWeek(ulong[] days)
        {
            StringBuilder sb = new StringBuilder();
            for (int i = 0; i < 7; i++)
            {
                if (i > 0) sb.Append(';');
                sb.Append(((days != null && i < days.Length) ? (days[i] & DayMask) : 0UL).ToString("X12", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        public static int SlotOf(DateTime local) { return local.Hour * 2 + (local.Minute >= 30 ? 1 : 0); }

        // Is the blockset in force at this moment? (weekly: local-time slot; once: UTC range)
        public static bool ActiveAt(Blockset b, DateTime local, long utcFt)
        {
            if (b == null) return false;
            if (b.Kind == "once") return b.StartUtc > 0 && b.StartUtc <= utcFt && utcFt < b.EndUtc;
            if (b.Kind != "weekly") return false;
            ulong[] days;
            if (!TryParseWeek(b.Week, out days)) return false;
            return ((days[(int)local.DayOfWeek] >> SlotOf(local)) & 1UL) != 0;
        }

        public static bool IsLocked(Blockset b, long utcFt) { return b != null && utcFt < b.LockUntilUtc; }

        // "Mon 09:00-12:00, 13:30-17:00; Tue ..." (days with nothing blocked are left out)
        public static string DescribeWeek(string week)
        {
            ulong[] days;
            if (!TryParseWeek(week, out days)) return "(unreadable schedule)";
            string[] names = { "Sun", "Mon", "Tue", "Wed", "Thu", "Fri", "Sat" };
            List<string> parts = new List<string>();
            for (int d = 0; d < 7; d++)
            {
                List<string> ranges = new List<string>();
                int s = -1;
                for (int i = 0; i <= Slots; i++)
                {
                    bool on = i < Slots && ((days[d] >> i) & 1UL) != 0;
                    if (on && s < 0) s = i;
                    if (!on && s >= 0) { ranges.Add(SlotTime(s) + "-" + SlotTime(i)); s = -1; }
                }
                if (ranges.Count > 0) parts.Add(names[d] + " " + string.Join(", ", ranges.ToArray()));
            }
            return parts.Count == 0 ? "never" : string.Join("; ", parts.ToArray());
        }
        static string SlotTime(int i) { return (i == Slots) ? "24:00" : ((i / 2).ToString("00") + ":" + (i % 2 == 0 ? "00" : "30")); }

        // ------------------------------- storage -------------------------------
        public static Blockset FromJson(string json)
        {
            if (string.IsNullOrEmpty(json) || json.Length > 1000000) return null;
            Blockset b;
            try { b = new JavaScriptSerializer().Deserialize<Blockset>(json); } catch { return null; }
            return Sanitize(b);
        }

        // Make a stored blockset safe to use: no null lists or null items, a known kind. Null if unusable.
        // (A value an administrator edited by hand must never make enforcement throw.)
        public static Blockset Sanitize(Blockset b)
        {
            if (b == null || (b.Kind != "weekly" && b.Kind != "once")) return null;   // (the caller checks the Id)
            b.Users = NoNulls(b.Users); b.Apps = NoNulls(b.Apps); b.Titles = NoNulls(b.Titles); b.Sites = NoNulls(b.Sites);
            if (b.Name == null) b.Name = b.Id ?? "";
            return b;
        }
        static string[] NoNulls(string[] a)
        {
            List<string> r = new List<string>();
            if (a != null) foreach (string x in a) if (!string.IsNullOrEmpty(x)) r.Add(x);
            return r.ToArray();
        }
        public static string ToJson(Blockset b) { return new JavaScriptSerializer().Serialize(b); }

        // Every readable blockset (malformed values are skipped). Throws if the key can't be read.
        public static List<Blockset> ReadAll()
        {
            List<Blockset> r = new List<Blockset>();
            using (RegistryKey k = Registry.LocalMachine.OpenSubKey(RegKey, false))
            {
                if (k == null) return r;
                foreach (string n in k.GetValueNames())
                {
                    Blockset b = FromJson(k.GetValue(n) as string);
                    if (b != null && b.Id == n) r.Add(b);
                }
            }
            r.Sort(delegate(Blockset x, Blockset y) { return string.CompareOrdinal(x.Id, y.Id); });
            return r;
        }

        // ------------------------------- validation -------------------------------
        // No control or invisible formatting characters (bidi overrides, zero-width marks, line/paragraph
        // separators) and no broken surrogate pairs: what is shown must be what is stored.
        // Whole characters are judged (a pair of surrogates is one character), so characters outside the basic plane
        // -- invisible tag characters, private-use planes, unassigned code points -- are checked like the rest.
        // Refused: control, format, line/paragraph separators, private use, unassigned, broken surrogate pairs, and
        // a few characters that draw as nothing (Hangul fillers, the blank Braille pattern, the grapheme joiner).
        static bool Printable(string s)
        {
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (char.IsHighSurrogate(c)) { if (i + 1 >= s.Length || !char.IsLowSurrogate(s[i + 1])) return false; }
                else if (char.IsLowSurrogate(c)) return false;
                UnicodeCategory k = CharUnicodeInfo.GetUnicodeCategory(s, i);
                if (k == UnicodeCategory.Control || k == UnicodeCategory.Format || k == UnicodeCategory.LineSeparator
                    || k == UnicodeCategory.ParagraphSeparator || k == UnicodeCategory.PrivateUse || k == UnicodeCategory.OtherNotAssigned
                    || k == UnicodeCategory.Surrogate) return false;
                if (c == '\u115F' || c == '\u1160' || c == '\u3164' || c == '\uFFA0' || c == '\u2800' || c == '\u034F') return false;
                if ((c >= '\u180B' && c <= '\u180D') || c == '\u17B4' || c == '\u17B5' || (c >= '\uFE00' && c <= '\uFE0E')) return false;
                if (c == '\uFE0F' && (i == 0 || s[i - 1] < 0x80)) return false;          // emoji style: only after a non-ASCII character
                if (c == '\uDB40' && i + 1 < s.Length && s[i + 1] >= '\uDD00' && s[i + 1] <= '\uDDEF') return false;   // U+E0100-E01EF
                if (char.IsHighSurrogate(c)) i++;
            }
            return true;
        }

        // Titles and websites are compared the way they are matched: lowercased (invariant), then exactly. Programs
        // and accounts are compared like Windows compares file and account names (ignoring case).
        public static string Fold(string s) { return (s == null) ? null : s.ToLowerInvariant(); }
        public sealed class FoldComparer : IEqualityComparer<string>
        {
            public bool Equals(string a, string b) { return string.Equals(Fold(a), Fold(b), StringComparison.Ordinal); }
            public int GetHashCode(string s) { return (s == null) ? 0 : Fold(s).GetHashCode(); }
        }
        public static readonly FoldComparer Folded = new FoldComparer();

        // Websites are compared the way Edge matches its URL filters ([scheme://][.]host[:port][/path][@query]):
        // scheme and host ignore case, the path and query don't. So "youtube.com/@Channel" and "youtube.com/@channel"
        // are different entries.
        public static string SiteKey(string s)
        {
            if (s == null) return null;
            int start = 0, colon = s.IndexOf(':');
            if (colon > 0 && colon + 2 < s.Length && s[colon + 1] == '/' && s[colon + 2] == '/' && IsScheme(s, colon)) start = colon + 3;
            int cut = s.IndexOfAny(new[] { '/', '\\', '?', '#', '@' }, start);
            return (cut < 0) ? AsciiLower(s) : AsciiLower(s.Substring(0, cut)) + s.Substring(cut);
        }
        // Only A-Z: a letter that merely lowercases to an ASCII one (such as the Kelvin sign) is a different entry.
        static string AsciiLower(string s)
        {
            StringBuilder sb = new StringBuilder(s.Length);
            foreach (char c in s) sb.Append((c >= 'A' && c <= 'Z') ? (char)(c + 32) : c);
            return sb.ToString();
        }
        // s[0..end) is a URL scheme: a letter, then letters, digits, '+', '-' or '.'.
        static bool IsScheme(string s, int end)
        {
            for (int i = 0; i < end; i++)
            {
                char c = s[i];
                bool letter = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z');
                if (i == 0 ? !letter : !(letter || (c >= '0' && c <= '9') || c == '+' || c == '-' || c == '.')) return false;
            }
            return end > 0;
        }
        public sealed class SiteComparer : IEqualityComparer<string>
        {
            public bool Equals(string a, string b) { return string.Equals(SiteKey(a), SiteKey(b), StringComparison.Ordinal); }
            public int GetHashCode(string s) { return (s == null) ? 0 : SiteKey(s).GetHashCode(); }
        }
        public static readonly SiteComparer Sites = new SiteComparer();

        // Clean a list: trim, drop empties, refuse bad items, de-duplicate (case-insensitive). err set on failure.
        static string[] CleanList(string[] items, string what, int maxLen, Func<string, string> check, IEqualityComparer<string> same, out string err)
        {
            err = null;
            List<string> r = new List<string>();
            if (items == null) return r.ToArray();
            foreach (string raw in items)
            {
                if (raw == null) continue;
                string s = raw.Trim();
                if (s.Length == 0) continue;
                if (s.Length > maxLen || !Printable(s)) { err = what + " \"" + Short(s) + "\" is too long or has odd characters."; return null; }
                string why = (check != null) ? check(s) : null;
                if (why != null) { err = what + " \"" + Short(s) + "\": " + why; return null; }
                bool dup = false;
                foreach (string x in r) if (same.Equals(x, s)) { dup = true; break; }
                if (!dup) r.Add(s);
            }
            if (r.Count > MaxItems) { err = "At most " + MaxItems + " " + what.ToLowerInvariant() + " entries."; return null; }
            return r.ToArray();
        }
        static string Short(string s) { return s.Length > 40 ? s.Substring(0, 40) + "..." : s; }

        static string CheckApp(string s)
        {
            if (s.IndexOfAny(new[] { '*', '?', '"', '<', '>', '|' }) >= 0) return "no wildcards or quotes.";
            if (!s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) return "must end in .exe.";
            if (s.IndexOf('/') >= 0) return "use \\ in paths.";
            bool path = s.IndexOf('\\') >= 0;
            if (path && !(s.Length > 3 && char.IsLetter(s[0]) && s[1] == ':' && s[2] == '\\')) return "a path must be a full path like C:\\Program Files\\...\\app.exe.";
            if (path && s.IndexOf("\\..", StringComparison.Ordinal) >= 0) return "no \\.. in paths.";
            return null;
        }
        // Quotation marks, including the curly and full-width look-alikes: names and items are shown in quotes, so a
        // quote inside one could make a list read as something it isn't.
        static bool HasQuote(string s) { return s.IndexOfAny(new[] { '"', '\u201C', '\u201D', '\u201E', '\u201F', '\u2033', '\u2036', '\uFF02', '\u301D', '\u301E', '\u301F' }) >= 0; }

        static string CheckTitle(string s)
        {
            if (HasQuote(s)) return "no quotation marks.";
            int literal = 0;
            foreach (char c in s) if (c != '*' && c != '?' && !char.IsWhiteSpace(c)) literal++;
            return literal < 2 ? "needs at least 2 ordinary characters (a pattern of only * would match every window)." : null;
        }
        static string CheckSite(string s)
        {
            foreach (char c in s) if (char.IsWhiteSpace(c)) return "no spaces.";
            if (HasQuote(s)) return "no quotation marks.";
            return null;
        }

        // Normalise and validate. 'targetable' = accounts a blockset may name (policy). Returns null or a reason.
        public static string Normalize(Blockset b, string[] targetable)
        {
            if (b == null) return "Nothing to save.";
            string n = (b.Name ?? "").Trim();
            if (n.Length == 0) return "Give the blockset a name.";
            if (n.Length > MaxNameLen || !Printable(n)) return "The name is too long or has odd characters.";
            if (HasQuote(s: n)) return "The name can't contain quotation marks.";
            b.Name = n;
            List<string> users = new List<string>();
            if (b.Users != null)
                foreach (string u in b.Users)
                {
                    string canon = null;
                    if (targetable != null)
                        foreach (string t in targetable)
                            if (!string.IsNullOrEmpty(t) && string.Equals(t, (u ?? "").Trim(), StringComparison.OrdinalIgnoreCase)) { canon = t; break; }
                    if (canon == null) return "\"" + Short(u ?? "") + "\" isn't an account blocksets can apply to.";
                    if (!users.Contains(canon)) users.Add(canon);
                }
            if (users.Count == 0) return "Pick at least one account.";
            b.Users = users.ToArray();
            string err;
            b.Apps = CleanList(b.Apps, "Program", MaxPathLen, CheckApp, StringComparer.OrdinalIgnoreCase, out err); if (err != null) return err;
            b.Titles = CleanList(b.Titles, "Title", MaxPatternLen, CheckTitle, Folded, out err);                 if (err != null) return err;
            b.Sites = CleanList(b.Sites, "Website", MaxPatternLen, CheckSite, Sites, out err);                    if (err != null) return err;
            if (b.Apps.Length + b.Titles.Length + b.Sites.Length == 0) return "Add at least one program, window title or website.";
            int text = 0;
            foreach (string x in b.Apps) text += x.Length;
            foreach (string x in b.Titles) text += x.Length;
            foreach (string x in b.Sites) text += x.Length;
            if (text > MaxTextPerBlockset) return "That's too much text for one blockset. Split it into two.";
            if (b.Kind == "weekly")
            {
                ulong[] days;
                if (!TryParseWeek(b.Week, out days)) return "The schedule is unreadable.";
                bool any = false;
                foreach (ulong d in days) if (d != 0) any = true;
                if (!any) return "Mark at least one blocked half-hour in the schedule.";
                b.Week = FormatWeek(days);
            }
            else if (b.Kind == "once")
            {
                if (b.StartUtc <= 0 || b.EndUtc <= b.StartUtc) return "The time range is invalid.";
                b.Week = null;
            }
            else return "Unknown kind of blockset.";
            return null;
        }

        // Is 'nb' at least as strict as 'ob'? null if yes, else what would loosen it.
        public static string CheckStricter(Blockset ob, Blockset nb)
        {
            if (ob.Kind != nb.Kind) return "the kind of blockset can't change";
            if (!string.Equals((ob.Name ?? "").Trim(), (nb.Name ?? "").Trim(), StringComparison.Ordinal)) return "the name can't change";
            foreach (string u in Arr(ob.Users))  if (!Has(nb.Users, u))  return "account " + u + " can't be removed";
            foreach (string a in Arr(ob.Apps))   if (!Has(nb.Apps, a))   return "program " + Short(a) + " can't be removed";
            foreach (string t in Arr(ob.Titles)) if (!HasFolded(nb.Titles, t)) return "title " + Short(t) + " can't be removed";
            foreach (string s in Arr(ob.Sites))  if (!HasSite(nb.Sites, s))    return "website " + Short(s) + " can't be removed";
            if (ob.Kind == "weekly")
            {
                ulong[] od, nd;
                if (!TryParseWeek(ob.Week, out od) || !TryParseWeek(nb.Week, out nd)) return "the schedule is unreadable";
                for (int i = 0; i < 7; i++) if ((nd[i] & od[i]) != od[i]) return "blocked half-hours can't be unblocked";
            }
            else if (nb.StartUtc != ob.StartUtc || nb.EndUtc != ob.EndUtc) return "the time range can't change";
            if (nb.LockUntilUtc < ob.LockUntilUtc) return "the lock can't end sooner";
            return null;
        }
        static string[] Arr(string[] a) { return a ?? new string[0]; }
        public static bool Has(string[] list, string x)
        {
            if (list == null) return false;
            foreach (string s in list) if (string.Equals(s, x, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        public static string AttrKey(string account, char kind, string item)
        {
            return (account ?? "").ToLowerInvariant() + ":" + ItemKey(kind, item);
        }
        // Does an unlock approved for revision 'rev' still apply? Yes if nothing changed since, or if every change
        // since was made while the blockset stayed locked (and so could only make it stricter).
        public static bool UnlockRevisionOk(Blockset b, int rev)
        {
            return b != null && (b.Rev == rev || (b.LockedFromRev > 0 && rev >= b.LockedFromRev && rev < b.Rev));
        }
        public static string ItemKey(char kind, string item)
        {
            if (item == null) return null;
            if (kind == 'a') return "a:" + item.ToUpperInvariant();
            if (kind == 't') return "t:" + Fold(item);
            return "s:" + SiteKey(item);
        }
        public static bool HasSite(string[] list, string x)
        {
            if (list == null) return false;
            foreach (string s in list) if (Sites.Equals(s, x)) return true;
            return false;
        }
        public static bool HasFolded(string[] list, string x)
        {
            if (list == null) return false;
            foreach (string s in list) if (Folded.Equals(s, x)) return true;
            return false;
        }

        // ------------------------------- matching -------------------------------
        // entry "steam.exe" matches by file name; "C:\...\x.exe" by full path (both case-insensitive).
        public static bool AppMatches(string entry, string path, string name)
        {
            if (string.IsNullOrEmpty(entry)) return false;
            if (entry.IndexOf('\\') >= 0) return path != null && string.Equals(path, entry, StringComparison.OrdinalIgnoreCase);
            return name != null && string.Equals(name, entry, StringComparison.OrdinalIgnoreCase);
        }

        // case-insensitive glob (* and ?) with linear backtracking (same as CTTitleAgent's)
        public static bool GlobMatch(string text, string pat)
        {
            if (text == null || pat == null) return false;
            return GlobMatchFolded(text.ToLowerInvariant(), pat.ToLowerInvariant());
        }
        // The same, for text and pattern already lowercased (invariant) -- the title agent folds each once.
        public static bool GlobMatchFolded(string t, string p)
        {
            if (t == null || p == null) return false;
            int ti = 0, pi = 0, star = -1, mark = 0;
            while (ti < t.Length)
            {
                if (pi < p.Length && (p[pi] == '?' || p[pi] == t[ti])) { ti++; pi++; }
                else if (pi < p.Length && p[pi] == '*') { star = pi++; mark = ti; }
                else if (star != -1) { pi = star + 1; ti = ++mark; }
                else return false;
            }
            while (pi < p.Length && p[pi] == '*') pi++;
            return pi == p.Length;
        }

        // ------------------------------- protection -------------------------------
        public const int HighIntegrity = 0x3000;
        // What a fileOwnerSid lookup answers while the owner isn't known yet (it is read off the enforcement pass,
        // because opening a file can be made to wait). Counts as protected.
        public const string OwnerPending = "?";

        // Programs a blockset never touches, protected only where they are really installed (a renamed copy
        // somewhere else gets no protection): CTEnforcer's own programs and Cold Turkey Blocker's (its helper runs
        // as the user; stopping or closing it would end Cold Turkey's enforcement).
        static readonly string[] ProtectedNames = {
            "ctenforcer.exe", "ctrequest.exe", "cttitleagent.exe",
            "servicehub.helper.exe", "servicehub.power.exe", "cold turkey blocker.exe", "ctserviceinstaller.exe", "cthostinstaller.exe"
        };
        static readonly string[] ProgramFilesDirs = { @"C:\Program Files", @"C:\Program Files (x86)" };

        // Folders whose programs a blockset never touches, whatever policy.json says.
        public static readonly string[] DefaultProtectedFolders = {
            @"C:\Program Files\CTEnforcer", @"C:\Program Files\Cold Turkey", @"C:\Program Files (x86)\Cold Turkey"
        };

        // Folders under %SystemRoot% that a standard account can write to (and so could run its own copy of a
        // program from): being there is no sign of a Windows program.
        static readonly string[] WritableUnderWindows = {
            @"Temp", @"Tasks", @"tracing", @"Registration\CRMLog", @"PLA", @"ServiceProfiles", @"Debug",
            @"System32\Tasks", @"System32\Tasks_Migrated", @"System32\spool", @"System32\com\dmp", @"System32\FxsTmp",
            @"System32\Microsoft\Crypto\RSA\MachineKeys", @"System32\LogFiles",
            @"SysWOW64\Tasks", @"SysWOW64\com\dmp", @"SysWOW64\FxsTmp"
        };
        // Owners that mark a genuine Windows file: TrustedInstaller, SYSTEM, Administrators.
        static readonly string[] SystemOwners = {
            "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464", "S-1-5-18", "S-1-5-32-544"
        };

        // True = a blockset must leave this process alone.
        //   integrityRid < 0 means "couldn't be read" (=> protected).
        //   extraFolders: policy.json Blocksets.ProtectedFolders (may be null).
        //   fileOwnerSid: returns the owner SID of a file, or null if it can't be read (may be null => not asked).
        // Under %SystemRoot%: protected, except in a folder standard accounts can write to, or when the file's owner
        // can be read and is not TrustedInstaller/SYSTEM/Administrators (a file a user put there).
        public static bool IsProtected(string path, string name, int integrityRid, string windowsDir, string[] extraFolders,
                                       Func<string, string> fileOwnerSid)
        {
            if (integrityRid < 0 || integrityRid >= HighIntegrity) return true;      // elevated / system, or unknown
            if (string.IsNullOrEmpty(path)) return true;                             // can't place it => leave it
            // Callers pass the path already in its full long form (resolved through an attribute-only handle, which
            // can't be made to wait); expanding it here would list folders, which might.
            int cut = path.LastIndexOf('\\');
            string leaf = (cut >= 0) ? path.Substring(cut + 1) : path;
            bool inProgramFiles = false;
            foreach (string pf in ProgramFilesDirs) if (UnderFolder(path, pf)) inProgramFiles = true;
            if (inProgramFiles)
            {
                foreach (string c in ProtectedNames) if (string.Equals(leaf, c, StringComparison.OrdinalIgnoreCase)) return true;
                if (leaf.StartsWith("ctmsghost", StringComparison.OrdinalIgnoreCase)) return true;   // Cold Turkey's browser hosts
            }
            foreach (string f in DefaultProtectedFolders) if (UnderFolder(path, f)) return true;
            if (extraFolders != null) foreach (string f in extraFolders) if (UnderFolder(path, f)) return true;
            if (UnderFolder(path, windowsDir))
            {
                string root = windowsDir.Trim().TrimEnd('\\');
                foreach (string w in WritableUnderWindows) if (UnderFolder(path, root + "\\" + w)) return false;
                if (fileOwnerSid == null) return true;                               // not asked (tests, callers without a lookup)
                string owner = fileOwnerSid(path);
                if (string.Equals(owner, OwnerPending, StringComparison.Ordinal)) return true;   // not known yet: leave it alone
                // Windows' own files let everyone read their owner; one that doesn't had its permissions changed by its
                // (user) owner, so an unreadable owner counts as a user's file.
                if (owner == null) return false;
                foreach (string o in SystemOwners) if (string.Equals(owner, o, StringComparison.OrdinalIgnoreCase)) return true;
                return false;                                                        // a user's own file under C:\Windows
            }
            return false;
        }

        static bool UnderFolder(string path, string folder)
        {
            if (string.IsNullOrEmpty(path) || string.IsNullOrEmpty(folder) || folder.Trim().Length < 4) return false;   // "C:\" or junk never protects everything
            return path.StartsWith(folder.Trim().TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
        }

        // Owner SID of a file, or null. (Used for files under %SystemRoot% only.)
        public static string FileOwnerSid(string path)
        {
            try
            {
                System.Security.AccessControl.FileSecurity fs = System.IO.File.GetAccessControl(path, System.Security.AccessControl.AccessControlSections.Owner);
                System.Security.Principal.IdentityReference o = fs.GetOwner(typeof(System.Security.Principal.SecurityIdentifier));
                return (o == null) ? null : o.Value;
            }
            catch { return null; }
        }
    }
}
