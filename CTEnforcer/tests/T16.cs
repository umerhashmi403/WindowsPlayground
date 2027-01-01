// T16: shortening an admin-set pause (2026-12-25), and the other fixes from that day's review.
// Run in a scratch directory with MONO_REGISTRY_PATH set to an empty folder; args: policy.json
extern alias ui;
using System; using System.IO; using System.Text; using System.Reflection; using System.Collections.Generic;
using System.Web.Script.Serialization; using Microsoft.Win32;
using CTEnforcerShared;
static class T16 {
  static int pass=0, fail=0;
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
  const BindingFlags I = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  static Type Win = typeof(ui::CTRequest.UiPolicy).Assembly.GetType("CTRequest.RequestForm");
  const string Key = @"SOFTWARE\CTEnforcer\Pause";
  const long M = TimeSpan.TicksPerMinute;
  static object svc; static CTEnforcer.Policy pol; static ui::CTRequest.UiPolicy upol;
  static long Now(){ return DateTime.UtcNow.ToFileTimeUtc(); }
  static string State(int scope, long setAt, long until){ return "1;"+scope+";"+setAt+";"+until; }
  static void Set(string name, object v){ using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Key)) k.SetValue(name, v); }
  static object Get(string name){ using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Key, false)) return k == null ? null : k.GetValue(name); }
  static void Clear(){ using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Key)) foreach (string n in k.GetValueNames()) k.DeleteValue(n); }
  static string H(string sid, string line){ return (string)Svc.GetMethod("HandleRequest", I).Invoke(svc, new object[]{ pol, sid, line }); }
  static int Read(out long end, out string stale){ object[] a = { pol, 0L, null, null }; int s = (int)Svc.GetMethod("ReadPause", F).Invoke(null, a); end = (long)a[1]; stale = (string)a[2]; return s; }
  static int Tick(){ return (int)Svc.GetMethod("CurrentPause", I).Invoke(svc, new object[]{ pol }); }
  static int UiScope(out DateTime until){ object ps = Win.GetMethod("ReadPause", F).Invoke(null, new object[]{ upol }); until = (DateTime)ps.GetType().GetField("Until").GetValue(ps); return (int)ps.GetType().GetField("Scope").GetValue(ps); }
  static bool Near(long a, long b){ return Math.Abs(a - b) < TimeSpan.TicksPerSecond * 20; }

  static void Main(string[] args){
    pol = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0]));
    upol = new JavaScriptSerializer().Deserialize<ui::CTRequest.UiPolicy>(File.ReadAllText(args[0]));
    svc = Activator.CreateInstance(Svc);
    string u1 = "S-1-5-21-1-2-3-1001", u2 = "S-1-5-21-1-2-3-1002";
    long end = 0; string stale; DateTime ut;

    Console.WriteLine("== shortening ==");
    Clear();
    C("nothing paused: refused, nothing written", H(u1, "SHORTENPAUSE-30").StartsWith("NO Nothing is paused") && Get("EndBy") == null);
    long t0 = Now(); string s1 = State(31, t0, t0 + 120*M); Set("State", s1);
    C("paused for 2 h", Tick() == 31 && Read(out end, out stale) == 31 && end == t0 + 120*M);
    string r = H(u1, "SHORTENPAUSE-60");
    C("any account can shorten it to 60 min (" + r + ")", r.StartsWith("OK The pause now ends at") && Read(out end, out stale) == 31 && Near(end, t0 + 60*M));
    C("the admin's own record is untouched", (string)Get("State") == s1);
    long e60 = end;
    C("a later end is refused", H(u2, "SHORTENPAUSE-90").StartsWith("NO The pause already ends sooner") && Read(out end, out stale) == 31 && end == e60);
    C("the same length again is refused (it would end later)", H(u2, "SHORTENPAUSE-60").StartsWith("NO ") && Read(out end, out stale) == 31 && end == e60);
    C("the other account can shorten it further", H(u2, "SHORTENPAUSE-10").StartsWith("OK ") && Read(out end, out stale) == 31 && Near(end, t0 + 10*M));
    C("the pause still runs until then", Tick() == 31);
    C("the window shows the same end", UiScope(out ut) == 31 && Math.Abs((ut.ToUniversalTime() - DateTime.FromFileTimeUtc(end)).TotalSeconds) < 1);
    C("a shortened pause can still be ended at once", H(u1, "ENDPAUSE").StartsWith("OK The pause has ended") && Tick() == 0);
    C("... which leaves nothing behind", Get("State") == null && Get("EndBy") == null);

    Console.WriteLine("== the request line ==");
    Clear(); t0 = Now(); Set("State", State(31, t0, t0 + 120*M));
    int bad = 0; string[] junk = { "SHORTENPAUSE", "SHORTENPAUSE-", "SHORTENPAUSE-0", "SHORTENPAUSE-00", "SHORTENPAUSE--5", "SHORTENPAUSE-+5", "SHORTENPAUSE- 5", "SHORTENPAUSE-5 ", "SHORTENPAUSE-5m",
      "SHORTENPAUSE-1.5", "SHORTENPAUSE-100000", "shortenpause-5", "SHORTENPAUSE-5\n", "SHORTENPAUSE-\u0665", "XSHORTENPAUSE-5", "SHORTENPAUSE-5-5" };
    foreach (string j in junk) if (!H(u1, j).StartsWith("NO ") || Get("EndBy") != null) { bad++; Console.WriteLine("    accepted: " + j); }
    C("malformed lines refused, nothing changed (" + junk.Length + ")", bad == 0);
    MethodInfo mk = Win.GetMethod("ShortenPauseRequestLine", F); bad = 0;
    foreach (long m in new long[]{ 1, 5, 59, 60, 1440, 99999 }) { object[] a = { mk.Invoke(null, new object[]{ m }), 0L }; if (!(bool)Svc.GetMethod("TryParseShortenPause", F).Invoke(null, a) || (long)a[1] != m) bad++; }
    C("the window's request line is what the service parses", bad == 0);
    pol.Pause.Enabled = false;
    C("with pausing turned off in the rules there is nothing to shorten", H(u1, "SHORTENPAUSE-5").StartsWith("NO Nothing is paused") && Get("EndBy") == null);
    pol.Pause.Enabled = true;

    Console.WriteLine("== an earlier end belongs to one pause only ==");
    Clear(); t0 = Now(); string a1 = State(31, t0, t0 + 120*M); Set("State", a1); H(u1, "SHORTENPAUSE-5");
    string a2 = State(3, t0 + 1, t0 + 60*M); Set("State", a2);                     // an admin sets a new pause over it
    C("a new admin pause isn't affected by the old earlier end", Read(out end, out stale) == 3 && end == t0 + 60*M);
    Set("State", a1);
    C("... and putting the old record back brings its earlier end back too", Read(out end, out stale) == 31 && Near(end, t0 + 5*M));
    MethodInfo w = Svc.GetMethod("WriteEndBy", F); Set("State", a2); string before = (string)Get("EndBy");
    C("a shorten that raced with a new admin pause writes nothing", !(bool)w.Invoke(null, new object[]{ a1, t0 + 2*M }) && (string)Get("EndBy") == before);
    Clear();
    C("... nor once the pause is gone", !(bool)w.Invoke(null, new object[]{ a1, t0 + 2*M }) && Get("EndBy") == null);

    Console.WriteLine("== never longer, whatever EndBy says ==");
    Clear(); t0 = Now(); a1 = State(31, t0, t0 + 120*M); Set("State", a1);
    Set("EndBy", a1 + "|" + (t0 + 9000*M));
    C("an EndBy later than the admin's end changes nothing", Read(out end, out stale) == 31 && end == t0 + 120*M);
    int open = 0; string[] unread = { a1 + "|", a1 + "|abc", a1 + "|-5", a1 + "|0", a1 + "|99999999999999999999999", a1 + "| 5" };
    foreach (string x in unread) { Set("State", a1); Set("EndBy", x); if (Read(out end, out stale) != 0 || UiScope(out ut) != 0) { open++; Console.WriteLine("    still paused with: " + x.Substring(a1.Length)); } }
    C("an unreadable EndBy for this pause ends it (fails to enforcement), in the service and the window", open == 0);
    Clear(); Set("State", a1); Set("EndBy", "junk");
    C("text that isn't for this pause is ignored", Read(out end, out stale) == 31 && end == t0 + 120*M);

    Console.WriteLine("== when the earlier end comes ==");
    Clear(); t0 = Now(); a1 = State(31, t0 - 60*M, t0 + 60*M); Set("State", a1); Tick(); Set("EndBy", a1 + "|" + (t0 - 1));
    C("the pause is over on the next pass and the whole record is removed", Tick() == 0 && Get("State") == null && Get("EndBy") == null && Get("Seen") == null);
    Clear(); Set("State", a1); C("the clock guard's mark is kept through a shorten", Tick() == 31 && Get("Seen") != null);
    string seen = (string)Get("Seen"); H(u1, "SHORTENPAUSE-5"); Tick();
    C("... it still names this pause", ((string)Get("Seen")).StartsWith(a1 + "|") && string.CompareOrdinal((string)Get("Seen"), seen) >= 0);
    object[] ga = { 31, a1, Now() - 3*M };
    C("setting the clock back more than 2 minutes still ends a shortened pause", (int)Svc.GetMethod("GuardPauseClock", I).Invoke(svc, ga) == 0 && Get("State") == null);

    Console.WriteLine("== service and window agree (random) ==");
    Random R = new Random(1225); int diff = 0, longer = 0, live = 0;
    for (int i = 0; i < 1500; i++) {
      t0 = Now(); long setAt = t0 - R.Next(0, 200)*M, until = setAt + R.Next(1, 2000)*M; string st = State(R.Next(1, 32), setAt, until);
      Clear(); Set("State", st); int s0 = Read(out end, out stale); long e0 = end;
      int kind = R.Next(5); if (kind == 0) Set("EndBy", st + "|" + (t0 + R.Next(-100, 3000)*M)); else if (kind == 1) Set("EndBy", State(1, setAt, until + 1) + "|" + (t0 - 1)); else if (kind == 2) Set("EndBy", st + "|x");
      else if (kind == 3) H(R.Next(2)==0?u1:u2, "SHORTENPAUSE-" + R.Next(1, 3000));
      int s = Read(out end, out stale); int us = UiScope(out ut); if (s != 0) live++;
      if (s != us || (s != 0 && Math.Abs((ut.ToUniversalTime() - DateTime.FromFileTimeUtc(end)).TotalSeconds) > 1)) diff++;
      if ((s & ~s0) != 0 || (s != 0 && end > e0)) longer++;
    }
    C("1500 random records: same scope and end in both (" + live + " in force)", diff == 0);
    C("... and never a wider scope or a later end than the admin set", longer == 0);

    Console.WriteLine("== the other fixes of 25 December ==");
    MethodInfo ta = Svc.GetMethod("TickAgeAt", F); Func<long,int> age = delegate(long ms){ int since = 123456789; return (int)ta.Invoke(null, new object[]{ since, unchecked((int)(since + ms)) }); };
    long day = 86400000L;
    C("a counter gap reads correctly at 0 s, 9 s, 11 s and 24 days", age(0) == 0 && age(9000) == 9000 && age(11000) == 11000 && age(24*day) == 24*day);
    C("a gap of 25, 30, 45 or 49 days is 'long ago', never 'just now'", age(25*day) == int.MaxValue && age(30*day) == int.MaxValue && age(45*day) == int.MaxValue && age(49*day) == int.MaxValue);
    C("a reading a moment ahead counts as now", age(-1) == 0 && age(-999) == 0);
    C("website entries: host letters A-Z fold, the path doesn't", BlocksetLogic.SiteKey("HTTPS://YouTube.COM/@Chan") == "https://youtube.com/@Chan" && BlocksetLogic.SiteKey("Reddit.com") == "reddit.com");
    C("... and only A-Z fold: other letters are kept as typed", BlocksetLogic.SiteKey("\u00C4B.de") == "\u00C4b.de" && BlocksetLogic.SiteKey("ti\u212Atok.com") == "ti\u212Atok.com");
    Blockset ob = new Blockset(), nb = new Blockset(); ob.Kind = nb.Kind = "weekly"; ob.Name = nb.Name = "x"; ob.Users = nb.Users = new[]{ "UserA" }; ob.Week = nb.Week = BlocksetLogic.FormatWeek(new ulong[]{1,1,1,1,1,1,1});
    ob.Sites = new[]{ "tiktok.com" }; nb.Sites = new[]{ "ti\u212Atok.com" };
    C("a look-alike letter doesn't stand in for a locked website entry", BlocksetLogic.CheckStricter(ob, nb) != null);
    nb.Sites = new[]{ "TikTok.com" }; C("... while plain upper/lower case still does", BlocksetLogic.CheckStricter(ob, nb) == null);
    // a hosts file that can't be written: logged once, retried, and logged once more when it works again
    string hp = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers\\etc\\hosts");
    try { if (File.Exists(hp)) File.Delete(hp); } catch {} Directory.CreateDirectory(hp);
    CTEnforcer.Policy wp = new CTEnforcer.Policy(); CTEnforcer.WebsiteBlock wb = new CTEnforcer.WebsiteBlock(); wb.Domains = new[]{ "example.com" }; wb.Method = "both"; wp.WebsiteBlocks = new[]{ wb };
    MethodInfo ewb = Svc.GetMethod("EnforceWebsiteBlocks", I), idle = Svc.GetMethod("HostsIdle", I); FieldInfo fa = Svc.GetField("_hostsFailedAt", I), rt = Svc.GetField("_hostsRetry", I);
    var q = (System.Collections.Concurrent.ConcurrentQueue<string>)Svc.GetField("_logQ", F).GetValue(null); string junkLine; while (q.TryDequeue(out junkLine)) {}
    Action pass1 = delegate(){ ewb.Invoke(svc, new object[]{ wp, false }); for (int i = 0; i < 300 && !(bool)idle.Invoke(svc, null); i++) System.Threading.Thread.Sleep(10); };
    int tries = 0; for (int i = 0; i < 5; i++) { pass1(); if ((bool)rt.GetValue(svc)) tries++; fa.SetValue(svc, unchecked(Environment.TickCount - 31000)); }
    int errs = 0, sets = 0; foreach (string l in q) { if (l.Contains("hosts error")) errs++; if (l.Contains("active set changed")) sets++; }
    C("an unwritable hosts file: 5 tries, logged once (" + tries + "/" + errs + "/" + sets + ")", tries == 5 && errs == 1 && sets == 1);
    Directory.Delete(hp); pass1(); int back = 0; foreach (string l in q) if (l.Contains("could be written again")) back++;
    C("... then written, and said so once", back == 1 && File.Exists(hp) && File.ReadAllText(hp).Contains("example.com"));
    pass1(); C("... and left alone after that", !(bool)rt.GetValue(svc));
    try { File.Delete(hp); } catch {}
    // blocks and downloads stay as they were when a pause that was shortened runs out
    Clear(); t0 = Now(); a1 = State(31, t0 - 30*M, t0 + 60*M); Set("State", a1); C("a full pause is in force", Tick() == 31); Set("EndBy", a1 + "|" + (Now() + TimeSpan.TicksPerSecond));
    System.Threading.Thread.Sleep(1300); C("a shortened pause runs out by itself: nothing is paused a second later", Tick() == 0 && Tick() == 0 && Get("State") == null);

    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\CTEnforcer", false); } catch {}
    Console.WriteLine("\nRESULT: " + pass + " passed, " + fail + " failed");
    Environment.Exit(0);
  }
}
