// T13: odd-but-valid policy files. An administrator's typo that is still valid JSON (a null list, [null], a
// negative number, an empty object) must never make an enforcement step or a request handler throw, because
// an exception in the tick skips every step after it, every second, until the file is fixed.
// Mutates policy.json at random, then runs each tick step and each request type against it.
// Exceptions that only mean "this isn't Windows" (missing DLL/API, access, I/O) are ignored; anything else
// (NullReference, IndexOutOfRange, InvalidCast, KeyNotFound, Argument, Overflow, Format) is a finding.
// Run in a scratch directory with MONO_REGISTRY_PATH set; args: policy.json [seed] [rounds]
extern alias ui;
using System; using System.IO; using System.Text; using System.Reflection; using System.Collections.Generic;
using System.Web.Script.Serialization; using Microsoft.Win32;
using CTEnforcerShared;
static class T13 {
  const BindingFlags F = BindingFlags.NonPublic|BindingFlags.Static|BindingFlags.Public;
  const BindingFlags I = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  static Random R;
  static object[] Junk = { null, new object[0], new object[]{ null }, new Dictionary<string,object>(), -1, 0, 2147483647, "", "x", true, new object[]{ "" }, new object[]{ new Dictionary<string,object>() } };

  static void Walk(object node, List<KeyValuePair<object,object>> slots){
    var d = node as Dictionary<string,object>;
    if (d != null) foreach (string k in new List<string>(d.Keys)) { if (!k.StartsWith("_comment")) slots.Add(new KeyValuePair<object,object>(d, k)); Walk(d[k], slots); }
    var a = node as object[];
    if (a != null) for (int i=0;i<a.Length;i++) { slots.Add(new KeyValuePair<object,object>(a, i)); Walk(a[i], slots); }
  }
  static void Set(KeyValuePair<object,object> slot, object v){ var d = slot.Key as Dictionary<string,object>; if (d != null) d[(string)slot.Value] = v; else ((object[])slot.Key)[(int)slot.Value] = v; }

  static bool Environmental(Exception e){
    return e is DllNotFoundException || e is EntryPointNotFoundException || e is PlatformNotSupportedException || e is UnauthorizedAccessException
        || e is System.ComponentModel.Win32Exception || e is IOException || e is System.Security.SecurityException || e is NotSupportedException
        || e is NotImplementedException || e is InvalidOperationException && e.Message.Contains("process");
  }

  static void Main(string[] args){
    int seed = args.Length > 1 ? int.Parse(args[1]) : 99, rounds = args.Length > 2 ? int.Parse(args[2]) : 400;
    R = new Random(seed);
    string text = File.ReadAllText(args[0]);
    JavaScriptSerializer js = new JavaScriptSerializer();
    object svc = Activator.CreateInstance(Svc);
    var steps = new List<KeyValuePair<string, Action<CTEnforcer.Policy>>>();
    Func<string, MethodInfo> m = delegate(string n){ MethodInfo mi = Svc.GetMethod(n, I) ?? Svc.GetMethod(n, F); if (mi == null) throw new Exception("no method "+n); return mi; };
    steps.Add(new KeyValuePair<string,Action<CTEnforcer.Policy>>("ScheduleActive", delegate(CTEnforcer.Policy p){ m("ScheduleActive").Invoke(null, new object[]{ p.Schedule, DateTime.Now }); }));
    steps.Add(new KeyValuePair<string,Action<CTEnforcer.Policy>>("CurrentPause", delegate(CTEnforcer.Policy p){ m("CurrentPause").Invoke(svc, new object[]{ p }); }));
    steps.Add(new KeyValuePair<string,Action<CTEnforcer.Policy>>("Blockset steps", delegate(CTEnforcer.Policy p){
      object all = m("CurrentBlocksets").Invoke(svc, new object[]{ p });
      object act = m("ActiveBlocksets").Invoke(svc, new object[]{ p, all, DateTime.Now, DateTime.UtcNow.ToFileTimeUtc() });
      m("BlocksetWebRules").Invoke(null, new object[]{ p, act, false });
      m("UpdateLiveTitles").Invoke(svc, new object[]{ p, act, false }); }));
    steps.Add(new KeyValuePair<string,Action<CTEnforcer.Policy>>("EnforceUserWeb", delegate(CTEnforcer.Policy p){ m("EnforceUserWeb").Invoke(svc, new object[]{ p, false, m("BlocksetWebRules").Invoke(null, new object[]{ p, new List<Blockset>(), false }) }); }));
    steps.Add(new KeyValuePair<string,Action<CTEnforcer.Policy>>("EnforceDownloadRestrict", delegate(CTEnforcer.Policy p){ m("EnforceDownloadRestrict").Invoke(svc, new object[]{ p, false }); }));
    steps.Add(new KeyValuePair<string,Action<CTEnforcer.Policy>>("EnforceWebsiteBlocks", delegate(CTEnforcer.Policy p){ m("EnforceWebsiteBlocks").Invoke(svc, new object[]{ p, false }); }));
    steps.Add(new KeyValuePair<string,Action<CTEnforcer.Policy>>("EnsureEdgeDoH", delegate(CTEnforcer.Policy p){ m("EnsureEdgeDoH").Invoke(svc, new object[]{ p }); }));
    string[] requests = { "FORFEIT", "ENDPAUSE", "TEMPBLOCK-0-5", "TEMPBLOCK-30-60", "DOWNLOADS-3-90", "DOWNLOADS-2-1h-IN-10", "BLOCKSET-DELETE B1 1",
      "BLOCKSET-SAVE " + Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"Name\":\"t\",\"Users\":[\"UserA\"],\"Apps\":[\"a.exe\"],\"Kind\":\"weekly\",\"Week\":\"" + BlocksetLogic.FormatWeek(new ulong[]{1,1,1,1,1,1,1}) + "\",\"LockUntilUtc\":0}")),
      "BLOCKSET-SAVE " + Convert.ToBase64String(Encoding.UTF8.GetBytes("{\"Name\":\"o\",\"Users\":[\"UserB\"],\"Titles\":[\"*ab*\"],\"Kind\":\"once\",\"StartInMinutes\":1,\"Minutes\":5}")) };
    foreach (string rq in requests) { string line = rq;
      steps.Add(new KeyValuePair<string,Action<CTEnforcer.Policy>>("request " + (line.Length > 20 ? line.Substring(0,20) : line), delegate(CTEnforcer.Policy p){
        string r = (string)m("HandleRequest").Invoke(svc, new object[]{ p, "S-1-5-21-1-2-3-1001", line });
        if (r == null || !(r.StartsWith("OK ") || r.StartsWith("NO "))) throw new ArgumentException("reply not OK/NO: " + r); })); }
    // The request window's view of the same file
    Type ui = typeof(ui::CTRequest.UiPolicy).Assembly.GetType("CTRequest.RequestForm");
    steps.Add(new KeyValuePair<string,Action<CTEnforcer.Policy>>("window report", null));

    var findings = new Dictionary<string,string>(); int valid=0, invalid=0, runs=0;
    for (int round=0; round<rounds; round++){
      object root = js.DeserializeObject(text);
      var slots = new List<KeyValuePair<object,object>>(); Walk(root, slots);
      int muts = R.Next(1, 4); var desc = new List<string>();
      for (int k=0;k<muts;k++){ var s = slots[R.Next(slots.Count)]; object v = Junk[R.Next(Junk.Length)]; Set(s, v); desc.Add(Convert.ToString(s.Value)+"="+(v==null?"null":js.Serialize(v))); }
      string json = js.Serialize(root);
      CTEnforcer.Policy p; ui::CTRequest.UiPolicy up;
      try { p = js.Deserialize<CTEnforcer.Policy>(json); up = js.Deserialize<ui::CTRequest.UiPolicy>(json); } catch { invalid++; continue; }   // invalid: the service keeps its last-known-good copy
      if (p == null) continue;
      valid++;
      foreach (var st in steps){
        runs++;
        try {
          if (st.Value != null) st.Value(p);
          else ui.GetMethod("BuildReport", F).Invoke(null, new object[]{ up, null, DateTime.Now });
        }
        catch (Exception ex) {
          Exception e = (ex is TargetInvocationException && ex.InnerException != null) ? ex.InnerException : ex;
          while (e is TargetInvocationException && e.InnerException != null) e = e.InnerException;
          if (Environmental(e)) continue;
          string key = st.Key + ": " + e.GetType().Name;
          if (!findings.ContainsKey(key)) findings[key] = string.Join(", ", desc.ToArray()) + "  at " + FirstFrame(e);
        }
      }
    }
    Console.WriteLine("policies: " + valid + " valid mutations, " + invalid + " invalid (left to last-known-good); " + runs + " step runs");
    foreach (var kv in findings) Console.WriteLine("  FINDING " + kv.Key + "\n     after " + kv.Value);
    Console.WriteLine("\nRESULT: " + (findings.Count == 0 ? "1 passed, 0 failed" : "0 passed, " + findings.Count + " failed"));
  }
  static string FirstFrame(Exception e){ string s = e.StackTrace ?? ""; int i = s.IndexOf('\n'); return (i > 0 ? s.Substring(0, i) : s).Trim(); }
}
