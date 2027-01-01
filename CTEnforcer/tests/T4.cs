using System; using System.Reflection; using CTEnforcer;
static class T4 {
  static int pass=0, fail=0;
  static bool In(ScheduleWindow[] w, DateTime t) { return (bool)typeof(CTEnforcerService).GetMethod("InAnyWindow", BindingFlags.NonPublic|BindingFlags.Static).Invoke(null, new object[]{w,t}); }
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  static ScheduleWindow W(int[] d, string s, string e){ ScheduleWindow w=new ScheduleWindow(); w.Days=d; w.Start=s; w.End=e; return w; }
  static void Main(){
    // 2026-11-20 is a Friday (5), 11-21 Saturday (6)
    ScheduleWindow[] span = { W(new[]{5}, "22:00", "02:00") };
    C("Fri 23:00 in Fri-night window", In(span, new DateTime(2026,11,20,23,0,0)));
    C("Sat 01:00 in Fri-night window (after midnight)", In(span, new DateTime(2026,11,21,1,0,0)));
    C("Fri 01:00 NOT in (that's Thu night)", !In(span, new DateTime(2026,11,20,1,0,0)));
    C("Sat 23:00 NOT in", !In(span, new DateTime(2026,11,21,23,0,0)));
    C("Sat 02:00 NOT in (end exclusive)", !In(span, new DateTime(2026,11,21,2,0,0)));
    ScheduleWindow[] every = { W(null, "22:00", "02:00") };
    C("no Days: any night", In(every, new DateTime(2026,11,18,1,30,0)) && In(every, new DateTime(2026,11,18,22,30,0)));
    // windows like the example policy's (none spans midnight), against a simple model
    ScheduleWindow[] pol = { W(new[]{0,1,2,3,4,5,6},"08:00","09:00"), W(new[]{0,1,2,3,4,5,6},"18:00","19:00"), W(new[]{6},"08:00","19:00") };
    int diffs = 0;
    for (int day=15; day<=21; day++) for (int m=0; m<1440; m++) {
      DateTime t = new DateTime(2026,11,day,0,0,0).AddMinutes(m);
      bool want = (t.Hour==8) || (t.Hour==18) || (t.DayOfWeek==DayOfWeek.Saturday && t.Hour>=8 && t.Hour<19);
      if (In(pol,t)!=want) diffs++; }
    C("example hours: every minute of a week matches the model ("+diffs+" diffs)", diffs==0);
    C("Start==End never active", !In(new[]{W(null,"05:00","05:00")}, new DateTime(2026,11,18,5,0,0)));
    Console.WriteLine("RESULT: "+pass+" passed, "+fail+" failed"); Environment.Exit(fail==0?0:1); } }
