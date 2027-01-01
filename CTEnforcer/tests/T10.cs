extern alias ui;
// T10: blocksets -- shared rules (CTBlocksets.cs), the service's requests and ledger, enforcement helpers,
// the request window's report and editor checks. Run with MONO_REGISTRY_PATH set; args: policy.json report.txt
using System; using System.IO; using System.Text; using System.Reflection; using System.Collections.Generic;
using System.Web.Script.Serialization; using Microsoft.Win32;
using CTEnforcerShared;   // the service's copy of the shared types (each program compiles its own; the window's is under alias ui)
static class T10 {
  static int pass=0, fail=0;
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
  const BindingFlags I = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  static Type Ui = typeof(ui::CTRequest.UiPolicy).Assembly.GetType("CTRequest.RequestForm");
  const string Key = @"SOFTWARE\CTEnforcer\Blocksets", LiveKey = @"SOFTWARE\CTEnforcer\LiveTitles", PauseKey = @"SOFTWARE\CTEnforcer\Pause";
  static long M = TimeSpan.TicksPerMinute, D = TimeSpan.TicksPerDay;
  static string[] Acc = { "UserA", "UserB" };

  static string Week(params int[] daySlotPairs){ ulong[] d = new ulong[7]; for (int i=0;i+1<daySlotPairs.Length;i+=2) d[daySlotPairs[i]] |= 1UL<<daySlotPairs[i+1]; return BlocksetLogic.FormatWeek(d); }
  static string WeekRange(int day, int a, int b){ ulong[] d = new ulong[7]; for (int i=a;i<b;i++) d[day] |= 1UL<<i; return BlocksetLogic.FormatWeek(d); }
  static Blockset W(string name, string week, long lockFt, string[] users, string[] apps, string[] titles, string[] sites){
    Blockset b = new Blockset(); b.Name=name; b.Kind="weekly"; b.Week=week; b.LockUntilUtc=lockFt; b.Users=users; b.Apps=apps; b.Titles=titles; b.Sites=sites; return b; }
  static string Shift(string w){ string[] g = w.Split(';'); g[0] += "0"; g[1] = g[1].Substring(1); return string.Join(";", g); }   // same length, groups of 13 and 11
  static Blockset Copy(Blockset b){ return BlocksetLogic.FromJson(BlocksetLogic.ToJson(b)); }
  static string[] A(params string[] s){ return s; }
  static string Build(CTEnforcer.BlocksetPolicy bp, BlocksetEdit e, Blockset ex, int count, long now, out Blockset r){
    object[] a = { bp, e, ex, count, now, "PC\\UserA", null }; string err = (string)Svc.GetMethod("BuildBlockset",F).Invoke(null,a); r = (Blockset)a[6]; return err; }
  static BlocksetEdit EditOf(Blockset b){ BlocksetEdit e = new BlocksetEdit(); e.Id=b.Id; e.Rev=b.Rev; e.Name=b.Name; e.Users=b.Users; e.Apps=b.Apps; e.Titles=b.Titles; e.Sites=b.Sites; e.Kind=b.Kind; e.Week=b.Week; e.LockUntilUtc=b.LockUntilUtc; return e; }
  static string Line(BlocksetEdit e){ return "BLOCKSET-SAVE " + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(e))); }
  static string Handle(object svc, CTEnforcer.Policy p, string line){ return (string)Svc.GetMethod("HandleRequest",I).Invoke(svc,new object[]{p,"S-1-5-21-1-2-3-1001",line}); }
  static string HandleAdmin(object svc, CTEnforcer.Policy p, string line){ return (string)Svc.GetMethod("HandleRequestFrom",I).Invoke(svc,new object[]{p,"S-1-5-21-1-2-3-500",line,true}); }
  static Blockset BlocksetFromEdit(BlocksetEdit e){ Blockset b=new Blockset(); b.Id="B1"; b.Name=e.Name; b.Users=e.Users; b.Apps=e.Apps; b.Titles=e.Titles; b.Sites=e.Sites; b.Kind=e.Kind; b.Week=e.Week; return b; }
  static List<Blockset> All(){ return BlocksetLogic.ReadAll(); }
  static Blockset One(string id){ foreach (Blockset b in All()) if (b.Id==id) return b; return null; }

  static string[] hugeApps(){ string[] a=new string[100]; for(int i=0;i<100;i++) a[i]="C:\\"+new string('p',250)+i.ToString("000")+".exe"; return a; }
  static string[] hugeTitles(){ string[] a=new string[100]; for(int i=0;i<100;i++) a[i]=new string('t',196)+i.ToString("000")+"*"; return a; }
  static string[] hugeSites(){ string[] a=new string[100]; for(int i=0;i<100;i++) a[i]=new string('s',196)+i.ToString("000")+"."; return a; }
  static void Main(string[] args){
    long now = DateTime.UtcNow.ToFileTimeUtc();
    ulong[] days;

    Console.WriteLine("== week grid ==");
    string w = Week(1,18, 1,19, 6,47);
    C("format/parse round-trip", BlocksetLogic.TryParseWeek(w, out days) && days[1]==(3UL<<18) && days[6]==(1UL<<47) && BlocksetLogic.FormatWeek(days)==w);
    C("format is 7 x 12 hex, ';'-separated", w.Length==90 && w.Split(';').Length==7);
    string[] badWeeks = { null, "", w.Substring(1), w+";", w.Replace(';',','), "G"+w.Substring(1), "1000000000000"+w.Substring(12).Substring(1), Shift(w) };
    int bw=0; foreach (string x in badWeeks) if (BlocksetLogic.TryParseWeek(x, out days)) { bw++; Console.WriteLine("    accepted week: "+x); }
    C("rejects malformed grids ("+badWeeks.Length+")", bw==0);
    C("FFFFFFFFFFFF = all 48 half-hours", BlocksetLogic.TryParseWeek("FFFFFFFFFFFF"+w.Substring(12), out days) && days[0]==(1UL<<48)-1);
    C("slot of 00:00 / 00:29 / 00:30 / 23:59", BlocksetLogic.SlotOf(new DateTime(2026,12,7,0,0,0))==0 && BlocksetLogic.SlotOf(new DateTime(2026,12,7,0,29,59))==0
      && BlocksetLogic.SlotOf(new DateTime(2026,12,7,0,30,0))==1 && BlocksetLogic.SlotOf(new DateTime(2026,12,7,23,59,0))==47);
    Blockset wk = W("x", WeekRange(1,18,24), 0, A("UserA"), A("a.exe"), null, null);   // Mon 09:00-12:00
    DateTime mon = new DateTime(2026,12,7,9,15,0);   // a Monday
    C("weekly: in force Mon 09:15", mon.DayOfWeek==DayOfWeek.Monday && BlocksetLogic.ActiveAt(wk, mon, now));
    C("weekly: start of slot inclusive (09:00), end exclusive (12:00)", BlocksetLogic.ActiveAt(wk, mon.Date.AddHours(9), now) && !BlocksetLogic.ActiveAt(wk, mon.Date.AddHours(12), now) && BlocksetLogic.ActiveAt(wk, mon.Date.AddHours(11).AddMinutes(59), now));
    C("weekly: not Tue 09:15, not Sun", !BlocksetLogic.ActiveAt(wk, mon.AddDays(1), now) && !BlocksetLogic.ActiveAt(wk, mon.AddDays(-1), now));
    C("weekly: unreadable grid => never in force", !BlocksetLogic.ActiveAt(W("x","junk",0,A("UserA"),A("a.exe"),null,null), mon, now));
    C("describe: Mon 09:00-12:00", BlocksetLogic.DescribeWeek(wk.Week)=="Mon 09:00-12:00");
    C("describe: whole day, two ranges, never", BlocksetLogic.DescribeWeek(WeekRange(0,0,48))=="Sun 00:00-24:00"
      && BlocksetLogic.DescribeWeek(Week(3,0, 3,47))=="Wed 00:00-00:30, 23:30-24:00" && BlocksetLogic.DescribeWeek(Week())=="never");
    Blockset once = new Blockset(); once.Kind="once"; once.StartUtc=now+10*M; once.EndUtc=now+70*M;
    C("once: start inclusive, end exclusive, nothing before", BlocksetLogic.ActiveAt(once, mon, now+10*M) && !BlocksetLogic.ActiveAt(once, mon, now+70*M) && !BlocksetLogic.ActiveAt(once, mon, now));
    C("lock: locked before, unlocked at the date, 0 = never locked", BlocksetLogic.IsLocked(W("x",w,now+M,null,null,null,null), now) && !BlocksetLogic.IsLocked(W("x",w,now,null,null,null,null), now) && !BlocksetLogic.IsLocked(W("x",w,0,null,null,null,null), now));

    Console.WriteLine("== validation ==");
    Blockset g = W("  Games  ", w, 0, A("USERA","UserA","UserB"), A("steam.exe","STEAM.EXE"," C:\\Games\\x.exe "), A("*Steam Browser*"), A("youtube.com"));
    string err = BlocksetLogic.Normalize(g, Acc);
    C("normalize: trims, canonical account names, de-duplicates ("+err+")", err==null && g.Name=="Games" && g.Users.Length==2 && g.Users[0]=="UserA" && g.Apps.Length==2 && g.Apps[1]=="C:\\Games\\x.exe");
    var bad = new List<KeyValuePair<string,Blockset>>();
    bad.Add(new KeyValuePair<string,Blockset>("no name", W(" ", w,0,A("UserA"),A("a.exe"),null,null)));
    bad.Add(new KeyValuePair<string,Blockset>("name too long", W(new string('n',61), w,0,A("UserA"),A("a.exe"),null,null)));
    bad.Add(new KeyValuePair<string,Blockset>("no account", W("n", w,0,A(),A("a.exe"),null,null)));
    bad.Add(new KeyValuePair<string,Blockset>("unlisted account", W("n", w,0,A("administrator"),A("a.exe"),null,null)));
    bad.Add(new KeyValuePair<string,Blockset>("nothing to block", W("n", w,0,A("UserA"),A(" "),A(),null)));
    bad.Add(new KeyValuePair<string,Blockset>("program without .exe", W("n", w,0,A("UserA"),A("steam"),null,null)));
    bad.Add(new KeyValuePair<string,Blockset>("program wildcard", W("n", w,0,A("UserA"),A("*.exe"),null,null)));
    bad.Add(new KeyValuePair<string,Blockset>("relative path", W("n", w,0,A("UserA"),A("Games\\x.exe"),null,null)));
    bad.Add(new KeyValuePair<string,Blockset>("path with ..", W("n", w,0,A("UserA"),A("C:\\a\\..\\x.exe"),null,null)));
    bad.Add(new KeyValuePair<string,Blockset>("forward slashes", W("n", w,0,A("UserA"),A("C:/a/x.exe"),null,null)));
    bad.Add(new KeyValuePair<string,Blockset>("title * only", W("n", w,0,A("UserA"),null,A("*"),null)));
    bad.Add(new KeyValuePair<string,Blockset>("title one literal", W("n", w,0,A("UserA"),null,A("*a*"),null)));
    bad.Add(new KeyValuePair<string,Blockset>("site with a space", W("n", w,0,A("UserA"),null,null,A("you tube.com"))));
    bad.Add(new KeyValuePair<string,Blockset>("control character", W("n", w,0,A("UserA"),null,A("ab\tc"),null)));
    string[] many = new string[101]; for (int i=0;i<101;i++) many[i]="s"+i+".com";
    bad.Add(new KeyValuePair<string,Blockset>("101 websites", W("n", w,0,A("UserA"),null,null,many)));
    bad.Add(new KeyValuePair<string,Blockset>("empty grid", W("n", Week(),0,A("UserA"),A("a.exe"),null,null)));
    Blockset bo = W("n", null,0,A("UserA"),A("a.exe"),null,null); bo.Kind="once"; bo.StartUtc=now; bo.EndUtc=now;
    bad.Add(new KeyValuePair<string,Blockset>("once with empty range", bo));
    Blockset bk = W("n", w,0,A("UserA"),A("a.exe"),null,null); bk.Kind="daily";
    bad.Add(new KeyValuePair<string,Blockset>("unknown kind", bk));
    int nb=0; foreach (var kv in bad) if (BlocksetLogic.Normalize(kv.Value, Acc)==null) { nb++; Console.WriteLine("    accepted: "+kv.Key); }
    C("normalize refuses "+bad.Count+" bad blocksets", nb==0);
    C("title with 2 ordinary characters is fine", BlocksetLogic.Normalize(W("n", w,0,A("UserA"),null,A("*ab*"),null), Acc)==null);
    string[] hundred = new string[100]; for (int i=0;i<100;i++) hundred[i]="s"+i+".com";
    C("100 websites is fine", BlocksetLogic.Normalize(W("n", w,0,A("UserA"),null,null,hundred), Acc)==null);

    Console.WriteLine("== stricter-only ==");
    Blockset ob = W("Games", WeekRange(1,18,24), now+D, A("UserA"), A("steam.exe"), A("*Steam*"), A("youtube.com"));
    Blockset nb2 = Copy(ob); nb2.Users=A("UserA","UserB"); nb2.Apps=A("STEAM.EXE","epic.exe"); nb2.Titles=A("*steam*","*Epic*"); nb2.Sites=A("youtube.com","twitch.tv"); nb2.Week=WeekRange(1,16,26); nb2.LockUntilUtc=now+2*D;
    C("adding everything is stricter", BlocksetLogic.CheckStricter(ob, nb2)==null);
    Blockset rn = Copy(ob); rn.Name = "Renamed";
    C("renaming counts as a change a lock forbids (the name is what an administrator is shown)", BlocksetLogic.CheckStricter(ob, rn)!=null);
    C("same blockset is stricter-or-equal", BlocksetLogic.CheckStricter(ob, Copy(ob))==null);
    Blockset t1=Copy(ob); t1.Users=A("UserB"); Blockset t2=Copy(ob); t2.Apps=A(); Blockset t3=Copy(ob); t3.Titles=null; Blockset t4=Copy(ob); t4.Sites=A("twitch.tv");
    Blockset t5=Copy(ob); t5.Week=WeekRange(1,18,23); Blockset t6=Copy(ob); t6.LockUntilUtc=now+D-1; Blockset t7=Copy(ob); t7.Kind="once";
    Blockset t8=Copy(ob); t8.Week=WeekRange(2,18,24);
    string[] why = { BlocksetLogic.CheckStricter(ob,t1), BlocksetLogic.CheckStricter(ob,t2), BlocksetLogic.CheckStricter(ob,t3), BlocksetLogic.CheckStricter(ob,t4),
                     BlocksetLogic.CheckStricter(ob,t5), BlocksetLogic.CheckStricter(ob,t6), BlocksetLogic.CheckStricter(ob,t7), BlocksetLogic.CheckStricter(ob,t8) };
    int nw=0; foreach (string x in why) if (x==null) nw++;
    C("loosening refused: account, program, title, website, a half-hour, lock sooner, kind, slot moved ("+string.Join(" | ",why)+")", nw==0);
    Blockset o1 = Copy(once); o1.Name="o"; o1.Users=A("UserA"); o1.Apps=A("a.exe"); o1.LockUntilUtc=once.EndUtc;
    Blockset o2 = Copy(o1); o2.EndUtc -= M; Blockset o3 = Copy(o1); o3.StartUtc += M;
    C("once: times can't change", BlocksetLogic.CheckStricter(o1,o2)!=null && BlocksetLogic.CheckStricter(o1,o3)!=null);

    Console.WriteLine("== matching & protection ==");
    C("app by name (any case), by full path only", BlocksetLogic.AppMatches("steam.exe", @"C:\S\Steam.EXE", "Steam.EXE")
      && BlocksetLogic.AppMatches(@"C:\S\steam.exe", @"c:\s\STEAM.exe", "STEAM.exe") && !BlocksetLogic.AppMatches(@"C:\S\steam.exe", @"D:\S\steam.exe", "steam.exe")
      && !BlocksetLogic.AppMatches("steam.exe", @"C:\S\steamwebhelper.exe", "steamwebhelper.exe") && !BlocksetLogic.AppMatches(@"C:\S\steam.exe", null, "steam.exe"));
    C("glob", BlocksetLogic.GlobMatch("Steam Browser - x", "*steam*browser*") && BlocksetLogic.GlobMatch("ab","a?") && !BlocksetLogic.GlobMatch("abc","a?") && !BlocksetLogic.GlobMatch(null,"*"));
    string win = @"C:\Windows";
    C("protected: High, System, unreadable integrity", BlocksetLogic.IsProtected(@"C:\G\x.exe","x.exe",0x3000,win,null,null) && BlocksetLogic.IsProtected(@"C:\G\x.exe","x.exe",0x4000,win,null,null) && BlocksetLogic.IsProtected(@"C:\G\x.exe","x.exe",-1,win,null,null));
    C("not protected: Medium or Low (AppContainer) program outside Windows", !BlocksetLogic.IsProtected(@"C:\G\x.exe","x.exe",0x2000,win,null,null) && !BlocksetLogic.IsProtected(@"C:\Program Files\WindowsApps\a\x.exe",null,0x1000,win,null,null));
    C("protected: under C:\\Windows (any case), unknown path", BlocksetLogic.IsProtected(@"c:\windows\system32\notepad.exe","notepad.exe",0x2000,win,null,null) && BlocksetLogic.IsProtected(null,"x.exe",0x2000,win,null,null) && BlocksetLogic.IsProtected("","x.exe",0x2000,win,null,null));
    C("not protected: a sibling folder C:\\Windows2", !BlocksetLogic.IsProtected(@"C:\Windows2\x.exe","x.exe",0x2000,win,null,null));
    C("protected names count only where installed: a renamed copy elsewhere isn't protected", !BlocksetLogic.IsProtected(@"C:\Users\u\ctrequest.exe",null,0x2000,win,null,null)
      && !BlocksetLogic.IsProtected(@"C:\Users\u\Explorer.EXE","Explorer.EXE",0x2000,win,null,null) && !BlocksetLogic.IsProtected(@"D:\x\ServiceHub.Helper.exe",null,0x2000,win,null,null)
      && BlocksetLogic.IsProtected(@"C:\Program Files\Other\ServiceHub.Helper.exe",null,0x2000,win,null,null) && BlocksetLogic.IsProtected(@"C:\Program Files (x86)\X\CTMsgHostEdge.exe",null,0x2000,win,null,null));
    Func<string,string> userOwns = delegate(string f){ return "S-1-5-21-1-2-3-1001"; }, tiOwns = delegate(string f){ return "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"; };
    C("Windows folder: TrustedInstaller-owned or unreadable owner protected; a user's own file there isn't", BlocksetLogic.IsProtected(@"C:\Windows\System32\cmd.exe",null,0x2000,win,null,tiOwns)
      && BlocksetLogic.IsProtected(@"C:\Windows\System32\cmd.exe",null,0x2000,win,null,null) && !BlocksetLogic.IsProtected(@"C:\Windows\System32\game.exe",null,0x2000,win,null,userOwns));
    Func<string,string> unreadable = delegate(string f){ return null; };
    C("Windows folder: an owner that can't be read (permissions changed by its user) isn't protected", !BlocksetLogic.IsProtected(@"C:\Windows\Somewhere\g.exe",null,0x2000,win,null,unreadable));
    C("Windows folders users can write to aren't protected", !BlocksetLogic.IsProtected(@"C:\Windows\Temp\game.exe",null,0x2000,win,null,tiOwns)
      && !BlocksetLogic.IsProtected(@"c:\windows\system32\spool\drivers\color\g.exe",null,0x2000,win,null,null) && !BlocksetLogic.IsProtected(@"C:\Windows\Tasks\g.exe",null,0x2000,win,null,null));
    C("protected: Cold Turkey's and CTEnforcer's folders", BlocksetLogic.IsProtected(@"C:\Program Files\Cold Turkey\Other.exe",null,0x2000,win,null,null)
      && BlocksetLogic.IsProtected(@"c:\program files (x86)\cold turkey\x.exe",null,0x2000,win,null,null) && BlocksetLogic.IsProtected(@"C:\Program Files\CTEnforcer\any.exe",null,0x2000,win,null,null));
    C("a protected-sounding process name alone protects nothing", !BlocksetLogic.IsProtected(@"C:\G\game.exe","explorer.exe",0x2000,win,null,null));
    C("extra protected folders from policy; junk entries protect nothing", BlocksetLogic.IsProtected(@"C:\Tools\Guard\g.exe",null,0x2000,win,new[]{@"C:\Tools\Guard\"},null)
      && !BlocksetLogic.IsProtected(@"C:\Tools\Guardian\g.exe",null,0x2000,win,new[]{@"C:\Tools\Guard"},null) && !BlocksetLogic.IsProtected(@"C:\G\x.exe",null,0x2000,win,new[]{"C:\\", "", null, " "},null));
    string[] crit = (string[])Svc.GetField("CriticalNames",F).GetValue(null);
    C("service safety list now names ctrequest.exe and cttitleagent.exe", Array.IndexOf(crit,"ctrequest.exe")>=0 && Array.IndexOf(crit,"cttitleagent.exe")>=0);

    Console.WriteLine("== building (service, pure) ==");
    var pol = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0]));
    C("policy: Blocksets on for UserA + UserB, 365 days, 50", pol.Blocksets!=null && pol.Blocksets.Enabled && pol.Blocksets.Users.Length==2 && pol.Blocksets.MaxLockDays==365 && pol.Blocksets.MaxBlocksets==50);
    var bp = pol.Blocksets; Blockset r;
    BlocksetEdit e = new BlocksetEdit(); e.Name="Games"; e.Users=A("UserA"); e.Apps=A("steam.exe"); e.Kind="weekly"; e.Week=WeekRange(1,18,24); e.LockUntilUtc=now+7*D;
    C("new weekly: id, rev 1, creator, lock kept", Build(bp,e,null,0,now,out r)==null && r.Id=="B"+now && r.Rev==1 && r.CreatedBy=="PC\\UserA" && r.LockUntilUtc==now+7*D);
    e.LockUntilUtc=0; C("new weekly without a lock", Build(bp,e,null,0,now,out r)==null && r.LockUntilUtc==0);
    e.LockUntilUtc=now-1; C("lock in the past refused", Build(bp,e,null,0,now,out r)!=null);
    e.LockUntilUtc=now+366*D; C("lock past MaxLockDays refused", Build(bp,e,null,0,now,out r)!=null);
    e.LockUntilUtc=now+365*D; C("lock at MaxLockDays accepted", Build(bp,e,null,0,now,out r)==null);
    C("51st blockset refused", Build(bp,e,null,50,now,out r)!=null && Build(bp,e,null,49,now,out r)==null);
    BlocksetEdit eo = new BlocksetEdit(); eo.Name="Focus"; eo.Users=A("UserB"); eo.Titles=A("*YouTube*"); eo.Kind="once"; eo.StartInMinutes=30; eo.Minutes=120;
    C("new once: start in 30, 120 min, locked until the end", Build(bp,eo,null,0,now,out r)==null && r.StartUtc==now+30*M && r.EndUtc==now+150*M && r.LockUntilUtc==r.EndUtc && r.Week==null);
    eo.StartInMinutes=0; C("once with x=0 starts now", Build(bp,eo,null,0,now,out r)==null && BlocksetLogic.ActiveAt(r, DateTime.Now, now));
    eo.StartInMinutes=1441; C("once start past MaxOnceDelayMinutes refused", Build(bp,eo,null,0,now,out r)!=null);
    eo.StartInMinutes=0; eo.Minutes=0; C("once of 0 minutes refused", Build(bp,eo,null,0,now,out r)!=null);
    eo.Minutes=10081; C("once past MaxOnceMinutes refused", Build(bp,eo,null,0,now,out r)!=null);
    // edits
    e.LockUntilUtc=now+7*D; Blockset stored; Build(bp,e,null,0,now-M,out stored);   // made a minute ago, locked a week
    BlocksetEdit ed = EditOf(stored); ed.Rev = stored.Rev - 1;
    C("stale revision refused", Build(bp,ed,stored,1,now,out r)!=null && Build(bp,ed,stored,1,now,out r).StartsWith("It was changed"));
    ed = EditOf(stored); ed.Apps = A();  ed.Titles = A("*Steam Browser*");
    C("locked: removing a program refused", Build(bp,ed,stored,1,now,out r)!=null && Build(bp,ed,stored,1,now,out r).Contains("only be made stricter"));
    ed = EditOf(stored); ed.Apps = A("steam.exe","epic.exe"); ed.Users = A("UserA","UserB");
    C("locked: adding is fine; rev+1, creator kept, changer set", Build(bp,ed,stored,1,now,out r)==null && r.Rev==2 && r.CreatedUtc==stored.CreatedUtc && r.ChangedUtc==now && r.Name=="Games");
    ed = EditOf(stored); ed.LockUntilUtc = stored.LockUntilUtc - M; C("locked: earlier lock refused", Build(bp,ed,stored,1,now,out r)!=null);
    ed = EditOf(stored); ed.LockUntilUtc = 0; C("locked: removing the lock refused", Build(bp,ed,stored,1,now,out r)!=null);
    ed = EditOf(stored); ed.LockUntilUtc = stored.LockUntilUtc + D; C("locked: later lock fine", Build(bp,ed,stored,1,now,out r)==null && r.LockUntilUtc==stored.LockUntilUtc+D);
    ed = EditOf(stored); ed.LockUntilUtc = now + 400*D; C("locked: lock past the limit refused", Build(bp,ed,stored,1,now,out r)!=null);
    ed = EditOf(stored); ed.Week = WeekRange(1,18,22); C("locked: freeing a half-hour refused", Build(bp,ed,stored,1,now,out r)!=null);
    ed = EditOf(stored); ed.Kind = "once"; C("kind change refused", Build(bp,ed,stored,1,now,out r)!=null);
    ed = EditOf(stored); ed.Apps = A("epic.exe"); ed.LockUntilUtc = 0;
    C("after the lock date: anything goes (removing, unlocking)", Build(bp,ed,stored,1,stored.LockUntilUtc,out r)==null && r.Apps.Length==1 && r.LockUntilUtc==0);
    Blockset so; eo.StartInMinutes=30; eo.Minutes=60; Build(bp,eo,null,0,now,out so);
    ed = EditOf(so); ed.StartInMinutes = 0; ed.Minutes = 5; ed.Titles = A("*YouTube*","*Twitch*");
    C("once edit: times kept whatever is sent; adding a title fine", Build(bp,ed,so,1,now,out r)==null && r.StartUtc==so.StartUtc && r.EndUtc==so.EndUtc && r.LockUntilUtc==so.LockUntilUtc && r.Titles.Length==2);

    Console.WriteLine("== requests & ledger (Mono registry) ==");
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    try { Registry.LocalMachine.DeleteSubKeyTree(LiveKey,false); } catch {}
    try { Registry.LocalMachine.DeleteSubKeyTree(PauseKey,false); } catch {}
    object svc = Activator.CreateInstance(Svc);
    var off = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0])); off.Blocksets.Enabled=false;
    e = new BlocksetEdit(); e.Name="Games"; e.Users=A("UserA","UserB"); e.Apps=A("steam.exe"); e.Titles=A("*Steam Browser*"); e.Sites=A("store.steampowered.com");
    e.Kind="weekly"; e.Week=WeekRange((int)DateTime.Now.DayOfWeek,0,48); e.LockUntilUtc=DateTime.UtcNow.AddDays(7).ToFileTimeUtc();
    C("feature off => refused", Handle(svc,off,Line(e)).StartsWith("NO Blocksets are turned off"));
    string r1 = Handle(svc,pol,Line(e));
    C("save over the pipe format ("+r1+")", r1.StartsWith("OK Saved \"Games\".") && r1.Contains("locked until") && All().Count==1);
    Blockset g1 = All()[0];
    C("stored as one JSON value named by its id", g1.Rev==1 && g1.Users.Length==2 && Registry.LocalMachine.OpenSubKey(Key).GetValue(g1.Id) is string);
    C("unreadable payloads refused", Handle(svc,pol,"BLOCKSET-SAVE !!!!").StartsWith("NO ") && Handle(svc,pol,"BLOCKSET-SAVE QUJD").StartsWith("NO The request was unreadable")
      && Handle(svc,pol,"BLOCKSET-SAVE "+Convert.ToBase64String(Encoding.UTF8.GetBytes("[1,2]"))).StartsWith("NO ") && All().Count==1);
    string[] junk = { "BLOCKSET-DELETE", "BLOCKSET-DELETE "+g1.Id, "BLOCKSET-DELETE x 1", "BLOCKSET-UNLOCK", "BLOCKSET-SAVE", "BLOCKSET-CANCEL "+g1.Id, "BLOCKSET-DELETE "+g1.Id+" 1 x" };
    int nj=0; foreach (string x in junk) if (!Handle(svc,pol,x).StartsWith("NO ")) { nj++; Console.WriteLine("    not refused: "+x); }
    C("malformed blockset requests refused ("+junk.Length+")", nj==0 && All().Count==1);
    C("locked: delete refused", Handle(svc,pol,"BLOCKSET-DELETE "+g1.Id+" 1").Contains("is locked until") && All().Count==1);
    BlocksetEdit ge = EditOf(g1); ge.Sites = A();
    C("locked: loosening edit refused over the pipe", Handle(svc,pol,Line(ge)).StartsWith("NO It's locked") && One(g1.Id).Sites.Length==1);
    ge = EditOf(g1); ge.Sites = A("store.steampowered.com","steamcommunity.com");
    C("locked: stricter edit accepted", Handle(svc,pol,Line(ge)).StartsWith("OK Updated") && One(g1.Id).Rev==2 && One(g1.Id).Sites.Length==2);
    C("unlock from a non-admin refused", Handle(svc,pol,"BLOCKSET-UNLOCK "+g1.Id+" 2").StartsWith("NO Only an administrator") && BlocksetLogic.IsLocked(One(g1.Id), DateTime.UtcNow.ToFileTimeUtc()));
    C("unlock without the revision the admin saw is malformed", HandleAdmin(svc,pol,"BLOCKSET-UNLOCK "+g1.Id).StartsWith("NO Unknown request"));
    C("unlock naming a revision newer than the stored one refused", HandleAdmin(svc,pol,"BLOCKSET-UNLOCK "+g1.Id+" 9").StartsWith("NO \"Games\" changed after") && BlocksetLogic.IsLocked(One(g1.Id), DateTime.UtcNow.ToFileTimeUtc()));
    C("unlock from an elevated admin accepted, also for an earlier revision of the same lock (changes since were stricter)", HandleAdmin(svc,pol,"BLOCKSET-UNLOCK "+g1.Id+" 1").StartsWith("OK Unlocked") && One(g1.Id).LockUntilUtc==0 && One(g1.Id).Rev==3);
    C("unlock works with the feature off too", HandleAdmin(svc,off,"BLOCKSET-UNLOCK "+g1.Id+" 3").StartsWith("OK \"Games\" isn't locked"));
    C("delete with a stale revision refused", Handle(svc,pol,"BLOCKSET-DELETE "+g1.Id+" 2").StartsWith("NO It was changed") && All().Count==1);
    C("ENDPAUSE / FORFEIT / TEMPBLOCK don't touch blocksets", Handle(svc,pol,"ENDPAUSE").StartsWith("OK") && All().Count==1);
    C("unlocked: delete accepted", Handle(svc,pol,"BLOCKSET-DELETE "+g1.Id+" 3").StartsWith("OK Deleted") && All().Count==0);
    C("deleting again: no longer exists", Handle(svc,pol,"BLOCKSET-DELETE "+g1.Id+" 3").StartsWith("NO That blockset no longer exists"));
    // a one-time blockset starting now, and a weekly one in force all day today
    eo = new BlocksetEdit(); eo.Name="Now"; eo.Users=A("UserA"); eo.Titles=A("*YouTube*"); eo.Apps=A("game.exe"); eo.Kind="once"; eo.StartInMinutes=0; eo.Minutes=60;
    string ro = Handle(svc,pol,Line(eo));
    C("once x=0 via request ("+ro+")", ro.StartsWith("OK Saved \"Now\".") && All().Count==1);
    Blockset onceNow = All()[0];
    C("once: can't be deleted before it ends", Handle(svc,pol,"BLOCKSET-DELETE "+onceNow.Id+" 1").StartsWith("NO "));
    Handle(svc,pol,Line(e));                                     // the weekly "Games" again (in force all day today)
    // service tick helpers
    MethodInfo cur = Svc.GetMethod("CurrentBlocksets",I), act = Svc.GetMethod("ActiveBlocksets",I);
    var allNow = (List<Blockset>)cur.Invoke(svc,new object[]{pol});
    var active = (List<Blockset>)act.Invoke(svc,new object[]{pol, allNow, DateTime.Now, DateTime.UtcNow.ToFileTimeUtc()});
    C("both in force now", allNow.Count==2 && active.Count==2);
    var activeOff = (List<Blockset>)act.Invoke(svc,new object[]{off, allNow, DateTime.Now, DateTime.UtcNow.ToFileTimeUtc()});
    C("feature off => none in force", activeOff.Count==0 && ((List<Blockset>)cur.Invoke(svc,new object[]{off})).Count==0);
    MethodInfo webRules = Svc.GetMethod("BlocksetWebRules",F);
    var wr = (List<CTEnforcer.UserWebRule>)webRules.Invoke(null,new object[]{pol, active, false});
    C("web rules: enrolment rule first (both accounts, no domains), then the blockset's sites", wr.Count==2 && wr[0].Users.Length==2 && wr[0].Domains.Length==0 && wr[1].Domains.Length==1 && wr[1].Users.Length==2);
    var wrp = (List<CTEnforcer.UserWebRule>)webRules.Invoke(null,new object[]{pol, active, true});
    C("web rules while paused: enrolment only (lists get cleared)", wrp.Count==1 && wrp[0].Domains.Length==0);
    C("web rules with no Blocksets section: none", ((List<CTEnforcer.UserWebRule>)webRules.Invoke(null,new object[]{new CTEnforcer.Policy(), active, false})).Count==0);
    MethodInfo map = Svc.GetMethod("LiveTitleMap",F);
    var m1 = (Dictionary<string,List<string>>)map.Invoke(null,new object[]{active,false});
    C("live titles: UserA gets both blocksets' titles, UserB one, sorted", m1["UserA"].Count==2 && m1["UserA"][0]=="*Steam Browser*" && m1["userb"].Count==1);
    C("live titles while paused: none", ((Dictionary<string,List<string>>)map.Invoke(null,new object[]{active,true})).Count==0);
    MethodInfo upd = Svc.GetMethod("UpdateLiveTitles",I);
    upd.Invoke(svc,new object[]{pol, active, false});
    string[] lv; using (RegistryKey k = Registry.LocalMachine.OpenSubKey(LiveKey)) lv = k==null?null:(k.GetValue("UserA") as string[]);
    C("live titles published to HKLM (multi-string per account)", lv!=null && lv.Length==2 && lv[1]=="*YouTube*");
    upd.Invoke(svc,new object[]{pol, active, true});
    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(LiveKey)) C("paused => values removed", k==null || k.ValueCount==0);
    upd.Invoke(svc,new object[]{pol, active, false}); upd.Invoke(svc,new object[]{off, active, false});
    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(LiveKey)) C("feature off => values removed", k==null || k.ValueCount==0);
    HashSet<string> ltu = (HashSet<string>)Svc.GetField("_liveTitleUsers",I).GetValue(svc);
    C("title-agent launch list follows the published titles", ltu.Count==0);
    // pruning
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Key))
    {
      long t = DateTime.UtcNow.ToFileTimeUtc();
      Blockset o31 = Copy(onceNow); o31.Id="B1"; o31.StartUtc=t-32*D; o31.EndUtc=t-31*D; o31.LockUntilUtc=o31.EndUtc; k.SetValue("B1", BlocksetLogic.ToJson(o31));
      Blockset o29 = Copy(onceNow); o29.Id="B2"; o29.StartUtc=t-30*D; o29.EndUtc=t-29*D; o29.LockUntilUtc=o29.EndUtc; k.SetValue("B2", BlocksetLogic.ToJson(o29));
      Blockset games = null; foreach (Blockset x in All()) if (x.Kind=="weekly") games = x;
      Blockset wOld = Copy(games); wOld.Id="B3"; wOld.Name="Old weekly"; wOld.LockUntilUtc=t-400*D; k.SetValue("B3", BlocksetLogic.ToJson(wOld));
      k.SetValue("B4", "{not json");
    }
    Svc.GetMethod("PruneBlocksets",I).Invoke(svc,new object[]{DateTime.UtcNow.ToFileTimeUtc()});
    C("pruning: one-time ended 31 days ago removed; 29 days kept; weekly kept; junk ignored", One("B1")==null && One("B2")!=null && One("B3")!=null && One("B3").Kind=="weekly" && All().Count==4);
    // the request line limit
    MethodInfo rd = Svc.GetMethod("ReadRequestLine",F);
    int maxLine = (int)Svc.GetField("MaxRequestLine",F).GetValue(null);
    string big = "BLOCKSET-SAVE " + new string('A', 200000);
    C("a 200 KB request line is read whole", (string)rd.Invoke(null,new object[]{new MemoryStream(Encoding.ASCII.GetBytes(big+"\n")), maxLine, 5000})==big);
    C("a line over the limit is dropped", rd.Invoke(null,new object[]{new MemoryStream(Encoding.ASCII.GetBytes("BLOCKSET-SAVE "+new string('A', maxLine)+"\n")), maxLine, 5000})==null);
    // worst case a window can send: 100 programs x 260 chars, 100 titles x 200, 100 sites x 200
    BlocksetEdit huge = new BlocksetEdit(); huge.Name=new string('n',60); huge.Users=A("UserA","UserB"); huge.Kind="weekly"; huge.Week=WeekRange(0,0,48);
    huge.Apps=new string[100]; huge.Titles=new string[100]; huge.Sites=new string[100];
    for (int i=0;i<100;i++){ huge.Apps[i]="C:\\"+new string('p',250)+i.ToString("000")+".exe"; huge.Titles[i]=new string('t',196)+i.ToString("000")+"*"; huge.Sites[i]=new string('s',196)+i.ToString("000")+"."; }
    huge.Titles=null; huge.Sites=null;                            // 100 full paths: under the 40,000-character cap
    C("the largest allowed blockset is valid and fits in one request line ("+Line(huge).Length+" chars)", BlocksetLogic.Normalize(Copy(BlocksetFromEdit(huge)),Acc)==null && Line(huge).Length < maxLine);

    Console.WriteLine("== limits & robustness ==");
    MethodInfo budgets = Svc.GetMethod("CheckBudgets",F);
    Func<List<Blockset>,Blockset,Blockset,string,string> Bud = delegate(List<Blockset> all, Blockset ex, Blockset nbs, string who){ return (string)budgets.Invoke(null,new object[]{pol, all, ex, nbs, who}); };
    var stack = new List<Blockset>();
    for (int i=0;i<25;i++){ Blockset x = W("j"+i, WeekRange(1,0,1), 0, A("UserA"), A("a"+i+".exe"), null, null); x.Id="B"+i; x.CreatedBy="PC\\UserA"; stack.Add(x); }
    Blockset fresh = W("new", WeekRange(1,0,1), 0, A("UserB"), A("x.exe"), null, null); fresh.Id="B999";
    C("each account owns at most half of MaxBlocksets: UserA's 26th refused, UserB still can", Bud(stack,null,fresh,"PC\\UserA")!=null && Bud(stack,null,fresh,"PC\\UserB")==null);
    var tl = new List<Blockset>(); for (int i=0;i<11;i++){ Blockset x=W("t"+i, WeekRange(1,0,1),0,A("UserA"),null,new string[100],null); for(int j=0;j<100;j++) x.Titles[j]="*t"+i+"_"+j+"*"; x.Id="T"+i; tl.Add(x); }
    C("more than 1000 titles per account refused", Bud(tl.GetRange(0,10), null, tl[10], "a")!=null && Bud(tl.GetRange(0,9), null, tl[10], "a")==null);
    Blockset over = Copy(tl[0]); over.Id="T0"; over.Name="renamed";   // the same titles under a new name, in a set already over the limit
    C("an edit that doesn't raise an over-limit total is allowed", Bud(tl, tl[0], over, "a")==null);
    Blockset endedOnce = Copy(tl[10]); endedOnce.Id="T10"; endedOnce.Kind="once"; endedOnce.StartUtc=DateTime.UtcNow.AddDays(-2).ToFileTimeUtc(); endedOnce.EndUtc=DateTime.UtcNow.AddDays(-1).ToFileTimeUtc();
    var withEnded = tl.GetRange(0,9); withEnded.Add(endedOnce);
    C("ended one-time blocksets don't use up the limits", Bud(withEnded, null, tl[10], "a")==null);
    int polDomains = (int)Svc.GetMethod("PolicyDomainCount",F).Invoke(null,new object[]{pol,"UserA"});
    var sl = new List<Blockset>(); int room = 1000 - polDomains, made = 0; int k2 = 0;
    while (made < room) { Blockset x=W("s"+k2,WeekRange(1,0,1),0,A("UserA"),null,null,new string[Math.Min(100, room-made)]); for(int j=0;j<x.Sites.Length;j++) x.Sites[j]="s"+k2+"-"+j+".invalid"; x.Id="S"+k2; sl.Add(x); made += x.Sites.Length; k2++; }
    Blockset one = W("one",WeekRange(1,0,1),0,A("UserA"),null,null,A("onemore.invalid")); one.Id="S999";
    C("websites per account capped at Edge's room beside the policy's own "+polDomains+" entries", polDomains>0 && Bud(sl,null,one,"a")!=null && Bud(sl.GetRange(1,sl.Count-1),null,one,"a")==null);
    Blockset bigText = W("big",WeekRange(1,0,1),0,A("UserA"),null,new string[100],null); for (int j=0;j<100;j++) bigText.Titles[j]=new string('&',199)+"*";
    C("normalize refuses more than 40,000 characters in one blockset", BlocksetLogic.Normalize(W("n",WeekRange(1,0,1),0,A("UserA"),hugeApps(),hugeTitles(),hugeSites()),Acc)!=null);
    var wr2 = (List<CTEnforcer.UserWebRule>)webRules.Invoke(null,new object[]{pol, new List<Blockset>{ W("u",w,0,A("UserA"),null,null,A("unlocked.invalid")), W("l",w,DateTime.UtcNow.AddDays(1).ToFileTimeUtc(),A("UserA"),null,null,A("locked.invalid")) }, false});
    C("web rules: locked blocksets' sites come before unlocked ones", wr2.Count==3 && wr2[1].Domains[0]=="locked.invalid" && wr2[2].Domains[0]=="unlocked.invalid");
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Key)) k.SetValue("B77", "{\"Id\":\"B77\",\"Name\":null,\"Kind\":\"weekly\",\"Week\":\""+WeekRange((int)DateTime.Now.DayOfWeek,0,48)+"\",\"Users\":[null,\"UserA\"],\"Apps\":null,\"Titles\":[\"*x*\",null],\"Sites\":null}");
    Svc.GetField("_bsDirty",I).SetValue(svc,true);
    bool threw=false; List<Blockset> act2=null;
    try { act2 = (List<Blockset>)act.Invoke(svc,new object[]{pol,(List<Blockset>)cur.Invoke(svc,new object[]{pol}),DateTime.Now,DateTime.UtcNow.ToFileTimeUtc()});
          map.Invoke(null,new object[]{act2,false}); webRules.Invoke(null,new object[]{pol,act2,false}); upd.Invoke(svc,new object[]{pol,act2,false}); } catch (Exception ex) { threw=true; Console.WriteLine("    threw: "+ex.InnerException); }
    Blockset b77 = null; if (act2!=null) foreach (Blockset x in act2) if (x.Id=="B77") b77=x;
    C("a hand-edited value with null lists is cleaned up and doesn't break the tick", !threw && b77!=null && b77.Users.Length==1 && b77.Apps.Length==0 && b77.Titles.Length==1 && b77.Name=="B77");
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Key)) k.DeleteValue("B77", false);

    Console.WriteLine("== request window ==");
    var upol = new JavaScriptSerializer().Deserialize<ui::CTRequest.UiPolicy>(File.ReadAllText(args[0]));
    C("window reads the Blocksets section", upol.Blocksets!=null && upol.Blocksets.Enabled && upol.Blocksets.Users.Length==2);
    string rep = (string)Ui.GetMethod("BuildReport",F).Invoke(null,new object[]{upol,null,DateTime.Now});
    C("report: blockset section with names, in force, lists", rep.Contains("== BLOCKSETS") && rep.Contains("\"Games\" for UserA, UserB: IN FORCE NOW") && rep.Contains("\"Now\" for UserA: IN FORCE NOW") && rep.Contains("Titles: \"*YouTube*\""));
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(PauseKey)) { long t = DateTime.UtcNow.ToFileTimeUtc(); k.SetValue("State", "1;16;" + (t-M) + ";" + (t+60*M)); }
    string repP = (string)Ui.GetMethod("BuildReport",F).Invoke(null,new object[]{upol,null,DateTime.Now});
    C("report: an app pause shows [PAUSED: programs]", repP.Contains("IN FORCE NOW  [PAUSED: programs]"));
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(PauseKey)) { long t = DateTime.UtcNow.ToFileTimeUtc(); k.SetValue("State", "1;8;" + (t-M) + ";" + (t+60*M)); }
    repP = (string)Ui.GetMethod("BuildReport",F).Invoke(null,new object[]{upol,null,DateTime.Now});
    C("report: a self-set pause shows all three parts", repP.Contains("[PAUSED: programs, titles, websites]"));
    try { Registry.LocalMachine.DeleteSubKeyTree(PauseKey,false); } catch {}
    C("pause text names blocksets", ((string)Svc.GetMethod("PauseScopeText",F).Invoke(null,new object[]{8})).Contains("blocksets"));
    File.WriteAllText(args[1], rep);
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    try { Registry.LocalMachine.DeleteSubKeyTree(LiveKey,false); } catch {}

    Console.WriteLine("\nRESULT: "+pass+" passed, "+fail+" failed");
  }
}
