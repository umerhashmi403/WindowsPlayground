using System; using System.Reflection; using CTEnforcer;
// Every request line the window can build is read back identically by the service.
static class T3 { static void Main() {
  MethodInfo m = typeof(CTEnforcerService).GetMethod("TryParseDownloadRequest", BindingFlags.NonPublic|BindingFlags.Static);
  MethodInfo b = typeof(CTRequest.UiPolicy).Assembly.GetType("CTRequest.RequestForm").GetMethod("DownloadRequestLine", BindingFlags.NonPublic|BindingFlags.Static);
  int bad = 0, n = 0;
  foreach (int lv in new[]{3,2,1,4}) foreach (string u in new[]{"minutes","hours","days"}) foreach (long a in new long[]{1,2,59,60,90,999,999999}) {
    string line = (string)b.Invoke(null, new object[]{ lv, a, u });
    object[] args = { line, 0, 0L }; bool ok = (bool)m.Invoke(null, args); n++;
    long want = a * (u=="days"?1440:u=="hours"?60:1);
    if (!ok || (int)args[1] != lv || (long)args[2] != want) { bad++; Console.WriteLine("MISMATCH " + line); } }
  Console.WriteLine("UI->service request-line round-trip: " + (n-bad) + "/" + n + " ok"); Environment.Exit(bad==0?0:1); } }
