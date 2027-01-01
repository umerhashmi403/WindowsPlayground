// T15: the fixes from the 2026-12-13 review that can be exercised off Windows.
// Run in a scratch directory with MONO_REGISTRY_PATH set to an empty folder; args: policy.json
extern alias ui;
extern alias agent;
using System; using System.IO; using System.Text; using System.Reflection; using System.Collections.Generic;
using System.Diagnostics; using System.Threading;
using System.Web.Script.Serialization; using Microsoft.Win32;
using CTEnforcerShared;
static class T15 {
  static int pass=0, fail=0;
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
  const BindingFlags I = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  static string[] A(params string[] s){ return s; }
  static string Week(){ return BlocksetLogic.FormatWeek(new ulong[]{1,1,1,1,1,1,1}); }
  static Blockset W(string name, string[] users, string[] apps, string[] titles, string[] sites){ Blockset b = new Blockset(); b.Name=name; b.Kind="weekly"; b.Week=Week(); b.Users=users; b.Apps=apps; b.Titles=titles; b.Sites=sites; return b; }
  static string Line(BlocksetEdit e){ return "BLOCKSET-SAVE " + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(e))); }
  static BlocksetEdit E(string name, string[] users, string[] titles, long lockFt){ BlocksetEdit e = new BlocksetEdit(); e.Name=name; e.Users=users; e.Titles=titles; e.Kind="weekly"; e.Week=Week(); e.LockUntilUtc=lockFt; return e; }
  static BlocksetEdit EditOf(Blockset b){ BlocksetEdit e = new BlocksetEdit(); e.Id=b.Id; e.Rev=b.Rev; e.Name=b.Name; e.Users=b.Users; e.Apps=b.Apps; e.Titles=b.Titles; e.Sites=b.Sites; e.Kind=b.Kind; e.Week=b.Week; e.LockUntilUtc=b.LockUntilUtc; return e; }
  static Blockset Named(string n){ foreach (Blockset b in BlocksetLogic.ReadAll()) if (b.Name == n) return b; return null; }
  static void ClearLedger(){ using (RegistryKey k = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\CTEnforcer\Blocksets")) foreach (string vn in k.GetValueNames()) k.DeleteValue(vn); }

  static void Main(string[] args){
    var pol = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0]));
    string[] acc = pol.Blocksets.Users;
    object svc = Activator.CreateInstance(Svc);
    Func<string,string,string> H = delegate(string sid, string line){ return (string)Svc.GetMethod("HandleRequest", I).Invoke(svc, new object[]{ pol, sid, line }); };
    Func<string,string> HA = delegate(string line){ return (string)Svc.GetMethod("HandleRequestFrom", I).Invoke(svc, new object[]{ pol, "S-1-5-21-1-2-3-500", line, true }); };
    string u1 = "S-1-5-21-1-2-3-1001", u2 = "S-1-5-21-1-2-3-1002";
    long lk = DateTime.UtcNow.AddDays(3).ToFileTimeUtc();

    Console.WriteLine("== owner lookups never wait on the enforcement pass ==");
    MethodInfo oc = Svc.GetMethod("OwnerCached", F);
    string probe = Path.GetFullPath("owner-probe.txt"); File.WriteAllText(probe, "x");
    Stopwatch sw = Stopwatch.StartNew(); string first = (string)oc.Invoke(null, new object[]{ probe }); long ms = sw.ElapsedMilliseconds;
    C("the first lookup answers at once with 'not known yet' (" + ms + " ms)", first == BlocksetLogic.OwnerPending && ms < 100);
    string later = first; for (int i = 0; i < 40 && later == BlocksetLogic.OwnerPending; i++) { Thread.Sleep(50); later = (string)oc.Invoke(null, new object[]{ probe }); }
    C("... and the answer arrives from the owner thread shortly after", later != BlocksetLogic.OwnerPending);
    Func<string,string> pending = delegate(string p){ return BlocksetLogic.OwnerPending; };
    C("a program under the Windows folder whose owner isn't known yet is left alone", BlocksetLogic.IsProtected(@"C:\Windows\System32\choice.exe", "choice.exe", 0x2000, @"C:\Windows", null, pending));
    Func<string,string> unreadable = delegate(string p){ return null; };
    C("... while an unreadable owner still counts as a user's file", !BlocksetLogic.IsProtected(@"C:\Windows\System32\x.exe", "x.exe", 0x2000, @"C:\Windows", null, unreadable));
    FieldInfo ra = Svc.GetField("_resumedAt", I);
    C("the watchdog's resume time is 64-bit (no wraparound after 24.9 days)", ra != null && ra.FieldType == typeof(long));

    Console.WriteLine("== the log can't be given extra lines ==");
    string safe = (string)Svc.GetMethod("LogSafe", F).Invoke(null, new object[]{ "refused \"x\nFAKE: line\u2028y\u200Bz\u0085" });
    C("line breaks, separators, format and C1 control characters are escaped (" + safe + ")", safe.IndexOf('\n') < 0 && safe.IndexOf('\u2028') < 0 && safe.IndexOf('\u200B') < 0 && safe.IndexOf('\u0085') < 0 && safe.Contains("\\u000A"));

    Console.WriteLine("== names and items: whole characters are judged ==");
    string[] bad = { "tag\U000E0041", "plane15\U000F0001", "fill\u3164er", "blank\u2800", "cgj\u034Fx", "unassigned\u0378" };
    int nb = 0; foreach (string n in bad) if (BlocksetLogic.Normalize(W(n, A("UserA"), A("a.exe"), null, null), acc) == null) { nb++; Console.WriteLine("    accepted: " + n.Substring(0, 3)); }
    C("invisible tag characters, private-use planes, fillers and unassigned code points refused (" + bad.Length + ")", nb == 0);
    C("emoji outside the basic plane are still fine", BlocksetLogic.Normalize(W("Games \U0001F3AE", A("UserA"), A("a.exe"), null, null), acc) == null);
    C("an emoji-style selector after an emoji is fine (\u2764\uFE0F)", BlocksetLogic.Normalize(W("Love \u2764\uFE0F", A("UserA"), A("a.exe"), null, null), acc) == null);
    string[] vs = { "Games\uFE0F", "Games\uFE00", "x\u180By", "x\u17B4y", "x\U000E0100y" };
    int nv = 0; foreach (string n in vs) if (BlocksetLogic.Normalize(W(n, A("UserA"), A("a.exe"), null, null), acc) == null) nv++;
    C("invisible selectors that would make two names look alike are refused (" + vs.Length + ")", nv == 0);
    C("curly and full-width quotation marks are refused too", BlocksetLogic.Normalize(W("t", A("UserA"), null, A("*Steam*\u201D, \u201C*Epic*"), null), acc) != null
      && BlocksetLogic.Normalize(W("a\uFF02b", A("UserA"), A("a.exe"), null, null), acc) != null);
    C("quotation marks refused in names", BlocksetLogic.Normalize(W("a\"b", A("UserA"), A("a.exe"), null, null), acc) != null);
    C("... in titles", BlocksetLogic.Normalize(W("t", A("UserA"), null, A("*Steam*\", \"*Epic*"), null), acc) != null);
    C("... and in websites", BlocksetLogic.Normalize(W("s", A("UserA"), null, null, A("x.com/\"a")), acc) != null);

    Console.WriteLine("== websites: a scheme only at the start ==");
    C("a later '://' isn't taken for the scheme: the path keeps its case", BlocksetLogic.SiteKey("example.com/Path?u=http://x") == "example.com/Path?u=http://x");
    C("a real scheme and host fold, the path doesn't", BlocksetLogic.SiteKey("HTTPS://Example.COM/Path") == "https://example.com/Path");
    C("a port stays with the host", BlocksetLogic.SiteKey("Example.com:8080/A") == "example.com:8080/A");
    C("a backslash or '#' also ends the host", BlocksetLogic.SiteKey("Ex.com\\A") == "ex.com\\A" && BlocksetLogic.SiteKey("Ex.com#A") == "ex.com#A");
    Blockset s1 = W("s", A("UserA"), null, null, A("example.com/Path?u=http://x")), s2 = W("s", A("UserA"), null, null, A("example.com/path?u=http://x"));
    BlocksetLogic.Normalize(s1, acc); BlocksetLogic.Normalize(s2, acc);
    C("... so changing that path's case counts as removing it", BlocksetLogic.CheckStricter(s1, s2) != null);

    Console.WriteLine("== shares: adding an account charges its items to whoever adds it ==");
    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\CTEnforcer", false); } catch {}
    for (int i = 0; i < 5; i++) { string[] t = new string[100]; for (int j = 0; j < 100; j++) t[j] = "*o" + i + "_" + j + "*"; H(u1, Line(E("own" + i, A("UserA"), t, lk))); }
    int added = 0;
    for (int i = 0; i < 5; i++) { Blockset b = Named("own" + i); BlocksetEdit e = EditOf(b); e.Users = A("UserA", "UserB"); if (H(u2, Line(e)).StartsWith("OK")) added++; }
    C("account 2 may add UserB to account 1's locked blocksets (stricter): " + added + " of 5", added == 5);
    string mine = H(u1, Line(E("for userb", A("UserB"), A("*u1*", "*u2*"), lk)));
    C("account 1 can still add its own titles for UserB (" + mine + ")", mine.StartsWith("OK Saved"));
    string[] t6 = new string[2]; t6[0] = "*v1*"; t6[1] = "*v2*";
    string theirs = H(u2, Line(E("more userb", A("UserB"), t6, lk)));
    C("... and the 500 titles came out of account 2's share for UserB (" + theirs + ")", theirs.StartsWith("NO Your blocksets for UserB"));

    Console.WriteLine("== admin unlock still works when a locked blockset keeps being saved ==");
    ClearLedger();
    H(u1, Line(E("Locked", A("UserA"), A("*Steam*"), lk)));
    Blockset L = Named("Locked"); int shown = L.Rev;
    for (int i = 0; i < 3; i++) { BlocksetEdit e = EditOf(Named("Locked")); e.Titles = new List<string>(Named("Locked").Titles) { "*x" + i + "*" }.ToArray(); H(u2, Line(e)); }
    C("three stricter saves while locked (revision " + shown + " -> " + Named("Locked").Rev + ")", Named("Locked").Rev == shown + 3);
    C("an unlock approved for the revision the admin saw still applies", HA("BLOCKSET-UNLOCK " + L.Id + " " + shown).StartsWith("OK Unlocked") && Named("Locked").LockUntilUtc == 0);
    H(u1, Line(E("Second", A("UserA"), A("*Epic*"), 0)));                                    // unlocked to begin with
    Blockset S = Named("Second"); int before = S.Rev;
    BlocksetEdit re = EditOf(S); re.Titles = A("*Other*"); re.LockUntilUtc = lk; H(u1, Line(re));   // changed while unlocked, then locked
    C("an unlock approved before a change made while it was unlocked is refused", HA("BLOCKSET-UNLOCK " + S.Id + " " + before).StartsWith("NO ") && BlocksetLogic.IsLocked(Named("Second"), DateTime.UtcNow.ToFileTimeUtc()));
    C("... the revision it has now is accepted", HA("BLOCKSET-UNLOCK " + S.Id + " " + Named("Second").Rev).StartsWith("OK Unlocked"));
    C("a revision newer than the stored one is refused", HA("BLOCKSET-UNLOCK " + S.Id + " 99").StartsWith("NO "));

    Console.WriteLine("== the title agent's rules come from the service, not policy.json ==");
    Type ag = typeof(agent::CTEnforcerShared.BlocksetLogic).Assembly.GetType("CTTitleAgent.Program");
    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\CTEnforcer\AgentRules", false); } catch {}
    ag.GetMethod("LoadAgentRules", F).Invoke(null, null);
    C("before the service publishes them, the agent closes nothing", !(bool)ag.GetField("_rulesReady", F).GetValue(null));
    string me = Environment.UserName;
    var tb1 = new CTEnforcer.TitleBlock(); tb1.Patterns = A("*Steam*Browser*"); tb1.Users = A(me, "UserA");
    var tb2 = new CTEnforcer.TitleBlock(); tb2.Patterns = A("*Other*"); tb2.Users = A("UserB");
    var tb3 = new CTEnforcer.TitleBlock(); tb3.Patterns = A("*Everyone*");
    pol.TitleBlocks = new[] { tb1, tb2, tb3 }; pol.Blocksets.ProtectedFolders = A(@"C:\Tools\SelfControl");
    Svc.GetMethod("PublishAgentRules", I).Invoke(svc, new object[]{ pol });
    ag.GetMethod("LoadAgentRules", F).Invoke(null, null);
    var pats = (List<string>)ag.GetField("_patterns", F).GetValue(null);
    var pf = (string[])ag.GetField("_protectedFolders", F).GetValue(null);
    C("published: this account's TitleBlocks and the protected folders (" + string.Join(" | ", pats.ToArray()) + ")",
      (bool)ag.GetField("_rulesReady", F).GetValue(null) && pats.Count == 2 && pats.Contains("*Steam*Browser*") && pats.Contains("*Everyone*") && pf != null && pf.Length == 1);
    var pol2 = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0])); pol2.TitleBlocks = new[] { tb3 };
    Svc.GetMethod("PublishAgentRules", I).Invoke(svc, new object[]{ pol2 });
    ag.GetMethod("LoadAgentRules", F).Invoke(null, null);
    pats = (List<string>)ag.GetField("_patterns", F).GetValue(null);
    C("a new policy replaces the old rules (stale entries removed)", pats.Count == 1 && pats[0] == "*Everyone*");

    Console.WriteLine("== the title agent: pattern changes are always seen ==");
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\CTEnforcer\LiveTitles")) k.SetValue(me, A("*Steam* | zz"), RegistryValueKind.MultiString);
    ag.GetMethod("LoadLiveTitles", F).Invoke(null, null);
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\CTEnforcer\LiveTitles")) k.SetValue(me, A("*Steam*", "zz"), RegistryValueKind.MultiString);
    ag.GetMethod("LoadLiveTitles", F).Invoke(null, null);
    var lf = (string[])ag.GetField("_liveFolded", F).GetValue(null);
    C("['*Steam* | zz'] -> ['*Steam*','zz'] is seen as a change (" + string.Join(",", lf) + ")", lf.Length == 2 && lf[0] == "*steam*" && lf[1] == "zz");
    var wins = (List<KeyValuePair<IntPtr,string>>)ag.GetField("_windows", F).GetValue(null);
    wins.Clear(); wins.Add(new KeyValuePair<IntPtr,string>((IntPtr)77, "Steam"));
    string why = null;
    try { ag.GetMethod("MatchWindows", F).Invoke(null, null); } catch (TargetInvocationException tex) { why = tex.InnerException.GetType().Name; }
    C("... and a window titled 'Steam' is matched (it reached the close step: " + why + ")", why != null && why != "IndexOutOfRangeException");

    Console.WriteLine("== the title agent: no window can be pushed back for ever ==");
    string[] pp = new string[500], pf2 = new string[500]; for (int i = 0; i < 500; i++) { pp[i] = "*" + new string('a', 60) + "b" + i; pf2[i] = pp[i].ToLowerInvariant(); }
    ag.GetField("_live", F).SetValue(null, pp); ag.GetField("_liveFolded", F).SetValue(null, pf2);
    ag.GetField("_patterns", F).SetValue(null, new List<string>());
    ((System.Collections.IDictionary)ag.GetField("_noMatch", F).GetValue(null)).Clear();
    var checkedAt = (System.Collections.IDictionary)ag.GetField("_checkedAt", F).GetValue(null); checkedAt.Clear();
    IntPtr target = (IntPtr)9999; string longTitle = new string('c', 300);
    int passes = 0; bool reached = false;
    for (; passes < 40 && !reached; passes++) {
      wins.Clear();
      for (int i = 0; i < 400; i++) wins.Add(new KeyValuePair<IntPtr,string>((IntPtr)(2000 + i), new string('a', 61) + passes + "_" + i));   // titles change every pass
      wins.Add(new KeyValuePair<IntPtr,string>(target, longTitle));
      ag.GetMethod("MatchWindows", F).Invoke(null, null);
      reached = checkedAt.Contains(target);
    }
    int rot = (int)ag.GetField("_rot", F).GetValue(null);
    C("400 windows whose titles change every pass don't keep a long-titled window from being checked (reached after " + passes + " passes)", reached);
    ((System.Collections.IDictionary)ag.GetField("_noMatch", F).GetValue(null)).Clear(); checkedAt.Clear();
    ((System.Collections.IDictionary)ag.GetField("_dueSince", F).GetValue(null)).Clear();
    reached = false;
    for (passes = 0; passes < 40 && !reached; passes++) {
      wins.Clear();
      for (int i = 0; i < 400; i++) wins.Add(new KeyValuePair<IntPtr,string>((IntPtr)(100000 + passes * 1000 + i), new string('a', 61) + i));   // windows re-created every pass
      wins.Add(new KeyValuePair<IntPtr,string>(target, longTitle));
      ag.GetMethod("MatchWindows", F).Invoke(null, null);
      reached = checkedAt.Contains(target);
    }
    C("... nor do 400 windows re-created every pass (reached after " + passes + " passes)", reached && passes <= 3);

    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\CTEnforcer", false); } catch {}
    try { File.Delete(probe); } catch {}
    Console.WriteLine("\nRESULT: " + pass + " passed, " + fail + " failed");
    Environment.Exit(0);
  }
}
