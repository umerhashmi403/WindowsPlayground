// T9: download restriction with a wait ("starts in x minutes"): parsing, scheduling, promotion, no undo.
using System; using System.IO; using System.Reflection; using System.Collections.Generic;
using System.Web.Script.Serialization; using Microsoft.Win32;
static class T9 {
  static int pass=0, fail=0;
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
  const BindingFlags I = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  static Type Ui = typeof(CTRequest.UiPolicy).Assembly.GetType("CTRequest.RequestForm");
  const string Root = @"SOFTWARE\CTEnforcer\DownloadRestrict";
  static bool PD(string s, out int lv, out long m, out long d){ object[] a={s,0,0L,0L}; bool r=(bool)Svc.GetMethod("TryParseDelayedDownloadRequest",F).Invoke(null,a); lv=(int)a[1]; m=(long)a[2]; d=(long)a[3]; return r; }
  static bool PI(string s){ object[] a={s,0,0L}; return (bool)Svc.GetMethod("TryParseDownloadRequest",F).Invoke(null,a); }
  static bool Sched(string sid,int lv,long s,long e,long now){ return (bool)Svc.GetMethod("DlSchedule",F).Invoke(null,new object[]{sid,lv,s,e,now}); }
  static int Eff(string sid,long now,out long until){ object[] a={sid,now,0L}; int r=(int)Svc.GetMethod("DlEffectiveLevel",F).Invoke(null,a); until=(long)a[2]; return r; }
  static List<string> Names(string sid){ var r=new List<string>(); using (RegistryKey k=Registry.LocalMachine.OpenSubKey(Root+@"\"+sid,false)) if (k!=null) r.AddRange(k.GetValueNames()); return r; }
  static long Val(string sid,string n){ using (RegistryKey k=Registry.LocalMachine.OpenSubKey(Root+@"\"+sid,false)) return k==null?0:Convert.ToInt64(k.GetValue(n)??0L); }

  static void Main(string[] args){
    int lv; long m, d, M=TimeSpan.TicksPerMinute;
    // ---- parsing ----
    C("parse DOWNLOADS-3-2h-IN-30", PD("DOWNLOADS-3-2h-IN-30",out lv,out m,out d) && lv==3 && m==120 && d==30);
    C("parse -IN-0 (start now)", PD("DOWNLOADS-1-45m-IN-0",out lv,out m,out d) && lv==1 && m==45 && d==0);
    C("parse 2 days starting in 99999 min", PD("DOWNLOADS-4-2d-IN-99999",out lv,out m,out d) && m==2880 && d==99999);
    string[] bad = { "DOWNLOADS-3-2h-IN-", "DOWNLOADS-3-2h-IN-100000", "DOWNLOADS-3-2h-in-30", "DOWNLOADS-3-2h-IN-30\n", "DOWNLOADS-5-2h-IN-30",
                     "DOWNLOADS-3-0-IN-30", "DOWNLOADS-3-2h-IN--5", "DOWNLOADS-3-2h-IN-30 ", "DOWNLOADS-3-2h-IN-3.5", "DOWNLOADS-3-IN-30", "DOWNLOADS-3-2h", "" , null };
    int nb=0; foreach (string b in bad) if (PD(b,out lv,out m,out d)) { nb++; Console.WriteLine("    accepted: "+b); }
    C("parse rejects "+bad.Length+" malformed or plain lines", nb==0);
    C("the immediate parser still rejects the -IN- form", !PI("DOWNLOADS-3-2h-IN-30"));
    MethodInfo line = Ui.GetMethod("DownloadRequestLine",F); int rt=0;
    foreach (int l in new[]{1,2,3,4}) foreach (string u in new[]{"minutes","hours","days"}) foreach (long x in new long[]{1,30,1440,99999}) {
      string ln=(string)line.Invoke(null,new object[]{l,2L,u}) + "-IN-" + x;
      long want = 2*(u=="days"?1440:u=="hours"?60:1);
      if (!PD(ln,out lv,out m,out d) || lv!=l || m!=want || d!=x) { rt++; Console.WriteLine("    mismatch "+ln); } }
    C("window's delayed request line round-trips (48 cases, "+rt+" bad)", rt==0);

    // ---- scheduling and promotion (Mono registry) ----
    string sid = "S-1-5-21-9-9-9-1001";
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    long now = DateTime.UtcNow.ToFileTimeUtc(), u2;
    C("schedule [now+10m, now+70m) at level 3", Sched(sid,3,now+10*M,now+70*M,now) && Names(sid).Contains("P3-"+(now+10*M)));
    C("before the start: nothing in force", Eff(sid,now,out u2)==0 && Names(sid).Contains("P3-"+(now+10*M)));
    C("at the start: level 3 in force until the scheduled end", Eff(sid,now+10*M,out u2)==3 && u2==now+70*M);
    C("... promoted into L3 and the scheduled entry removed", Val(sid,"L3")==now+70*M && !Names(sid).Contains("P3-"+(now+10*M)));
    C("ends on time", Eff(sid,now+70*M,out u2)==0);
    // an existing longer restriction is never shortened by a promotion
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    Svc.GetMethod("DlRaise",F).Invoke(null,new object[]{sid,3,now+500*M});
    Sched(sid,3,now+10*M,now+20*M,now);
    C("promotion keeps a longer immediate restriction", Eff(sid,now+15*M,out u2)==3 && u2==now+500*M);
    // a scheduled entry that ended while the service was off is just dropped
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    Sched(sid,2,now+10*M,now+20*M,now);
    C("missed entirely (service off): nothing in force", Eff(sid,now+30*M,out u2)==0 && !Names(sid).Contains("P2-"+(now+10*M)));
    C("... its end is kept (moved to L2) for 30 days, then dropped", Val(sid,"L2")==now+20*M && Eff(sid,now+31L*24*60*M,out u2)==0 && Names(sid).Count==0);
    // a clock set 10 days ahead for one tick must not erase anything for good
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    Svc.GetMethod("DlRaise",F).Invoke(null,new object[]{sid,2,now+100*M});
    Sched(sid,3,now+60*M,now+120*M,now);
    long D10 = now + 10L*24*60*M;
    C("clock 10 days ahead: nothing in force while it is wrong", Eff(sid,D10,out u2)==0);
    C("clock back to normal: the immediate level-2 restriction is in force again", Eff(sid,now+M,out u2)==3 || Eff(sid,now+M,out u2)==2);
    C("... and the scheduled one is kept (it starts early: stricter, never looser)", Eff(sid,now+2*M,out u2)==3 && u2==now+120*M);
    // strictest wins across a scheduled and an immediate level
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    Svc.GetMethod("DlRaise",F).Invoke(null,new object[]{sid,4,now+100*M});
    Sched(sid,3,now+5*M,now+15*M,now);
    C("strictest level wins once the scheduled one starts", Eff(sid,now+M,out u2)==4 && Eff(sid,now+6*M,out u2)==3 && Eff(sid,now+16*M,out u2)==4);
    // merging per level, levels kept apart
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    Sched(sid,3,now+10*M,now+40*M,now); Sched(sid,3,now+30*M,now+90*M,now); Sched(sid,2,now+20*M,now+25*M,now);
    var names = Names(sid);
    C("overlapping schedules at one level merge into their union", names.Contains("P3-"+(now+10*M)) && Val(sid,"P3-"+(now+10*M))==now+90*M && names.Count==2);
    C("a schedule at another level stays separate", names.Contains("P2-"+(now+20*M)));
    // full per-level queue merges instead of refusing; all scheduled time kept
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    bool allOk=true; for (int i=0;i<13;i++) allOk &= Sched(sid,3,now+(10*i+5)*M,now+(10*i+6)*M,now);
    C("13th schedule at a level with 12 queued is accepted (merged)", allOk && Names(sid).Count==12);
    bool covered=true; for (int i=0;i<13;i++) { long t=now+(10*i+5)*M; if (Eff(sid,t,out u2)!=3) covered=false; }
    // Eff() promotes as it goes, so walk forward in time only (above) -- every scheduled minute was in force
    C("... and every scheduled minute is still in force", covered);

    // ---- request handling ----
    var pol = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0]));
    C("policy: MaxDelayMinutes 1440", pol.DownloadRestrict.MaxDelayMinutes==1440);
    object svc = Activator.CreateInstance(Svc);
    MethodInfo h = Svc.GetMethod("HandleRequest",I);
    string r1 = (string)h.Invoke(svc,new object[]{pol,sid,"DOWNLOADS-3-2h-IN-30"});
    C("unlisted account refused for a delayed request too", r1=="NO This account isn't listed for download restriction.");
    string meSid = (string)Svc.GetMethod("SidForUser",F).Invoke(null,new object[]{Environment.UserName});
    if (meSid != null) {
      pol.DownloadRestrict.Users = new[]{ Environment.UserName };
      try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+meSid,false); } catch {}
      string ok = (string)h.Invoke(svc,new object[]{pol,meSid,"DOWNLOADS-3-2h-IN-30"});
      C("listed account: delayed request recorded ("+ok+")", ok.StartsWith("OK Block ALL downloads from ") && ok.EndsWith("This can't be undone."));
      string far = (string)h.Invoke(svc,new object[]{pol,meSid,"DOWNLOADS-3-2h-IN-1441"});
      C("start later than MaxDelayMinutes refused", far.StartsWith("NO The latest start"));
      string zero = (string)h.Invoke(svc,new object[]{pol,meSid,"DOWNLOADS-3-2h-IN-0"});
      C("-IN-0 is applied at once like the plain form", zero.StartsWith("OK Block ALL downloads until "));
      string[] undo = { "DOWNLOADS-0-2h-IN-30", "DOWNLOADS-3-2h-IN-30-CANCEL", "UNDOWNLOADS", "DOWNLOADS-CANCEL" };
      int un=0; foreach (string x in undo) if ((string)h.Invoke(svc,new object[]{pol,meSid,x})!="NO Unknown request.") un++;
      C("no request removes a scheduled restriction", un==0 && Names(meSid).Exists(n => n.StartsWith("P3-")));
      try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+meSid,false); } catch {}
    } else Console.WriteLine("  (account lookup unavailable on this system: checks via the listed account skipped; RecordDownloadRequest checked below)");
    // the part after the account match, called directly (works without account lookup)
    MethodInfo rec = Svc.GetMethod("RecordDownloadRequest",I);
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    string okd = (string)rec.Invoke(svc,new object[]{pol.DownloadRestrict,sid,"UserA",3,120L,30L});
    C("delayed request recorded ("+okd+")", okd.StartsWith("OK Block ALL downloads from ") && okd.EndsWith("This can't be undone.") && Names(sid).Exists(n => n.StartsWith("P3-")));
    C("... and not in force yet", Eff(sid,DateTime.UtcNow.ToFileTimeUtc(),out u2)==0);
    C("start later than MaxDelayMinutes refused", ((string)rec.Invoke(svc,new object[]{pol.DownloadRestrict,sid,"UserA",3,120L,1441L})).StartsWith("NO The latest start"));
    string z = (string)rec.Invoke(svc,new object[]{pol.DownloadRestrict,sid,"UserA",2,60L,0L});
    C("delay 0 applies at once ("+z+")", z.StartsWith("OK Block risky downloads until ") || (z.StartsWith("OK ") && z.Contains(" until ")));
    C("... in force immediately", Eff(sid,DateTime.UtcNow.ToFileTimeUtc(),out u2)==2);
    C("over MaxMinutes is cut, still scheduled", ((string)rec.Invoke(svc,new object[]{pol.DownloadRestrict,sid,"UserA",3,20000L,60L})).Contains("(cut to the longest allowed)"));
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}

    // ---- window status/report ----
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    Sched(sid,3,now+60*M,now+120*M,now);
    var sched = Ui.GetMethod("ScheduledLevels",F).Invoke(null,new object[]{sid}) as System.Collections.IList;
    C("window lists the scheduled restriction", sched != null && sched.Count==1);
    Sched(sid,2,DateTime.UtcNow.ToFileTimeUtc()-M,DateTime.UtcNow.ToFileTimeUtc()+30*M,DateTime.UtcNow.ToFileTimeUtc()-2*M);
    var act = (Dictionary<int,DateTime>)Ui.GetMethod("ActiveLevels",F).Invoke(null,new object[]{sid});
    C("a due-but-not-yet-promoted entry already shows as in force", act.ContainsKey(2));
    try { Registry.LocalMachine.DeleteSubKeyTree(Root+@"\"+sid,false); } catch {}
    Console.WriteLine("RESULT: "+pass+" passed, "+fail+" failed"); Environment.Exit(fail==0?0:1); } }
