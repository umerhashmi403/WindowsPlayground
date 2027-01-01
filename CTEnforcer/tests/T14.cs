// T14: the fixes from the 2026-12-04 review that can be exercised off Windows.
// Run in a scratch directory with MONO_REGISTRY_PATH set; args: policy.json
extern alias ui;
extern alias agent;
using System; using System.IO; using System.Text; using System.Reflection; using System.Collections.Generic;
using System.Runtime.InteropServices; using System.Diagnostics; using System.Threading;
using System.Web.Script.Serialization; using Microsoft.Win32;
using CTEnforcerShared;
static class T14 {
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

  static void Main(string[] args){
    var pol = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0]));
    string[] acc = pol.Blocksets.Users;

    Console.WriteLine("== names and items: what is shown is what is stored ==");
    string[] badNames = { "Te\u202Est", "Games\u200B", "a\u2028b", "x\u0000", "\uD800half", "tail\uDC00", "priv\uE000" };
    int nb = 0; foreach (string n in badNames) if (BlocksetLogic.Normalize(W(n, A("UserA"), A("a.exe"), null, null), acc) == null) { nb++; Console.WriteLine("    accepted name U+" + ((int)n[n.Length-1]).ToString("X4")); }
    C("names with bidi overrides, zero-width or separator characters, NULs, broken surrogates, private use: refused (" + badNames.Length + ")", nb == 0);
    C("the same characters inside a title are refused too", BlocksetLogic.Normalize(W("ok", A("UserA"), null, A("*You\u200BTube*"), null), acc) != null);
    C("ordinary non-English names and emoji are fine", BlocksetLogic.Normalize(W("Spiele 🎮 Ärger ñ 日本", A("UserA"), A("a.exe"), null, null), acc) == null);

    Console.WriteLine("== the stricter-only check compares titles the way they are matched ==");
    Blockset o = W("g", A("UserA"), null, A("*λόγοσ*"), A("ΣITE.example")); Blockset n2 = W("g", A("UserA"), null, A("*λόγος*"), A("σite.example"));
    C("(both valid)", BlocksetLogic.Normalize(o, acc) == null && BlocksetLogic.Normalize(n2, acc) == null);
    bool matchDiffers = BlocksetLogic.GlobMatch("λόγοσ", "*λόγοσ*") != BlocksetLogic.GlobMatch("λόγοσ", "*λόγος*");
    C("a title that matches different windows (final vs medial sigma) counts as removed", BlocksetLogic.CheckStricter(o, n2) != null && matchDiffers);
    C("the same title in another case is still the same title", BlocksetLogic.CheckStricter(W("g", A("UserA"), null, A("*Steam*"), null), W("g", A("USERA"), null, A("*STEAM*"), null)) == null);
    C("Folded equality agrees with GlobMatch on every pair it calls equal (sample)", FoldAgrees());

    Console.WriteLine("== requests: unique names, per-creator shares, unlock by revision ==");
    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\CTEnforcer", false); } catch {}
    object svc = Activator.CreateInstance(Svc);
    Func<string,string,string> H = delegate(string sid, string line){ return (string)Svc.GetMethod("HandleRequest", I).Invoke(svc, new object[]{ pol, sid, line }); };
    string u1 = "S-1-5-21-1-2-3-1001", u2 = "S-1-5-21-1-2-3-1002";
    long lk = DateTime.UtcNow.AddDays(3).ToFileTimeUtc();
    C("first \"Games\" saved", H(u1, Line(E("Games", A("UserA"), A("*Steam*"), lk))).StartsWith("OK Saved"));
    C("a second \"games\" (any case) refused", H(u2, Line(E("games", A("UserB"), A("*Epic*"), lk))).StartsWith("NO There is already a blockset called"));
    C("a different name is fine", H(u2, Line(E("Games 2", A("UserB"), A("*Epic*"), 0))).StartsWith("OK Saved"));
    Blockset g2 = null; foreach (Blockset b in BlocksetLogic.ReadAll()) if (b.Name == "Games 2") g2 = b;
    BlocksetEdit ren = E("GAMES", A("UserB"), A("*Epic*"), 0); ren.Id = g2.Id; ren.Rev = g2.Rev;
    C("renaming (unlocked) onto an existing name refused", H(u2, Line(ren)).StartsWith("NO There is already"));
    Blockset g1 = null; foreach (Blockset b in BlocksetLogic.ReadAll()) if (b.Name == "Games") g1 = b;
    BlocksetEdit ren2 = E("Games (new)", A("UserA"), A("*Steam*"), lk); ren2.Id = g1.Id; ren2.Rev = g1.Rev;
    C("renaming a locked blockset refused", H(u2, Line(ren2)).StartsWith("NO It's locked") && H(u2, Line(ren2)).Contains("name can't change"));
    // shares: account 1 makes 5 blocksets x 100 titles for UserA = 500 (its half); the 501st is refused; account 2 can still add
    for (int i = 0; i < 4; i++) { string[] t = new string[100]; for (int j = 0; j < 100; j++) t[j] = "*a" + i + "_" + j + "*"; H(u1, Line(E("fill" + i, A("UserA"), t, lk))); }
    string[] t5 = new string[99]; for (int j = 0; j < 99; j++) t5[j] = "*e_" + j + "*";
    string r5 = H(u1, Line(E("fill4", A("UserA"), t5, lk)));   // 1 (Games) + 400 + 99 = 500
    C("account 1 reaches its half (500 titles for UserA) (" + r5 + ")", r5.StartsWith("OK Saved"));
    C("account 1's 501st title for UserA refused", H(u1, Line(E("one more", A("UserA"), A("*zz*"), lk))).StartsWith("NO Your blocksets for UserA"));
    C("account 2 can still add titles for UserA", H(u2, Line(E("mine", A("UserA"), A("*YouTube*"), lk))).StartsWith("OK Saved"));
    // unlock names the revision
    Blockset g = null; foreach (Blockset b in BlocksetLogic.ReadAll()) if (b.Name == "Games") g = b;
    Func<string,string> HA = delegate(string line){ return (string)Svc.GetMethod("HandleRequestFrom", I).Invoke(svc, new object[]{ pol, "S-1-5-21-1-2-3-500", line, true }); };
    C("admin unlock with a stale revision refused", HA("BLOCKSET-UNLOCK " + g.Id + " " + (g.Rev + 1)).StartsWith("NO "));
    C("admin unlock with the revision shown accepted", HA("BLOCKSET-UNLOCK " + g.Id + " " + g.Rev).StartsWith("OK Unlocked"));

    // one account can't use up the other's share by adding to the OTHER account's blocksets
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\CTEnforcer\Blocksets")) foreach (string vn in k.GetValueNames()) k.DeleteValue(vn);
    for (int i = 0; i < 5; i++) H(u2, Line(E("b" + i, A("UserB"), A("*b" + i + "x*"), 0)));          // account 2: five small, unlocked
    var bs = new List<Blockset>(BlocksetLogic.ReadAll());
    int filled = 0;
    foreach (Blockset b in bs) {                                                                     // account 1 locks them and fills them with junk
      BlocksetEdit e = new BlocksetEdit(); e.Id = b.Id; e.Rev = b.Rev; e.Name = b.Name; e.Users = b.Users; e.Kind = "weekly"; e.Week = b.Week; e.LockUntilUtc = lk;
      var t = new List<string>(b.Titles); for (int j = 0; j < 99; j++) t.Add("*junk" + filled + "_" + j + "*"); e.Titles = t.ToArray();
      string fr = H(u1, Line(e)); if (fr.StartsWith("OK")) filled++; else if (filled == 0) Console.WriteLine("    fill refused: " + fr);
    }
    C("account 1 can lock and add to account 2's blocksets (anyone may make one stricter): " + filled + " of 5", filled == 5);
    C("... 495 + 5 more titles for UserB from account 1 reach its half", H(u1, Line(E("more0", A("UserB"), A("*m1*","*m2*","*m3*","*m4*","*m5*"), lk))).StartsWith("OK Saved"));
    C("account 2 can still add its own title for UserB", H(u2, Line(E("mine2", A("UserB"), A("*YouTube*"), lk))).StartsWith("OK Saved"));
    string more1 = H(u1, Line(E("more1", A("UserB"), A("*yy*"), lk)));
    C("account 1 can't add a 501st title for UserB (" + filled + " fills; " + more1 + ")", more1.StartsWith("NO Your blocksets for UserB"));
    // websites compared like Edge: path and query keep their case
    Blockset sa = W("s", A("UserA"), null, null, A("youtube.com/@MrBeast")), sb = W("s", A("UserA"), null, null, A("YOUTUBE.COM/@mrbeast"));
    BlocksetLogic.Normalize(sa, acc); BlocksetLogic.Normalize(sb, acc);
    C("a site whose path differs in case is a different entry", BlocksetLogic.CheckStricter(sa, sb) != null);
    Blockset sc = W("s", A("UserA"), null, null, A("YouTube.COM/@MrBeast")); BlocksetLogic.Normalize(sc, acc);
    C("... while the host's case doesn't matter", BlocksetLogic.CheckStricter(sa, sc) == null);
    Blockset both = W("s", A("UserA"), null, null, A("x.com/A", "x.com/a", "X.com/A")); BlocksetLogic.Normalize(both, acc);
    C("... and both cases of a path are kept, the host duplicate dropped", both.Sites.Length == 2);
    Console.WriteLine("== the title agent's environment ==");
    MethodInfo filt = Svc.GetMethod("FilterEnvironmentBlock", F);
    string[] userEnv = { "USERNAME=UserA", "USERPROFILE=C:\\Users\\UserA", "APPDATA=C:\\Users\\UserA\\AppData\\Roaming", "PATH=C:\\evil",
                         "__COMPAT_LAYER=RunAsInvoker", "COR_ENABLE_PROFILING=1", "COMPLUS_Version=v2", "windir=C:\\evil", "SystemRoot=C:\\evil",
                         "=C:=C:\\x", "OneDrive=C:\\x", "TEMP=C:\\Users\\UserA\\Temp" };
    IntPtr blk = Block(userEnv);
    IntPtr outp = (IntPtr)filt.Invoke(null, new object[]{ blk });
    List<string> got = ReadBlock(outp);
    Func<string,string> val = delegate(string name){ foreach (string e in got) if (e.StartsWith(name + "=", StringComparison.OrdinalIgnoreCase)) return e.Substring(name.Length + 1); return null; };
    C("keeps the user's own names and folders", val("USERNAME") == "UserA" && val("USERPROFILE") == "C:\\Users\\UserA" && val("TEMP") != null && val("APPDATA") != null);
    C("drops compatibility layers, profilers, CLR settings and unknown variables", val("__COMPAT_LAYER") == null && val("COR_ENABLE_PROFILING") == null && val("COMPLUS_Version") == null && val("OneDrive") == null && val("") == null);
    string svcPath = Environment.GetEnvironmentVariable("PATH");
    C("PATH and the Windows folders come from the service, not the user", val("PATH") == svcPath && val("windir") != "C:\\evil" && val("SystemRoot") != "C:\\evil");
    bool sorted = true; for (int i = 1; i < got.Count; i++) if (string.Compare(got[i-1].Split('=')[0], got[i].Split('=')[0], StringComparison.OrdinalIgnoreCase) > 0) sorted = false;
    C("the block is sorted by name", sorted);

    Console.WriteLine("== the title agent: matching under a time budget ==");
    Type ag = typeof(agent::CTEnforcerShared.BlocksetLogic).Assembly.GetType("CTTitleAgent.Program");
    var wins = (List<KeyValuePair<IntPtr,string>>)ag.GetField("_windows", F).GetValue(null);
    wins.Clear(); string longT = new string('a', 2048);
    for (int i = 0; i < 300; i++) wins.Add(new KeyValuePair<IntPtr,string>((IntPtr)(1000 + i), longT));
    string[] pats = new string[1000], fold = new string[1000]; for (int i = 0; i < 1000; i++) { pats[i] = "*" + new string('a', 150) + "b" + i; fold[i] = pats[i].ToLowerInvariant(); }
    ag.GetField("_live", F).SetValue(null, pats); ag.GetField("_liveFolded", F).SetValue(null, fold);
    ag.GetField("_patterns", F).SetValue(null, new List<string>());
    Stopwatch sw = Stopwatch.StartNew(); ag.GetMethod("MatchWindows", F).Invoke(null, null); long ms = sw.ElapsedMilliseconds;
    int rot = (int)ag.GetField("_rot", F).GetValue(null);
    C("1000 slow patterns x 300 long titles: one pass stops near its 300 ms budget (" + ms + " ms) having checked " + rot + " windows", ms < 1500 && rot > 0 && rot < 300);
    for (int k = 0; k < 400 && ((System.Collections.IDictionary)ag.GetField("_noMatch", F).GetValue(null)).Count < 300; k++) ag.GetMethod("MatchWindows", F).Invoke(null, null);
    int cached = ((System.Collections.IDictionary)ag.GetField("_noMatch", F).GetValue(null)).Count;
    sw = Stopwatch.StartNew(); ag.GetMethod("MatchWindows", F).Invoke(null, null); ms = sw.ElapsedMilliseconds;
    C("once checked, unchanged windows cost nothing (" + cached + " remembered; a pass now takes " + ms + " ms)", cached == 300 && ms < 100);
    wins.Add(new KeyValuePair<IntPtr,string>((IntPtr)5000, "Watch videos - YouTube"));
    pats[999] = "*youtube*"; fold[999] = "*youtube*";
    ag.GetField("_live", F).SetValue(null, pats); ag.GetField("_liveFolded", F).SetValue(null, fold);
    ag.GetField("_noMatchFor", F).SetValue(null, ag.GetField("_liveShown", F).GetValue(null));   // same pattern set: keep what's remembered
    string why = null; sw = Stopwatch.StartNew();
    try { ag.GetMethod("MatchWindows", F).Invoke(null, null); } catch (TargetInvocationException tex) { why = tex.InnerException.GetType().Name; }
    ms = sw.ElapsedMilliseconds;
    C("a new short-titled window among 300 slow ones is matched in the same pass (" + ms + " ms; it reached the close call: " + why + ")", why != null && ms < 400);
    // (the agent no longer reads policy.json at all: its rules come from the service through the registry; see T15)
    string pp = @"C:\Program Files\CTEnforcer\policy.json";
    try { File.Delete(pp); } catch {}

    Console.WriteLine("== the service: policy.json read off the tick ==");
    File.WriteAllText(pp, File.ReadAllText(args[0]));
    object svc2 = Activator.CreateInstance(Svc);
    Svc.GetMethod("StartPolicyLoader", I).Invoke(svc2, null);
    bool first = ((ManualResetEvent)Svc.GetField("_firstPolicy", I).GetValue(svc2)).WaitOne(5000);
    object loaded = Svc.GetField("_policy", I).GetValue(svc2);
    C("the policy loader thread loads policy.json", first && loaded != null);
    long a1 = (long)Svc.GetMethod("AwakeMs", F).Invoke(null, null); Thread.Sleep(50); long a2 = (long)Svc.GetMethod("AwakeMs", F).Invoke(null, null);
    C("the watchdog's clock moves forward (" + (a2 - a1) + " ms)", a2 - a1 >= 40 && a2 - a1 < 1000);
    Svc.GetField("_stopping", I).SetValue(svc2, true);

    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\CTEnforcer", false); } catch {}
    Console.WriteLine("\nRESULT: " + pass + " passed, " + fail + " failed");
    Environment.Exit(0);   // the stuck FIFO reader thread is a background thread; leave now
  }

  static bool FoldAgrees(){
    string[] s = { "Straße", "STRASSE", "σ", "ς", "Σ", "K", "\u212A", "İ", "i", "ı", "I", "ǅ", "ǆ", "Ǆ" };
    foreach (string a in s) foreach (string b in s)
      if (BlocksetLogic.Folded.Equals(a, b) && (BlocksetLogic.GlobMatch(a, b) != BlocksetLogic.GlobMatch(a, a))) return false;
    return true;
  }
  static IntPtr Block(string[] entries){ StringBuilder sb = new StringBuilder(); foreach (string e in entries) sb.Append(e).Append('\0'); sb.Append('\0'); byte[] b = Encoding.Unicode.GetBytes(sb.ToString()); IntPtr p = Marshal.AllocHGlobal(b.Length); Marshal.Copy(b, 0, p, b.Length); return p; }
  static List<string> ReadBlock(IntPtr p){ var l = new List<string>(); while (true) { string e = Marshal.PtrToStringUni(p); if (string.IsNullOrEmpty(e)) break; l.Add(e); p = (IntPtr)(p.ToInt64() + (e.Length + 1) * 2); } return l; }
}
