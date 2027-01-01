// T12: whole-system checks of the self-binding rule, by random testing.
//   A. Model-based: thousands of random requests (valid, invalid, malformed) from two standard accounts,
//      with an administrator occasionally pausing or unlocking. After EVERY step: nothing a standard request
//      did may have weakened anything already recorded (temporary blocks, download restrictions, forfeits,
//      pauses, locked blocksets), every reply starts "OK " or "NO ", and a "NO" changed nothing.
//   B. Fuzzing: random request lines; mutated BLOCKSET-SAVE JSON; ReadRequestLine fed in random chunks.
//   C. Reference models: ActiveAt, DescribeWeek, CheckStricter, GlobMatch, AppMatches against brute force.
//   D. Concurrency: requests on one thread while the tick's blockset steps run on another.
// Run with MONO_REGISTRY_PATH set; args: policy.json [seed] [steps]
extern alias ui;
using System; using System.IO; using System.Text; using System.Reflection; using System.Collections.Generic;
using System.Text.RegularExpressions; using System.Threading;
using System.Web.Script.Serialization; using Microsoft.Win32;
using CTEnforcerShared;
static class T12 {
  static int pass=0, fail=0;
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
  const BindingFlags I = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  const string Root = @"SOFTWARE\CTEnforcer";
  static readonly string[] Sids = { "S-1-5-21-1-2-3-1001", "S-1-5-21-1-2-3-1002" };
  static Random R;
  static long M = TimeSpan.TicksPerMinute, D = TimeSpan.TicksPerDay;
  static long Now(){ return DateTime.UtcNow.ToFileTimeUtc(); }

  // ---------- registry snapshot (everything the service keeps) ----------
  static string Dump(){ StringBuilder sb = new StringBuilder(); using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Root)) if (k != null) DumpKey(k, Root, sb); return sb.ToString(); }
  static void DumpKey(RegistryKey k, string path, StringBuilder sb){
    string[] vn = k.GetValueNames(); Array.Sort(vn, StringComparer.Ordinal);
    foreach (string n in vn){ object v = k.GetValue(n); string s = (v is string[]) ? string.Join("\u0001",(string[])v) : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture); sb.Append(path).Append('|').Append(n).Append('=').Append(s).Append('\n'); }
    string[] sk = k.GetSubKeyNames(); Array.Sort(sk, StringComparer.Ordinal);
    foreach (string n in sk) using (RegistryKey c = k.OpenSubKey(n)) if (c != null) DumpKey(c, path+"\\"+n, sb);
  }

  // ---------- ledgers as interval sets ----------
  static List<long[]> TempBlocks(){ var r = new List<long[]>(); using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Root+"\\TempBlocks")) if (k!=null) foreach (string n in k.GetValueNames()){ long s; if (long.TryParse(n, out s)) r.Add(new long[]{ s, Convert.ToInt64(k.GetValue(n)) }); } return r; }
  static Dictionary<int,List<long[]>> Downloads(string sid, long now){
    var r = new Dictionary<int,List<long[]>>(); for (int l=1;l<=4;l++) r[l]=new List<long[]>();
    using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Root+"\\DownloadRestrict\\"+sid)) if (k!=null) foreach (string n in k.GetValueNames()){
      long v = Convert.ToInt64(k.GetValue(n));
      if (n.Length==2 && n[0]=='L') r[n[1]-'0'].Add(new long[]{ now, v });
      else if (n.StartsWith("P")) { string[] f = n.Substring(1).Split('-'); r[int.Parse(f[0])].Add(new long[]{ long.Parse(f[1]), v }); }
    }
    return r;
  }
  // Is every instant of 'before' at or after 'from' covered by 'after'? (half-open intervals)
  static bool Covers(List<long[]> after, List<long[]> before, long from){
    var a = new List<long[]>(); foreach (long[] x in after) if (x[1] > x[0]) a.Add(x);
    a.Sort(delegate(long[] p, long[] q){ return p[0].CompareTo(q[0]); });
    var m = new List<long[]>();
    foreach (long[] x in a){ if (m.Count>0 && x[0] <= m[m.Count-1][1]) m[m.Count-1][1] = Math.Max(m[m.Count-1][1], x[1]); else m.Add(new long[]{x[0],x[1]}); }
    foreach (long[] b in before){
      long s = Math.Max(b[0], from), e = b[1]; if (e <= s) continue;
      bool ok = false; foreach (long[] x in m) if (x[0] <= s && e <= x[1]) { ok = true; break; }
      if (!ok) return false;
    }
    return true;
  }
  static List<string> Forfeits(){ var r = new List<string>(); using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Root+"\\Forfeits")) if (k!=null) r.AddRange(k.GetValueNames()); return r; }
  static long PauseUntil(){ using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Root+"\\Pause")) { string s = (k==null)?null:k.GetValue("State") as string; if (s==null) return 0; string[] f = s.Split(';'); long u; return (f.Length==4 && long.TryParse(f[3], out u)) ? Math.Min(u, PauseShorten.EndFor(s, k.GetValue("EndBy"))) : -1; } }
  static string PauseState(){ using (RegistryKey k = Registry.LocalMachine.OpenSubKey(Root+"\\Pause")) return (k==null)?null:k.GetValue("State") as string; }
  // Mono's registry emulator can hand a reader a stale handle of a key that another thread re-created ("marked for
  // deletion"); that is the emulator, not the service (it happens in this harness read). Retry the harness read.
  static Dictionary<string,Blockset> SetsRetry(){ for (int i=0;;i++) { try { return Sets(); } catch (System.IO.IOException) { if (i>=20) throw; System.Threading.Thread.Sleep(5); } } }
  static Dictionary<string,Blockset> Sets(){ var d = new Dictionary<string,Blockset>(); foreach (Blockset b in BlocksetLogic.ReadAll()) d[b.Id]=b; return d; }

  // ---------- random requests ----------
  static string[] Pool = { "steam.exe","epic.exe","gog.exe",@"C:\Games\x.exe","*Steam*","*YouTube*","*Twitch*","youtube.com","twitch.tv","reddit.com","STEAM.EXE"," steam.exe ","*steam*" };
  static string[] Pick(string kind){ var l = new List<string>(); int n = R.Next(0,4); for (int i=0;i<n;i++){ string s = Pool[R.Next(Pool.Length)]; bool app = s.EndsWith(".exe",StringComparison.OrdinalIgnoreCase)||s.Trim().EndsWith(".exe",StringComparison.OrdinalIgnoreCase); bool site = s.EndsWith(".com")||s.EndsWith(".tv"); bool title = s.Contains("*");
      if ((kind=="a"&&app)||(kind=="s"&&site)||(kind=="t"&&title)||R.Next(20)==0) l.Add(s); } return l.ToArray(); }
  static string RandWeek(){ ulong[] d = new ulong[7]; int n = R.Next(1,6); for (int i=0;i<n;i++){ int day=R.Next(7), a=R.Next(48), b=Math.Min(48,a+R.Next(1,10)); for (int s=a;s<b;s++) d[day]|=1UL<<s; } if (R.Next(4)==0) d[(int)DateTime.Now.DayOfWeek] = (1UL<<48)-1; return BlocksetLogic.FormatWeek(d); }
  static string Line(BlocksetEdit e){ return "BLOCKSET-SAVE " + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(e))); }
  static BlocksetEdit EditOf(Blockset b){ BlocksetEdit e = new BlocksetEdit(); e.Id=b.Id; e.Rev=b.Rev; e.Name=b.Name; e.Users=b.Users; e.Apps=b.Apps; e.Titles=b.Titles; e.Sites=b.Sites; e.Kind=b.Kind; e.Week=b.Week; e.LockUntilUtc=b.LockUntilUtc; return e; }
  static string[] Mutate(string[] a){
    var l = new List<string>(a ?? new string[0]);
    switch (R.Next(6)) {
      case 0: if (l.Count>0) l.RemoveAt(R.Next(l.Count)); break;                         // remove one (loosening)
      case 1: l.Add(Pool[R.Next(Pool.Length)]); break;                                     // add one
      case 2: if (l.Count>0){ int i=R.Next(l.Count); l[i]=l[i].ToUpperInvariant(); } break; // same item, other case
      case 3: if (l.Count>0){ int i=R.Next(l.Count); l[i]="  "+l[i]+" "; } break;          // whitespace
      case 4: if (l.Count>0){ int i=R.Next(l.Count); l[i]=l[i]+"x"; } break;               // a different item
      default: break;
    }
    return l.ToArray();
  }
  static string RandomRequest(List<Blockset> sets){
    int k = R.Next(100);
    if (k < 8) return "TEMPBLOCK-" + R.Next(0, 200) + "-" + R.Next(0, 300);
    if (k < 10) return "TEMPBLOCK-" + R.Next(-5, 100000) + "-" + R.Next(-5, 100000);
    if (k < 14) return "FORFEIT";
    if (k < 15) return "ENDPAUSE";
    if (k < 18) return "SHORTENPAUSE-" + R.Next(0, 700);
    if (k < 22) return "DOWNLOADS-" + R.Next(0,6) + "-" + R.Next(0,200) + (new[]{"","m","h","d","x"})[R.Next(5)] + (R.Next(2)==0 ? "" : "-IN-" + R.Next(0,300));
    if (k < 26) return RandomJunk();
    if (k < 30 && sets.Count > 0) { Blockset b = sets[R.Next(sets.Count)]; return "BLOCKSET-DELETE " + b.Id + " " + (R.Next(4)==0 ? b.Rev+1 : b.Rev); }
    if (k < 32 && sets.Count > 0) { Blockset ub = sets[R.Next(sets.Count)]; return "BLOCKSET-UNLOCK " + ub.Id + " " + ub.Rev; }   // not an admin: must be refused
    if (k < 60 || sets.Count == 0) {                                                                       // a new blockset
      BlocksetEdit e = new BlocksetEdit(); e.Name = "r" + R.Next(1000); e.Users = R.Next(3)==0 ? new[]{"UserA","UserB"} : new[]{ R.Next(2)==0 ? "UserA" : "USERB" };
      e.Apps = Pick("a"); e.Titles = Pick("t"); e.Sites = Pick("s");
      if (R.Next(3)==0){ e.Kind="once"; e.StartInMinutes=R.Next(0,5); e.Minutes=R.Next(1,500); }
      else { e.Kind = R.Next(20)==0 ? "daily" : "weekly"; e.Week = RandWeek(); e.LockUntilUtc = (R.Next(3)==0) ? 0 : Now() + (long)R.Next(1, 30*24*60)*M; }
      return Line(e);
    }
    { Blockset b = sets[R.Next(sets.Count)]; BlocksetEdit e = EditOf(b);                                    // an edit
      switch (R.Next(9)) {
        case 0: e.Apps = Mutate(e.Apps); break; case 1: e.Titles = Mutate(e.Titles); break; case 2: e.Sites = Mutate(e.Sites); break;
        case 3: e.Users = Mutate(e.Users); break;
        case 4: { ulong[] d; if (e.Week!=null && BlocksetLogic.TryParseWeek(e.Week, out d)) { int day=R.Next(7), s=R.Next(48); d[day] ^= 1UL<<s; e.Week = BlocksetLogic.FormatWeek(d); } break; }
        case 5: e.LockUntilUtc = b.LockUntilUtc + (long)R.Next(-3000, 3000) * M; break;
        case 6: e.LockUntilUtc = 0; break;
        case 7: e.Kind = (b.Kind == "weekly") ? "once" : "weekly"; break;
        default: e.Name = "n" + R.Next(100); e.StartInMinutes = R.Next(0,9); e.Minutes = R.Next(1,9); break;
      }
      if (R.Next(10)==0) e.Rev = b.Rev - 1;
      return Line(e);
    }
  }
  static string RandomJunk(){
    string[] seeds = { "BLOCKSET-SAVE ", "BLOCKSET-DELETE ", "BLOCKSET-UNLOCK ", "TEMPBLOCK-", "DOWNLOADS-", "FORFEIT", "ENDPAUSE", "SHORTENPAUSE-", "", "OK ", "NO " };
    StringBuilder sb = new StringBuilder(seeds[R.Next(seeds.Length)]);
    int n = R.Next(0, 40); string alpha = "AZaz09-+/= \t;:|\\\"'{}[]BIN";
    for (int i=0;i<n;i++) sb.Append(R.Next(10)==0 ? (char)R.Next(0x20, 0x7F) : alpha[R.Next(alpha.Length)]);
    if (R.Next(10)==0) sb.Append(" ").Append(Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"Kind\":\"weekly\",\"Users\":\"UserA\"}")));
    return sb.ToString();
  }

  static object svc; static CTEnforcer.Policy pol;
  static string Handle(string sid, string line){ return (string)Svc.GetMethod("HandleRequest",I).Invoke(svc,new object[]{pol,sid,line}); }
  static string HandleAdmin(string line){ return (string)Svc.GetMethod("HandleRequestFrom",I).Invoke(svc,new object[]{pol,"S-1-5-21-1-2-3-500",line,true}); }

  static void Main(string[] args){
    int seed = args.Length > 1 ? int.Parse(args[1]) : 12345, steps = args.Length > 2 ? int.Parse(args[2]) : 2500;
    R = new Random(seed);
    pol = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0]));
    svc = Activator.CreateInstance(Svc);
    try { Registry.LocalMachine.DeleteSubKeyTree(Root,false); } catch {}

    // ================= A. model-based =================
    Console.WriteLine("== A. random request sequences (seed "+seed+", "+steps+" steps) ==");
    MethodInfo rec = Svc.GetMethod("RecordDownloadRequest",I);
    int bad=0, noChanged=0, weakened=0, okCount=0, noCount=0, adminOps=0, exceptions=0, shortened=0;
    var badExamples = new List<string>();
    Dictionary<string,Blockset> lockedBase = new Dictionary<string,Blockset>();
    for (int step=0; step<steps; step++){
      long now = Now();
      string before = Dump();
      var tbBefore = TempBlocks(); var ffBefore = Forfeits(); long pzBefore = PauseUntil(); string psBefore = PauseState();
      var dlBefore = new Dictionary<string,Dictionary<int,List<long[]>>>(); foreach (string s in Sids) dlBefore[s] = Downloads(s, now);
      var setsBefore = Sets();
      foreach (var kv in setsBefore) if (BlocksetLogic.IsLocked(kv.Value, now)) lockedBase[kv.Key] = kv.Value; else lockedBase.Remove(kv.Key);
      bool admin = false; string line; string reply;
      int a = R.Next(200);
      try {
        if (a == 0) { admin = true; using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Root+"\\Pause")) k.SetValue("State", "1;"+R.Next(1,32)+";"+now+";"+(now+(long)R.Next(1,600)*M)); line="(admin pause)"; reply="OK"; }
        else if (a == 1 && setsBefore.Count > 0) { admin = true; var ids = new List<string>(setsBefore.Keys); string uid = ids[R.Next(ids.Count)]; line = "BLOCKSET-UNLOCK "+uid+" "+setsBefore[uid].Rev; reply = HandleAdmin(line); }
        else if (a < 25) {                                                     // a download request (the window's path after the SID check)
          int lv = R.Next(0,6); long mins = R.Next(-2, 3000), dly = R.Next(4)==0 ? R.Next(0,400) : 0; string sid = Sids[R.Next(2)];
          line = "(download "+lv+" "+mins+" in "+dly+" for "+sid+")";
          reply = (string)rec.Invoke(svc, new object[]{ pol.DownloadRestrict, sid, sid.EndsWith("1")?"UserA":"UserB", lv, mins, dly });
        }
        else { var lst = new List<Blockset>(setsBefore.Values); line = RandomRequest(lst); reply = Handle(Sids[R.Next(2)], line); }
      } catch (Exception ex) { exceptions++; if (badExamples.Count<8) badExamples.Add("threw on step "+step+": "+(ex.InnerException??ex).Message); continue; }
      if (admin) { adminOps++; lockedBase.Clear(); continue; }               // an administrator may loosen; restart the baseline
      if (reply == null || !(reply.StartsWith("OK ") || reply.StartsWith("NO "))) { bad++; if (badExamples.Count<8) badExamples.Add("reply '"+reply+"' to "+Short(line)); }
      if (reply != null && reply.StartsWith("NO ")) { noCount++; if (Dump() != before) { noChanged++; if (badExamples.Count<8) badExamples.Add("NO but changed: "+Short(line)+" -> "+reply); } }
      else okCount++;
      long after = Now();
      bool weak = false; string why = null;
      if (!Covers(TempBlocks(), tbBefore, after)) { weak = true; why = "temporary blocks"; }
      foreach (string s in Sids) { var dl = Downloads(s, after); foreach (int l in dlBefore[s].Keys) if (!Covers(dl[l], dlBefore[s][l], after)) { weak = true; why = "download level "+l; } }
      var ffAfter = Forfeits(); foreach (string f in ffBefore) if (!ffAfter.Contains(f) && string.CompareOrdinal(f, DateTime.Now.ToString("yyyy-MM-dd")) >= 0) { weak = true; why = "forfeit "+f; }
      long pz = PauseUntil(); if (pz != 0 && (pzBefore == 0 || pz > pzBefore)) { weak = true; why = "pause started or extended"; }
      string ps = PauseState(); if (ps != null && ps != psBefore) { weak = true; why = "the admin's pause record was rewritten"; }
      if (line.StartsWith("SHORTENPAUSE-") && reply != null && reply.StartsWith("OK ")) { shortened++; if (!(pz < pzBefore)) { weak = true; why = "accepted a shorten that didn't shorten"; } }
      var setsAfter = Sets();
      foreach (var kv in lockedBase) {
        if (!BlocksetLogic.IsLocked(kv.Value, after)) continue;
        Blockset nb; if (!setsAfter.TryGetValue(kv.Key, out nb)) { weak = true; why = "locked blockset deleted"; break; }
        string w = BlocksetLogic.CheckStricter(kv.Value, nb); if (w != null) { weak = true; why = "locked blockset loosened: "+w; break; }
      }
      foreach (var kv in setsAfter) { Blockset c = BlocksetLogic.FromJson(BlocksetLogic.ToJson(kv.Value)); string n = BlocksetLogic.Normalize(c, pol.Blocksets.Users);
        if (n != null) { weak = true; why = "stored blockset fails validation: "+n; } if (kv.Value.Kind=="once" && kv.Value.LockUntilUtc!=kv.Value.EndUtc && kv.Value.LockUntilUtc!=0) { weak = true; why = "one-time lock != end"; } }
      if (weak) { weakened++; if (badExamples.Count<8) badExamples.Add("weakened ("+why+") by "+Short(line)+" -> "+reply); }
    }
    Console.WriteLine("   "+okCount+" accepted, "+noCount+" refused, "+adminOps+" admin steps, "+shortened+" pauses shortened; blocksets now "+Sets().Count+", temporary blocks "+TempBlocks().Count);
    foreach (string s in badExamples) Console.WriteLine("    "+s);
    C("no request threw", exceptions==0);
    C("every reply starts with OK or NO", bad==0);
    C("a refused request changed nothing", noChanged==0);
    C("no standard request weakened anything already recorded", weakened==0);
    C("the run shortened some pauses", shortened > 0 || steps < 2000);
    C("the run exercised both outcomes", okCount > steps/20 && noCount > steps/20);

    // ================= B. fuzzing =================
    Console.WriteLine("== B. fuzzing ==");
    // B1: mutated BLOCKSET-SAVE JSON
    string[] vals = { "null","true","0","-1","1e308","99999999999999999999","\"\"","\"weekly\"","\"once\"","[]","[null]","[1,2]","{}","{\"a\":{}}","\"\\u0000\"","\"\\ud800\"","[\"UserA\",\"UserA\",\"USERA\"]","\"C:\\\\Windows\\\\x.exe\"","[\"*\"]","[\"" + new string('a',300) + "\"]" };
    string[] keys = { "Id","Rev","Name","Users","Apps","Titles","Sites","Kind","Week","StartInMinutes","Minutes","LockUntilUtc","__type","id","USERS","Extra" };
    int jThrew=0, jBadReply=0, jInvalidStored=0;
    for (int i=0;i<1500;i++){
      var d = new Dictionary<string,string>();
      d["Name"]="\"f"+i+"\""; d["Users"]="[\"UserA\"]"; d["Apps"]="[\"a.exe\"]"; d["Kind"]="\"weekly\""; d["Week"]="\""+RandWeek()+"\""; d["LockUntilUtc"]="0";
      int muts = R.Next(1,4); for (int m=0;m<muts;m++){ string k = keys[R.Next(keys.Length)]; if (R.Next(5)==0) d.Remove(k); else d[k] = vals[R.Next(vals.Length)]; }
      var sb = new StringBuilder("{"); bool first = true; foreach (var kv in d){ if (!first) sb.Append(','); first=false; sb.Append('"').Append(kv.Key).Append("\":").Append(kv.Value); }
      if (R.Next(8)==0) sb.Append(",\"Users\":[\"UserB\"]");                                     // duplicate key
      sb.Append(R.Next(15)==0 ? "" : "}");                                                         // sometimes truncated
      string line = "BLOCKSET-SAVE " + Convert.ToBase64String(Encoding.UTF8.GetBytes(sb.ToString()));
      try { string r = Handle(Sids[0], line); if (!(r.StartsWith("OK ")||r.StartsWith("NO "))) jBadReply++; }
      catch { jThrew++; }
    }
    foreach (Blockset b in BlocksetLogic.ReadAll()) { Blockset c = BlocksetLogic.FromJson(BlocksetLogic.ToJson(b)); if (BlocksetLogic.Normalize(c, pol.Blocksets.Users) != null) jInvalidStored++; }
    C("1500 mutated blockset payloads: none threw", jThrew==0);
    C("... every reply OK/NO", jBadReply==0);
    C("... everything stored still passes validation", jInvalidStored==0);
    // B2: ReadRequestLine with random chunking
    MethodInfo rd = Svc.GetMethod("ReadRequestLine",F);
    int rlBad=0;
    for (int i=0;i<300;i++){
      string body = (R.Next(2)==0) ? "TEMPBLOCK-1-2" : RandomJunk();
      byte[] bytes; int kind = R.Next(5);
      if (kind==0) bytes = Encoding.ASCII.GetBytes(body+"\r\n");
      else if (kind==1) bytes = Encoding.ASCII.GetBytes(body);                                     // no newline: must be null
      else if (kind==2) { bytes = Encoding.ASCII.GetBytes(body+"\n"); if (bytes.Length>1) bytes[R.Next(bytes.Length-1)] = (byte)R.Next(0,32); }   // a control byte
      else if (kind==3) bytes = Encoding.UTF8.GetBytes(body+"é\n");
      else bytes = Encoding.ASCII.GetBytes(body+"\nEXTRA\n");
      ChunkStream cs = new ChunkStream(bytes, new Random(R.Next()));
      string got = (string)rd.Invoke(null, new object[]{ cs, 4096, 1000 });
      cs.Done.Set();                                                                              // like the caller disposing the pipe
      bool asciiOk = true; foreach (byte b in Encoding.UTF8.GetBytes(body)) if (b<0x20||b>0x7E) asciiOk=false;
      string expect = null;
      if (kind==0 || kind==4) expect = asciiOk ? body : null;
      if (kind==2) { int nl = Array.IndexOf(bytes,(byte)'\n'); bool clean = true; for (int j=0;j<nl;j++) if (bytes[j]<0x20||bytes[j]>0x7E) clean=false; if (nl>0 && bytes[nl-1]=='\r') { clean=true; for (int j=0;j<nl-1;j++) if (bytes[j]<0x20||bytes[j]>0x7E) clean=false; } expect = clean ? Encoding.ASCII.GetString(bytes,0,(nl>0&&bytes[nl-1]=='\r')?nl-1:nl) : null; }
      if (got != expect) { rlBad++; if (rlBad<4) Console.WriteLine("    line reader: kind "+kind+" got "+Q(got)+" expected "+Q(expect)); }
    }
    C("ReadRequestLine: 300 random inputs in random chunks read exactly as specified", rlBad==0);
    // B3: random lines never throw and never answer anything but OK/NO
    int lThrew=0, lBad=0; for (int i=0;i<3000;i++){ try { string r = Handle(Sids[1], RandomJunk()); if (!(r.StartsWith("OK ")||r.StartsWith("NO "))) lBad++; } catch { lThrew++; } }
    C("3000 junk lines: none threw, every reply OK/NO", lThrew==0 && lBad==0);

    // ================= C. reference models =================
    Console.WriteLine("== C. reference models ==");
    int aBad=0; for (int i=0;i<20000;i++){ string w = RandWeek(); ulong[] d; BlocksetLogic.TryParseWeek(w, out d); DateTime t = new DateTime(2026,12,6).AddMinutes(R.Next(7*24*60)); Blockset b = new Blockset(); b.Kind="weekly"; b.Week=w;
      bool refv = ((d[(int)t.DayOfWeek] >> (t.Hour*2 + t.Minute/30)) & 1UL) != 0; if (BlocksetLogic.ActiveAt(b, t, 0) != refv) aBad++; }
    C("ActiveAt agrees with a direct bit lookup at 20,000 random minutes", aBad==0);
    int dBad=0; Regex dr = new Regex(@"(Sun|Mon|Tue|Wed|Thu|Fri|Sat) ((?:\d\d:\d\d-\d\d:\d\d(?:, )?)+)");
    string[] dn = { "Sun","Mon","Tue","Wed","Thu","Fri","Sat" };
    for (int i=0;i<2000;i++){ string w = RandWeek(); ulong[] d; BlocksetLogic.TryParseWeek(w, out d); ulong[] back = new ulong[7];
      foreach (Match m in dr.Matches(BlocksetLogic.DescribeWeek(w))) { int day = Array.IndexOf(dn, m.Groups[1].Value);
        foreach (string rg in m.Groups[2].Value.Split(new[]{", "}, StringSplitOptions.RemoveEmptyEntries)) { string[] p = rg.Split('-'); int a2 = int.Parse(p[0].Substring(0,2))*2 + (p[0].EndsWith("30")?1:0), b2 = int.Parse(p[1].Substring(0,2))*2 + (p[1].EndsWith("30")?1:0); for (int s=a2;s<b2;s++) back[day] |= 1UL<<s; } }
      for (int k=0;k<7;k++) if (back[k]!=d[k]) { dBad++; break; } }
    C("DescribeWeek text parses back to the exact grid (2,000 grids)", dBad==0);
    int sBad=0; string[] uni = { "a.exe","b.exe","c.exe","A.EXE" };
    for (int i=0;i<5000;i++){
      Blockset o = RandSet(uni), n = RandSet(uni); n.Kind = o.Kind; if (R.Next(2)==0) n.Week = o.Week; if (R.Next(2)==0) n.LockUntilUtc = o.LockUntilUtc;
      bool refv = Sub(o.Users,n.Users) && Sub(o.Apps,n.Apps) && Sub(o.Titles,n.Titles) && Sub(o.Sites,n.Sites) && WeekSub(o.Week,n.Week) && n.LockUntilUtc >= o.LockUntilUtc;
      if ((BlocksetLogic.CheckStricter(o,n)==null) != refv) sBad++; }
    C("CheckStricter agrees with a set-inclusion model (5,000 pairs)", sBad==0);
    int gBad=0; string ga = "ab*?.()[]\\^$ Ä";
    for (int i=0;i<20000;i++){ string t = RS(ga.Replace("*","").Replace("?",""), R.Next(0,12)), p = RS(ga, R.Next(0,8));
      string rx = "^" + Regex.Escape(p).Replace("\\*",".*").Replace("\\?",".") + "$";
      bool refv = Regex.IsMatch(t, rx, RegexOptions.IgnoreCase|RegexOptions.Singleline|RegexOptions.CultureInvariant);
      if (BlocksetLogic.GlobMatch(t,p) != refv) { gBad++; if (gBad<4) Console.WriteLine("    glob: '"+t+"' ~ '"+p+"' ref "+refv); } }
    C("GlobMatch agrees with a regular-expression model (20,000 pairs)", gBad==0);
    long glT = Environment.TickCount; string longT = new string('a', 2000); string worst = "*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b"; for (int i=0;i<200;i++) BlocksetLogic.GlobMatch(longT, worst);
    long glMs = Environment.TickCount - glT;
    C("a worst-case pattern against a 2,000-character title: 200 matches in "+glMs+" ms (< 2,000)", glMs < 2000);

    // ================= D. concurrency =================
    Console.WriteLine("== D. requests and the tick at the same time ==");
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Root+"\\Blocksets")) foreach (string n in k.GetValueNames()) k.DeleteValue(n);
    int tickErrors=0, reqErrors=0, ticks=0; bool stop=false;
    MethodInfo cur = Svc.GetMethod("CurrentBlocksets",I), act = Svc.GetMethod("ActiveBlocksets",I), upd = Svc.GetMethod("UpdateLiveTitles",I), web = Svc.GetMethod("BlocksetWebRules",F);
    Thread tick = new Thread(delegate(){ while (!stop) { try { var all = cur.Invoke(svc,new object[]{pol}); var a2 = act.Invoke(svc,new object[]{pol, all, DateTime.Now, Now()}); upd.Invoke(svc,new object[]{pol, a2, false}); web.Invoke(null,new object[]{pol, a2, false}); ticks++; } catch (Exception ex) { tickErrors++; if (tickErrors<3) Console.WriteLine("    tick: "+(ex.InnerException??ex).Message); } } });
    tick.Start();
    Random R2 = new Random(seed+1);
    for (int i=0;i<400;i++){ try { var lst = new List<Blockset>(SetsRetry().Values); Random keep = R; R = R2; string l = RandomRequest(lst); R = keep; string r = Handle(Sids[i%2], l); if (!(r.StartsWith("OK ")||r.StartsWith("NO "))) reqErrors++; } catch (Exception ex) { reqErrors++; if (reqErrors<3) Console.WriteLine("    req "+i+": "+(ex.InnerException??ex).Message); } }
    stop = true; tick.Join();
    Svc.GetField("_bsDirty",I).SetValue(svc,true);
    var final = (List<Blockset>)cur.Invoke(svc,new object[]{pol});
    C("400 requests during "+ticks+" tick passes: no errors on either side", tickErrors==0 && reqErrors==0 && ticks > 10);
    C("after the race the tick's view equals the ledger", final.Count == BlocksetLogic.ReadAll().Count);

    try { Registry.LocalMachine.DeleteSubKeyTree(Root,false); } catch {}
    Console.WriteLine("\nRESULT: "+pass+" passed, "+fail+" failed");
  }

  static string Q(string s){ return s == null ? "null" : "'"+s+"'"; }
  static string Short(string s){ return s.Length > 90 ? s.Substring(0,90)+"..." : s; }
  static string RS(string alpha, int n){ var sb = new StringBuilder(); for (int i=0;i<n;i++) sb.Append(alpha[R.Next(alpha.Length)]); return sb.ToString(); }
  static Blockset RandSet(string[] uni){ Blockset b = new Blockset(); b.Kind="weekly"; b.Week=RandWeek(); b.LockUntilUtc=R.Next(3); b.Users = Sub2(new[]{"UserA","UserB"}); b.Apps=Sub2(uni); b.Titles=Sub2(new[]{"*x*","*y*"}); b.Sites=Sub2(new[]{"a.com","b.com"}); return b; }
  static string[] Sub2(string[] u){ var l = new List<string>(); foreach (string s in u) if (R.Next(2)==0) l.Add(s); return l.ToArray(); }
  static bool Sub(string[] a, string[] b){ foreach (string x in a) { bool f=false; foreach (string y in b) if (string.Equals(x,y,StringComparison.OrdinalIgnoreCase)) f=true; if (!f) return false; } return true; }
  static bool WeekSub(string a, string b){ ulong[] x, y; BlocksetLogic.TryParseWeek(a, out x); BlocksetLogic.TryParseWeek(b, out y); for (int i=0;i<7;i++) if ((x[i] & ~y[i]) != 0) return false; return true; }
}

// A stream that hands out its bytes in random small chunks, then blocks (like a pipe with no more data). It has its
// OWN Random: Read runs on a worker thread, and System.Random isn't thread-safe.
class ChunkStream : Stream {
  byte[] d; int pos; Random r;
  public readonly ManualResetEvent Done = new ManualResetEvent(false);
  public ChunkStream(byte[] data, Random rnd){ d = data; r = rnd; }
  public override int Read(byte[] buf, int off, int count){
    if (pos >= d.Length) { Done.WaitOne(10000); return 0; }
    int n = Math.Min(count, Math.Min(d.Length - pos, r.Next(1, 7)));
    Array.Copy(d, pos, buf, off, n); pos += n; return n;
  }
  public override bool CanRead { get { return true; } } public override bool CanSeek { get { return false; } } public override bool CanWrite { get { return false; } }
  public override long Length { get { throw new NotSupportedException(); } } public override long Position { get { return pos; } set { throw new NotSupportedException(); } }
  public override void Flush(){} public override long Seek(long o, SeekOrigin s){ throw new NotSupportedException(); } public override void SetLength(long v){ throw new NotSupportedException(); }
  public override void Write(byte[] b, int o, int c){ throw new NotSupportedException(); }
}
