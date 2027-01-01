using System; using System.IO; using System.Reflection; using System.Collections.Generic;
using System.Web.Script.Serialization;
static class T6 {
  static int pass=0, fail=0;
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  static Type Ui = typeof(CTRequest.UiPolicy).Assembly.GetType("CTRequest.RequestForm");
  static int Svc_P(int sc,long u,long s,int max,long now,out long eff){ object[] a={sc,u,s,max,now,0L}; int r=(int)Svc.GetMethod("PauseScopeNow",F).Invoke(null,a); eff=(long)a[5]; return r; }
  static int Ui_P(int sc,long u,long s,int max,long now,out long eff){ object[] a={sc,u,s,max,now,0L}; int r=(int)Ui.GetMethod("PauseScopeNow",F).Invoke(null,a); eff=(long)a[5]; return r; }
  static void Main(string[] args){
    long M = TimeSpan.TicksPerMinute, now = DateTime.UtcNow.ToFileTimeUtc(); long e;
    C("no pause -> 0", Svc_P(0, now+60*M, now, 1440, now, out e)==0);
    C("active pause -> scope", Svc_P(7, now+60*M, now-5*M, 1440, now, out e)==7 && e==now+60*M);
    C("expired -> 0", Svc_P(7, now-1, now-90*M, 1440, now, out e)==0);
    C("capped at SetAt+Max", Svc_P(1, now+5000*M, now-10*M, 60, now, out e)==1 && e==now+50*M);
    C("cap reached -> 0", Svc_P(1, now+5000*M, now-61*M, 60, now, out e)==0);
    C("setAt in the future -> 0", Svc_P(1, now+60*M, now+30*M, 1440, now, out e)==0);
    C("missing setAt -> 0", Svc_P(1, now+60*M, 0, 1440, now, out e)==0);
    C("bits outside 31 dropped", Svc_P(32|2, now+60*M, now, 1440, now, out e)==2);
    C("max<=0 -> 1440 default", Svc_P(1, now+3000*M, now, 0, now, out e)==1 && e==now+1440*M);
    // UI mirror == service, random
    Random rnd = new Random(7); int diff=0;
    for (int i=0;i<20000;i++){ int sc=rnd.Next(-5,70); long u=now+rnd.Next(-3000,3000)*M; long s=now+rnd.Next(-3000,30)*M; if(rnd.Next(10)==0)s=0; int mx=rnd.Next(-2,3000);
      long e1,e2; if (Svc_P(sc,u,s,mx,now,out e1)!=Ui_P(sc,u,s,mx,now,out e2) || e1!=e2) diff++; }
    C("UI PauseScopeNow == service on 20000 random cases ("+diff+" diffs)", diff==0);
    // UI InAnyWindow == service InAnyWindow, random windows and times
    MethodInfo sIn = Svc.GetMethod("InAnyWindow",F), uIn = Ui.GetMethod("InAnyWindow",F);
    int wd=0; string[] hm = {"00:00","02:00","08:00","09:00","12:00","18:00","19:00","22:00","23:59","05:00","bad","24:00"};
    for (int i=0;i<20000;i++){
      int k=rnd.Next(1,3); var sw=new CTEnforcer.ScheduleWindow[k]; var uw=new CTRequest.UiWindow[k];
      for(int j=0;j<k;j++){ int[] days = rnd.Next(3)==0? null : new int[]{rnd.Next(7), rnd.Next(7)}; string a=hm[rnd.Next(hm.Length)], b=hm[rnd.Next(hm.Length)];
        sw[j]=new CTEnforcer.ScheduleWindow{Days=days,Start=a,End=b}; uw[j]=new CTRequest.UiWindow{Days=days,Start=a,End=b}; }
      DateTime t = new DateTime(2026,11,22).AddMinutes(rnd.Next(0,7*1440));
      if ((bool)sIn.Invoke(null,new object[]{sw,t}) != (bool)uIn.Invoke(null,new object[]{uw,t})) wd++; }
    C("UI InAnyWindow == service on 20000 random cases ("+wd+" diffs)", wd==0);
    // report from the policy file
    var pol = new JavaScriptSerializer().Deserialize<CTRequest.UiPolicy>(File.ReadAllText(args[0]));
    string rep = (string)Ui.GetMethod("BuildReport",F).Invoke(null,new object[]{pol,null,new DateTime(2026,11,29,23,40,0)});
    File.WriteAllText(args[1], rep);
    C("report mentions every account", rep.Contains("UserA") && rep.Contains("UserB"));
    C("report has the shared rule's entry count", rep.Contains(pol.UserWebRules[0].Domains.Length + " entries"));
    C("report: Sun 23:40 UserB outside hours", rep.Contains("NOT allowed"));
    C("report: UserA timed rule blocked at 23:40", rep.Contains(pol.UserWebRules[1].Domains[0]));
    Console.WriteLine("RESULT: "+pass+" passed, "+fail+" failed"); Environment.Exit(fail==0?0:1); } }
