// T7: pause (State format, stale removal, clock guard, approval text, website pause) and the request channel.
using System; using System.IO; using System.Reflection; using System.Collections.Generic; using System.Text;
using System.Web.Script.Serialization; using Microsoft.Win32;
static class T7 {
  static int pass=0, fail=0;
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
  const BindingFlags I = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  static Type Ui = typeof(CTRequest.UiPolicy).Assembly.GetType("CTRequest.RequestForm");
  static bool SParse(string s, out int sc, out long a, out long u){ object[] x={s,0,0L,0L}; bool r=(bool)Svc.GetMethod("ParsePauseState",F).Invoke(null,x); sc=(int)x[1]; a=(long)x[2]; u=(long)x[3]; return r; }
  static bool UParse(string s, out int sc, out long a, out long u){ object[] x={s,0,0L,0L}; bool r=(bool)Ui.GetMethod("ParsePauseState",F).Invoke(null,x); sc=(int)x[1]; a=(long)x[2]; u=(long)x[3]; return r; }
  static string ReadReq(Stream st,int max,int ms){ return (string)Svc.GetMethod("ReadRequestLine",F).Invoke(null,new object[]{st,max,ms}); }
  static string ReadReqBytes(byte[] b){ return ReadReq(new MemoryStream(b),64,1000); }
  static string Handle(object svc, CTEnforcer.Policy p, string sid, string line){ return (string)Svc.GetMethod("HandleRequest",I).Invoke(svc,new object[]{p,sid,line}); }
  // A stream whose reads never complete (a client that connects and sends nothing).
  sealed class Never : Stream {
    sealed class AR : IAsyncResult { public System.Threading.ManualResetEvent E = new System.Threading.ManualResetEvent(false);
      public object AsyncState { get { return null; } } public System.Threading.WaitHandle AsyncWaitHandle { get { return E; } }
      public bool CompletedSynchronously { get { return false; } } public bool IsCompleted { get { return false; } } }
    public override IAsyncResult BeginRead(byte[] b,int o,int c,AsyncCallback cb,object st){ return new AR(); }
    public override int EndRead(IAsyncResult r){ return 0; }
    public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
    public override long Length { get { return 0; } } public override long Position { get { return 0; } set {} }
    public override void Flush(){} public override int Read(byte[] b,int o,int c){ throw new NotSupportedException(); }
    public override long Seek(long o, SeekOrigin so){ return 0; } public override void SetLength(long v){} public override void Write(byte[] b,int o,int c){} }
  static string Safe(string s){ return (string)Ui.GetMethod("SafeAccountText",F).Invoke(null,new object[]{s,true}); }
  static string SafeNoSp(string s){ return (string)Ui.GetMethod("SafeAccountText",F).Invoke(null,new object[]{s,false}); }
  static int SRead(CTEnforcer.Policy p, out string stale){ string live; return SRead2(p,out stale,out live); }
  static int SRead2(CTEnforcer.Policy p, out string stale, out string live){ object[] x={p,0L,null,null}; int r=(int)Svc.GetMethod("ReadPause",F).Invoke(null,x); stale=(string)x[2]; live=(string)x[3]; return r; }
  static int Guard(object svc,int scope,string live,long now){ return (int)Svc.GetMethod("GuardPauseClock",I).Invoke(svc,new object[]{scope,live,now}); }
  static string ScopeArg(int s){ return (string)Ui.GetMethod("ScopeArg",F).Invoke(null,new object[]{s}); }
  static int ScopeFromArg(string s){ return (int)Ui.GetMethod("ScopeFromArg",F).Invoke(null,new object[]{s}); }
  const string Key = @"SOFTWARE\CTEnforcer\Pause";
  static void SetState(string v){ using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Key)) { if (v==null) k.DeleteValue("State",false); else k.SetValue("State", v); } }
  static string GetState(){ using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Key,false)) return k==null?null:(k.GetValue("State") as string); }
  static string St(int sc,long a,long u){ return "1;"+sc+";"+a+";"+u; }

  static void Main(string[] args){
    int sc; long a,u;
    // ---- State parsing ----
    C("parse valid", SParse("1;7;123;456",out sc,out a,out u) && sc==7 && a==123 && u==456);
    string[] bad = { null, "", "1;0;1;2", "1;32;1;2", "2;7;1;2", "1;7;-1;2", "1;7;1;2;3", " 1;7;1;2", "1;+7;1;2", "1;7;1; 2",
                     "1;7;99999999999999999999;2", "1;7;0;2", "1;7;1;0", "1;7;1", "1,7,1,2", "1;7;1;2\n", "1;7;1;" + new string('9',70) };
    int nb=0; foreach (string b in bad) if (SParse(b,out sc,out a,out u)) { nb++; Console.WriteLine("    accepted: "+b); }
    C("parse rejects "+bad.Length+" malformed values", nb==0);
    Random r = new Random(11); int pd=0; string alpha="0123456789;;;-+ 1x";
    for (int i=0;i<20000;i++){ StringBuilder sb=new StringBuilder(); int n=r.Next(0,30); for(int j=0;j<n;j++) sb.Append(alpha[r.Next(alpha.Length)]);
      if (r.Next(3)==0) sb = new StringBuilder("1;"+r.Next(-3,40)+";"+r.Next(-5,1000000)+";"+r.Next(-5,1000000));
      string s=sb.ToString(); int s1,s2; long a1,a2,u1,u2;
      if (SParse(s,out s1,out a1,out u1)!=UParse(s,out s2,out a2,out u2) || s1!=s2 || a1!=a2 || u1!=u2) pd++; }
    C("UI ParsePauseState == service on 20000 fuzz values ("+pd+" diffs)", pd==0);

    var pol = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0]));
    C("policy.json has no LiftBrowserInternals any more", !File.ReadAllText(args[0]).Contains("LiftBrowserInternals"));

    // ---- request channel: line reading ----
    C("line: FORFEIT\\n", ReadReqBytes(Encoding.ASCII.GetBytes("FORFEIT\n"))=="FORFEIT");
    C("line: CRLF accepted", ReadReqBytes(Encoding.ASCII.GetBytes("ENDPAUSE\r\n"))=="ENDPAUSE");
    C("line: no newline -> nothing", ReadReqBytes(Encoding.ASCII.GetBytes("FORFEIT"))==null);
    C("line: longer than 64 -> nothing", ReadReqBytes(Encoding.ASCII.GetBytes(new string('A',65)+"\n"))==null);
    C("line: exactly 64 ok", ReadReqBytes(Encoding.ASCII.GetBytes(new string('A',64)+"\n"))==new string('A',64));
    C("line: control character -> nothing", ReadReqBytes(Encoding.ASCII.GetBytes("FOR\u0001FEIT\n"))==null);
    C("line: non-ASCII -> nothing", ReadReqBytes(Encoding.UTF8.GetBytes("FORFEIT\u00e9\n"))==null);
    var sw = System.Diagnostics.Stopwatch.StartNew(); string silent = ReadReq(new Never(),64,300); sw.Stop();
    C("line: a client that sends nothing is dropped on time ("+sw.ElapsedMilliseconds+" ms)", silent==null && sw.ElapsedMilliseconds < 2000);
    var ms = new MemoryStream(); Svc.GetMethod("Reply",F).Invoke(null,new object[]{ms,"OK Line one\nline two \u00e9"}); ms.Position=0;
    string back = (string)Ui.GetMethod("ReadLine",F).Invoke(null,new object[]{ms,1024,1000});
    C("reply: one line, line breaks flattened, read back by the window", back=="OK Line one line two \u00e9");

    // ---- request channel: dispatch (Mono registry) ----
    object hs = Activator.CreateInstance(Svc); string me = "S-1-5-21-1-2-3-1001";
    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\CTEnforcer\Forfeits", false); } catch {}
    C("dispatch: no rules -> refused", Handle(hs,null,me,"FORFEIT").StartsWith("NO The rules"));
    pol.EnableSaturdayForfeit = true;
    string f1 = Handle(hs,pol,me,"FORFEIT"), f2 = Handle(hs,pol,me,"FORFEIT");
    C("dispatch: FORFEIT records the next Saturday ("+f1+")", f1.StartsWith("OK Recorded: Saturday "));
    C("dispatch: FORFEIT again says already forfeited", f2.StartsWith("OK Saturday ") && f2.Contains("already"));
    pol.EnableSaturdayForfeit = false;
    C("dispatch: FORFEIT with the feature off -> refused", Handle(hs,pol,me,"FORFEIT").StartsWith("NO "));
    pol.EnableSaturdayForfeit = true;
    long M0 = TimeSpan.TicksPerMinute, n0 = DateTime.UtcNow.ToFileTimeUtc();
    SetState(St(31, n0-M0, n0+60*M0));
    C("dispatch: ENDPAUSE ends a pause", Handle(hs,pol,me,"ENDPAUSE").StartsWith("OK The pause has ended") && GetState()==null);
    C("dispatch: ENDPAUSE with none set", Handle(hs,pol,me,"ENDPAUSE")=="OK No pause was set.");
    pol.Pause.Enabled = false; SetState(St(31, n0-M0, n0+60*M0));
    C("dispatch: ENDPAUSE works even with Pause.Enabled off", Handle(hs,pol,me,"ENDPAUSE").StartsWith("OK The pause has ended") && GetState()==null);
    pol.Pause.Enabled = true;
    C("dispatch: DOWNLOADS from an account not listed -> refused", Handle(hs,pol,me,"DOWNLOADS-3-60")=="NO This account isn't listed for download restriction.");
    string[] junk = { "DOWNLOADS-3-60.txt", "FORFEIT ", "forfeit", "", "ENDPAUSE now", "SETPAUSE 31 60", "DOWNLOADS-0-60" };
    int jn=0; foreach (string x in junk) if (Handle(hs,pol,me,x)!="NO Unknown request.") { jn++; Console.WriteLine("    not refused: '"+x+"'"); }
    C("dispatch: "+junk.Length+" malformed or unknown lines refused (no way to START a pause)", jn==0);

    // ---- website pause lifts everything ----
    var wp = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>("{\"WebsiteBlocks\":[{\"Domains\":[\"a.example\",\"edge://flags\",\"file://*\"],\"Method\":\"urlblocklist\"}]}");
    object ws = Activator.CreateInstance(Svc); MethodInfo ewb = Svc.GetMethod("EnforceWebsiteBlocks",I);
    Func<int> ublCount = delegate { using (RegistryKey k = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Policies\Microsoft\Edge\URLBlocklist",false)) return k==null?0:k.ValueCount; };
    ewb.Invoke(ws,new object[]{wp,false}); int c1=ublCount();
    ewb.Invoke(ws,new object[]{wp,true});  int c2=ublCount();
    ewb.Invoke(ws,new object[]{wp,false}); int c3=ublCount();
    C("website pause: 3 entries -> none (browser pages too) -> 3 again ("+c1+"/"+c2+"/"+c3+")", c1==3 && c2==0 && c3==3);
    try { Registry.LocalMachine.DeleteSubKeyTree(@"SOFTWARE\Policies\Microsoft\Edge", false); } catch {}

    // ---- approval-box text ----
    C("safe: plain names pass", Safe("UserA")=="UserA" && Safe("UserB")=="UserB" && Safe("Sample User")=="Sample User");
    C("safe: line breaks rejected", Safe("UserA\n\nRoutine update")=="?" && Safe("a\rb")=="?");
    C("safe: unverified fallback refuses spaces", SafeNoSp("UserA")=="UserA" && SafeNoSp("Routine update")=="?");
    int ra=0; for (int sc2=1; sc2<=31; sc2++) if (ScopeFromArg(ScopeArg(sc2))!=sc2) ra++;
    C("scope words round-trip for all 31 scopes ("+ra+" bad)", ra==0 && ScopeArg(31)=="web,signin,titles,self,apps");
    C("scope words: unknown / repeated / empty / case refused", ScopeFromArg("web,web")==0 && ScopeFromArg("WEB")==0 && ScopeFromArg("foo")==0
      && ScopeFromArg("")==0 && ScopeFromArg("web,")==0 && ScopeFromArg(null)==0 && ScopeFromArg("31")==0);
    C("safe: long / empty / quote / blank rejected", Safe(new string('a',21))=="?" && Safe("")=="?" && Safe(null)=="?" && Safe("x\"y")=="?" && Safe("   ")=="?");

    // ---- ledger (Mono registry) ----
    long M = TimeSpan.TicksPerMinute, now = DateTime.UtcNow.ToFileTimeUtc(); string stale;
    try { Registry.LocalMachine.DeleteSubKeyTree(Key, false); } catch {}
    C("no key -> not paused", SRead(pol,out stale)==0 && stale==null);
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Key)) { k.SetValue("Scope",31); k.SetValue("UntilUtc",now+60*M); k.SetValue("SetAtUtc",now); }
    C("old 3-value layout (no State) -> not paused", SRead(pol,out stale)==0 && stale==null);
    SetState(St(1, now-M, now+60*M));
    C("active State -> web paused, not stale", SRead(pol,out stale)==1 && stale==null);
    var upol = new JavaScriptSerializer().Deserialize<CTRequest.UiPolicy>(File.ReadAllText(args[0]));
    string rep = (string)Ui.GetMethod("BuildReport",F).Invoke(null,new object[]{upol,null,DateTime.Now});
    File.WriteAllText(args[1], rep);
    C("report: paused shared rule shows nothing blocked", rep.Contains("Right now: PAUSED - nothing blocked"));
    C("report: no 'stay blocked' wording left", !rep.Contains("stay blocked") && !rep.Contains("browser-internal entries"));
    C("report: blocked-now totals are zero while paused", rep.Contains("UserA 0") && rep.Contains("UserB 0"));
    SetState(St(1, now-90*M, now-30*M));
    string raw = GetState();
    C("expired State -> not paused and reported stale", SRead(pol,out stale)==0 && stale==raw);
    object svc = Activator.CreateInstance(Svc);
    Svc.GetMethod("RemoveStalePause",I).Invoke(svc,new object[]{stale});
    C("expired State removed by the service", GetState()==null);
    SetState(St(4, now+10*M, now+70*M));
    C("State set >5 min in the future -> not paused, stale", SRead(pol,out stale)==0 && stale!=null);
    string futureStale = stale;
    SetState(St(4, now, now+30*M));                       // an admin writes a NEW pause before removal runs
    Svc.GetMethod("RemoveStalePause",I).Invoke(svc,new object[]{futureStale});
    C("removal never deletes a newer pause", GetState()==St(4, now, now+30*M) && SRead(pol,out stale)==4);
    SetState(St(1, now-10*M, now+5000*M));
    C("State still capped at SetAt + MaxMinutes", SRead(pol,out stale)==1);
    SetState(St(1, now-1441*M, now+5000*M));
    C("cap passed -> not paused, stale", SRead(pol,out stale)==0 && stale!=null);
    pol.Pause.Enabled = false; SetState(St(1, now-M, now+60*M));
    C("Pause.Enabled=false -> ignored, never removed", SRead(pol,out stale)==0 && stale==null);
    // ---- running pause vs. the clock (high-water mark) ----
    pol.Pause.Enabled = true;
    try { Registry.LocalMachine.DeleteSubKeyTree(Key, false); } catch {}
    string A = St(1|16, now-M, now+120*M); SetState(A);
    object g = Activator.CreateInstance(Svc); string live;
    int s0 = SRead2(pol,out stale,out live);
    C("live State reported for a running pause", s0==17 && live==A && stale==null);
    C("guard: pause in force at the real time", Guard(g,17,A,now)==17);
    C("guard: 1 min back (time sync) still paused", Guard(g,17,A,now-M)==17);
    C("guard: forward is fine", Guard(g,17,A,now+30*M)==17);
    C("guard: 3 min behind the latest time seen ends the pause", Guard(g,17,A,now+27*M)==0 && GetState()==null);
    SetState(A);                                          // even if the same record came back
    C("guard: that exact pause never counts again in this run", Guard(g,17,A,now+40*M)==0);
    string B = St(1, now, now+60*M); SetState(B);
    C("guard: a NEW pause after it works", Guard(g,1,B,now+M)==1);
    object g2 = Activator.CreateInstance(Svc);            // service restart / reboot
    C("guard: mark survives a restart (clock set back 10 min across it)", Guard(g2,1,B,now-9*M)==0 && GetState()==null);
    string Cs = St(4, now-20*M, now+60*M); SetState(Cs);
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Key)) k.SetValue("Seen", B + "|" + (now+60*M));   // a stale mark of ANOTHER pause
    object g3 = Activator.CreateInstance(Svc);
    C("guard: a different pause ignores another pause's mark", Guard(g3,4,Cs,now)==4 && GetState()==Cs);
    string seen; using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Key,false)) seen = k.GetValue("Seen") as string;
    C("guard: writes its own mark for the pause in force", seen == Cs + "|" + now);
    C("guard: not paused -> 0 and resets", Guard(g3,0,null,now)==0);
    try { Registry.LocalMachine.DeleteSubKeyTree(Key, false); } catch {}
    Console.WriteLine("RESULT: "+pass+" passed, "+fail+" failed"); Environment.Exit(fail==0?0:1); } }
