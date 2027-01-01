// T8: temporary sign-in block (request parsing, ledger, no-undo, report).
using System; using System.IO; using System.Reflection; using System.Collections.Generic;
using System.Web.Script.Serialization; using Microsoft.Win32;
static class T8 {
  static int pass=0, fail=0;
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
  const BindingFlags I = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  static Type Ui = typeof(CTRequest.UiPolicy).Assembly.GetType("CTRequest.RequestForm");
  const string Key = @"SOFTWARE\CTEnforcer\TempBlocks";
  static bool Parse(string s, out long d, out long m){ object[] a={s,0L,0L}; bool r=(bool)Svc.GetMethod("TryParseTempBlockRequest",F).Invoke(null,a); d=(long)a[1]; m=(long)a[2]; return r; }
  static string Handle(object svc, CTEnforcer.Policy p, string line){ return (string)Svc.GetMethod("HandleRequest",I).Invoke(svc,new object[]{p,"S-1-5-21-1-2-3-1001",line}); }
  static int Count(){ using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Key,false)) return k==null?0:k.ValueCount; }
  static bool Active(CTEnforcer.Policy p){ object[] a={p,0L}; return (bool)Svc.GetMethod("TempBlockActiveNow",F).Invoke(null,a); }
  static bool Covers(List<KeyValuePair<long,long>> b, long now, out long until){ object[] a={b,now,0L}; bool r=(bool)Svc.GetMethod("TempBlockCovers",F).Invoke(null,a); until=(long)a[2]; return r; }
  static KeyValuePair<long,long> B(long s,long e){ return new KeyValuePair<long,long>(s,e); }

  static void Main(string[] args){
    long d, m, M = TimeSpan.TicksPerMinute;
    // ---- parsing ----
    C("parse TEMPBLOCK-30-120", Parse("TEMPBLOCK-30-120",out d,out m) && d==30 && m==120);
    C("parse start now", Parse("TEMPBLOCK-0-1",out d,out m) && d==0 && m==1);
    C("parse 5-digit limits", Parse("TEMPBLOCK-99999-99999",out d,out m) && d==99999 && m==99999);
    string[] bad = { "TEMPBLOCK-0-0", "TEMPBLOCK-100000-1", "TEMPBLOCK-1-100000", "TEMPBLOCK--1-5", "TEMPBLOCK-30-120\n", "tempblock-30-120",
                     "TEMPBLOCK-30", "TEMPBLOCK-30-120-5", " TEMPBLOCK-1-1", "TEMPBLOCK-1-1 ", "TEMPBLOCK-1.5-2", "TEMPBLOCK-+1-2", "", null };
    int nb=0; foreach (string b in bad) if (Parse(b,out d,out m)) { nb++; Console.WriteLine("    accepted: "+b); }
    C("parse rejects "+bad.Length+" malformed lines", nb==0);
    MethodInfo line = Ui.GetMethod("TempBlockRequestLine",F); int rt=0;
    foreach (long x in new long[]{0,1,30,59,60,1440,99999}) foreach (long y in new long[]{1,2,60,120,1440,10080,99999}) {
      string l=(string)line.Invoke(null,new object[]{x,y}); if (!Parse(l,out d,out m) || d!=x || m!=y) { rt++; Console.WriteLine("    mismatch "+l); } }
    C("UI request line round-trips through the service parser (49 cases, "+rt+" bad)", rt==0);

    // ---- pure coverage ----
    long now = DateTime.UtcNow.ToFileTimeUtc(), u;
    var bl = new List<KeyValuePair<long,long>>{ B(now+10*M, now+70*M), B(now-5*M, now+5*M) };
    C("covers: inside the running block", Covers(bl, now, out u) && u==now+5*M);
    C("covers: start is inclusive", Covers(bl, now+10*M, out u));
    C("covers: end is exclusive", !Covers(new List<KeyValuePair<long,long>>{B(now-M,now)}, now, out u));
    C("covers: before an upcoming block -> no", !Covers(new List<KeyValuePair<long,long>>{B(now+M,now+2*M)}, now, out u));
    C("covers: overlapping blocks -> latest end", Covers(new List<KeyValuePair<long,long>>{B(now-M,now+M),B(now-2*M,now+9*M)}, now, out u) && u==now+9*M);

    // ---- requests and ledger (Mono registry) ----
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    var pol = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0]));
    object svc = Activator.CreateInstance(Svc);
    C("policy: TempBlock on, BlockedUsers = UserB", pol.TempBlock != null && pol.TempBlock.Enabled && pol.BlockedUsers[0]=="UserB");
    C("no block -> not active", !Active(pol));
    string r1 = Handle(svc,pol,"TEMPBLOCK-30-120");
    C("upcoming block recorded ("+r1+")", r1.StartsWith("OK UserB is blocked from ") && r1.EndsWith("This can't be undone.") && Count()==1);
    C("upcoming block not active yet", !Active(pol));
    string r2 = Handle(svc,pol,"TEMPBLOCK-0-60");
    C("block starting now recorded, merged with the overlapping one, active", r2.StartsWith("OK ") && Count()==1 && Active(pol));
    string[] undo = { "TEMPBLOCK-0-0", "UNBLOCK", "TEMPBLOCK-CANCEL", "CANCEL", "TEMPBLOCK-30--120", "ENDBLOCK" };
    int un=0; foreach (string x in undo) if (Handle(svc,pol,x)!="NO Unknown request.") { un++; Console.WriteLine("    not refused: "+x); }
    C("no request can cancel or shorten a block ("+undo.Length+" tried)", un==0 && Count()==1 && Active(pol));
    C("ENDPAUSE doesn't touch blocks", Handle(svc,pol,"ENDPAUSE").StartsWith("OK ") && Count()==1 && Active(pol));
    C("start later than MaxDelayMinutes refused", Handle(svc,pol,"TEMPBLOCK-1441-60").StartsWith("NO The latest start") && Count()==1);
    C("longer than MaxMinutes refused", Handle(svc,pol,"TEMPBLOCK-0-10081").StartsWith("NO The longest block") && Count()==1);
    C("7-day block at the limit accepted", Handle(svc,pol,"TEMPBLOCK-1440-10080").StartsWith("OK ") && Count()==2);
    // same start keeps the later end
    MethodInfo add = Svc.GetMethod("TempBlockAdd",F); long s0 = now+500*M;
    add.Invoke(null,new object[]{s0, s0+60*M, now}); add.Invoke(null,new object[]{s0, s0+10*M, now});
    long kept; using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Key,false)) kept = Convert.ToInt64(k.GetValue(s0.ToString()));
    C("same start: the later end is kept (never shortened)", kept==s0+60*M);
    // ended blocks are KEPT 30 days (a clock briefly set ahead can't erase blocks); older ones go
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    long D = TimeSpan.TicksPerDay;
    add.Invoke(null,new object[]{now+M, now+7*D, now});                       // a 7-day block
    MethodInfo prune = Svc.GetMethod("PruneTempBlocks",F);
    prune.Invoke(null,new object[]{now+10*D});                                  // clock set 10 days ahead, then pruned
    C("clock 10 days ahead: the 7-day block survives a prune", Count()==1);
    var pol0 = pol; object[] aa={pol0,0L};
    C("... and counts again once the clock is right", Covers(new List<KeyValuePair<long,long>>{B(now+M,now+7*D)}, now+2*M, out u));
    prune.Invoke(null,new object[]{now+38*D});
    C("an ended block is pruned after 30 days", Count()==0);
    // merging: union of overlapping/touching, never less blocked time; a full queue merges instead of refusing
    MethodInfo merge = Svc.GetMethod("MergeTempBlocks",F);
    var mm = (List<KeyValuePair<long,long>>)merge.Invoke(null,new object[]{ new List<KeyValuePair<long,long>>{B(10,20),B(15,30),B(30,40),B(50,60)}, 50 });
    C("merge: overlapping and touching blocks become their union", mm.Count==2 && mm[0].Key==10 && mm[0].Value==40 && mm[1].Key==50 && mm[1].Value==60);
    var mc = (List<KeyValuePair<long,long>>)merge.Invoke(null,new object[]{ new List<KeyValuePair<long,long>>{B(10,20),B(100,110),B(25,30)}, 2 });
    C("merge over the cap: the two closest are joined (only adds time)", mc.Count==2 && mc[0].Key==10 && mc[0].Value==30 && mc[1].Key==100);
    var mi = (List<KeyValuePair<long,long>>)merge.Invoke(null,new object[]{ new List<KeyValuePair<long,long>>{B(0,5),B(9,3),B(7,7)}, 50 });
    C("merge drops invalid entries", mi.Count==0);
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    int okc=0; for (int i=0;i<50;i++) if (add.Invoke(null,new object[]{now+(2*i+1)*M, now+(2*i+2)*M, now})==null) okc++;
    object over = add.Invoke(null,new object[]{now+200*M, now+200*M+7*D, now});
    var after = new List<KeyValuePair<long,long>>(); using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Key,false)) foreach (string n in k.GetValueNames()) after.Add(B(long.Parse(n), Convert.ToInt64(k.GetValue(n))));
    bool allCovered = true;
    for (int i=0;i<50;i++) { long t0=now+(2*i+1)*M; if (!Covers(after,t0,out u) || !Covers(after,t0+M-1,out u)) allCovered=false; }
    C("full queue (50 one-minute blocks): a 7-day block is still accepted ("+(over==null?"ok":over)+")", okc==50 && over==null && Count()<=50);
    C("... and every earlier blocked minute is still blocked", allCovered && Covers(after, now+200*M+6*D, out u));
    string big = Handle(svc,pol,"TEMPBLOCK-0-10080");
    C("request with the queue full is never refused for space", big.StartsWith("OK "));
    // x = 0 on its own: a fresh ledger, "start in 0 minutes for 5" -> in force at once, ends after 5 minutes
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    string z0 = Handle(svc,pol,"TEMPBLOCK-0-5");
    long zu; object[] za={pol,0L}; bool zact=(bool)Svc.GetMethod("TempBlockActiveNow",F).Invoke(null,za); zu=(long)za[1];
    long zl = DateTime.UtcNow.ToFileTimeUtc();
    C("x=0: recorded and IN FORCE immediately ("+z0+")", z0.StartsWith("OK ") && Count()==1 && zact);
    C("x=0: ends 5 minutes after the request", zu > zl + 4*M && zu <= zl + 5*M);
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    // feature off / no schedule account
    pol.TempBlock.Enabled=false;
    C("feature off: request refused and blocks ignored", Handle(svc,pol,"TEMPBLOCK-0-5").StartsWith("NO Temporary blocks are turned off") && !Active(pol));
    pol.TempBlock.Enabled=true; string[] bu = pol.BlockedUsers; pol.BlockedUsers = new string[0];
    C("no sign-in-schedule account: refused", Handle(svc,pol,"TEMPBLOCK-0-5").StartsWith("NO No account"));
    pol.BlockedUsers = bu;

    // ---- report ----
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\CTEnforcer\Pause",false); } catch {}
    Handle(svc,pol,"TEMPBLOCK-0-60"); Handle(svc,pol,"TEMPBLOCK-120-30");
    var upol = new JavaScriptSerializer().Deserialize<CTRequest.UiPolicy>(File.ReadAllText(args[0]));
    // pick a time inside an allowed window so the block is what makes it "NOT allowed"
    DateTime inWin = DateTime.Now.Date.AddHours(20).AddMinutes(30);
    bool nowInBlock = true;   // the 0-60 block covers DateTime.Now, not necessarily 20:30
    string rep = (string)Ui.GetMethod("BuildReport",F).Invoke(null,new object[]{upol,null,DateTime.Now});
    File.WriteAllText(args[1], rep);
    C("report lists both blocks, one IN FORCE", rep.Contains("Temporary blocks (self-set, can't be undone): ") && rep.Contains("(IN FORCE)") && rep.Split(new[]{" to "},StringSplitOptions.None).Length>=3);
    C("report: right now NOT allowed because of the temporary block", nowInBlock && rep.Contains("NOT allowed (temporary block)"));
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(@"SOFTWARE\CTEnforcer\Pause"))
      k.SetValue("State", "1;8;" + (now-M) + ";" + (now+60*M));
    string rep2 = (string)Ui.GetMethod("BuildReport",F).Invoke(null,new object[]{upol,null,DateTime.Now});
    C("report: self-set pause marks blocks [PAUSED] and lifts the temporary-block verdict", System.Text.RegularExpressions.Regex.IsMatch(rep2, @"Temporary blocks \(self-set, can't be undone\): .*\(IN FORCE\).*  \[PAUSED\]") && !rep2.Contains("NOT allowed (temporary block)"));
    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\CTEnforcer\Pause",false); } catch {}
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    Console.WriteLine("RESULT: "+pass+" passed, "+fail+" failed"); Environment.Exit(fail==0?0:1); } }
