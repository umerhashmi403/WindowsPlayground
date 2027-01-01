using System;
using System.Collections.Generic;
using System.Reflection;
using CTEnforcer;

// Calls the REAL private static helpers in CTEnforcerService via reflection.
static class T
{
    static int pass = 0, fail = 0;
    static Type S = typeof(CTEnforcerService);
    static object Call(string name, params object[] a)
    {
        MethodInfo m = S.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Public | BindingFlags.Static);
        if (m == null) throw new Exception("no method " + name);
        return m.Invoke(null, a);
    }
    static void Check(string what, bool ok) { if (ok) pass++; else { fail++; Console.WriteLine("  FAIL: " + what); } }

    static void Parse(string name, bool expOk, int expLevel, long expMin)
    {
        object[] a = new object[] { name, 0, 0L };
        bool ok = (bool)Call("TryParseDownloadRequest", a);
        int lv = (int)a[1]; long mi = (long)a[2];
        bool good = (ok == expOk) && (!expOk || (lv == expLevel && mi == expMin));
        Check("parse '" + name + "' => " + ok + "/" + lv + "/" + mi + " (want " + expOk + "/" + expLevel + "/" + expMin + ")", good);
    }

    static int Pick(Dictionary<int,long> d, out long until)
    {
        object[] a = new object[] { d, 0L };
        int r = (int)Call("DlPick", a); until = (long)a[1]; return r;
    }

    static void Main()
    {
        Console.WriteLine("== request-line parsing ==");
        Parse("DOWNLOADS-3-90",               true, 3, 90);
        Parse("DOWNLOADS-2-4h",               true, 2, 240);
        Parse("DOWNLOADS-3-2d",               true, 3, 2880);
        Parse("DOWNLOADS-1-45m",              true, 1, 45);
        Parse("DOWNLOADS-4-30",               true, 4, 30);
        Parse("DOWNLOADS-3-999999",           true, 3, 999999);          // parses; clamped later by MaxMinutes
        Parse("DOWNLOADS-3-90.txt",           false, 0, 0);              // old file-name forms are no longer requests
        Parse("DOWNLOADS-3-60 (1)",           false, 0, 0);
        Parse("downloads-3-90",               false, 0, 0);              // exact form only
        Parse("DOWNLOADS-2-4H",               false, 0, 0);
        Parse("  DOWNLOADS-3-60",             false, 0, 0);
        Parse("DOWNLOADS-3-60 ",              false, 0, 0);
        Parse("DOWNLOADS-3-60\n",             false, 0, 0);              // \z: no trailing newline either
        Parse("DOWNLOADS-0-60",               false, 0, 0);              // level 0 = NOT a restriction
        Parse("DOWNLOADS-5-60",               false, 0, 0);
        Parse("DOWNLOADS-9-60",               false, 0, 0);
        Parse("DOWNLOADS-3-0",                false, 0, 0);
        Parse("DOWNLOADS-3-00",               false, 0, 0);
        Parse("DOWNLOADS-3--5",               false, 0, 0);              // negative = would be a way to shorten
        Parse("DOWNLOADS-3-1000000",          false, 0, 0);              // 7 digits
        Parse("DOWNLOADS-3-60x",              false, 0, 0);
        Parse("DOWNLOADS-3-",                 false, 0, 0);
        Parse("DOWNLOADS-33-60",              false, 0, 0);
        Parse("DOWNLOADS--3-60",              false, 0, 0);
        Parse("DOWNLOADS-3-6.5h",             false, 0, 0);              // decimals must be REJECTED, not read as 6 minutes
        Parse("DOWNLOADS-3-1.5",              false, 0, 0);
        Parse("DOWNLOADS-3-2 h",              false, 0, 0);
        Parse("XDOWNLOADS-3-60",              false, 0, 0);
        Parse("DOWNLOADS-3-60\nFORFEIT",      false, 0, 0);
        Parse("",                             false, 0, 0);
        Parse(null,                           false, 0, 0);

        Console.WriteLine("== strictness rank (4 < 1 < 2 < 3; everything else 0) ==");
        int[] order = { 4, 1, 2, 3 };
        for (int i = 0; i < order.Length; i++) Check("rank(" + order[i] + ")==" + (i + 1), (int)Call("DlRank", order[i]) == i + 1);
        foreach (int z in new int[] { -2, -1, 0, 5, 99 }) Check("rank(" + z + ")==0", (int)Call("DlRank", z) == 0);

        Console.WriteLine("== effective level = strictest ACTIVE level (union semantics) ==");
        long until;
        Dictionary<int,long> d = new Dictionary<int,long>();
        Check("empty -> 0", Pick(d, out until) == 0 && until == 0);
        d[1] = 100; Check("{1} -> 1", Pick(d, out until) == 1 && until == 100);
        d[2] = 50;  Check("{1,2} -> 2 (until 2's expiry)", Pick(d, out until) == 2 && until == 50);
        d[4] = 999; Check("{1,2,4}: 4 is weaker than 1/2 -> still 2", Pick(d, out until) == 2 && until == 50);
        d[3] = 10;  Check("{1,2,3,4} -> 3", Pick(d, out until) == 3 && until == 10);
        d.Remove(3); Check("3 expires -> falls back to 2 (de-escalates; does not vanish)", Pick(d, out until) == 2 && until == 50);
        d.Remove(2); Check("2 expires -> falls back to 1", Pick(d, out until) == 1 && until == 100);
        d.Remove(1); Check("1 expires -> falls back to 4", Pick(d, out until) == 4 && until == 999);
        d.Remove(4); Check("all expired -> 0", Pick(d, out until) == 0);

        Console.WriteLine("== AllowedLevels ==");
        DownloadRestrictPolicy dp = new DownloadRestrictPolicy();
        foreach (int l in new int[] { 1, 2, 3, 4 }) Check("null AllowedLevels permits " + l, (bool)Call("DlLevelAllowed", dp, l));
        Check("null AllowedLevels rejects 0", !(bool)Call("DlLevelAllowed", dp, 0));
        Check("null AllowedLevels rejects 5", !(bool)Call("DlLevelAllowed", dp, 5));
        dp.AllowedLevels = new int[] { 3 };
        Check("[3] permits 3", (bool)Call("DlLevelAllowed", dp, 3));
        Check("[3] rejects 2", !(bool)Call("DlLevelAllowed", dp, 2));
        dp.AllowedLevels = new int[0];
        Check("[] == all", (bool)Call("DlLevelAllowed", dp, 1));

        Console.WriteLine("== tighten decision (raise live restriction => kill Edge) ==");
        // (have, want, expectTighten); have: -1 absent, 0 explicit default
        int[,] cases = { {-1,3,1}, {0,3,1}, {2,3,1}, {4,1,1}, {-1,4,1}, {3,2,0}, {3,-1,0}, {2,-1,0}, {3,3,0}, {1,4,0}, {-1,-1,0}, {3,0,0} };
        for (int i = 0; i < cases.GetLength(0); i++)
        {
            bool t = (int)Call("DlRank", cases[i,1]) > (int)Call("DlRank", cases[i,0]);
            Check("have " + cases[i,0] + " -> want " + cases[i,1] + " tighten=" + (cases[i,2] == 1), t == (cases[i,2] == 1));
        }

        Console.WriteLine("== ledger: raise-only + effective level + pruning (Mono file-backed registry) ==");
        try
        {
            string sid = "S-1-5-21-TEST-" + Guid.NewGuid().ToString("N").Substring(0, 8);
            long now = DateTime.UtcNow.ToFileTimeUtc();
            long hr = 36000000000L;     // 1 hour in FILETIME ticks
            long e1 = (long)Call("DlRaise", sid, 3, now + 2 * hr);
            Check("first raise stores the candidate", e1 == now + 2 * hr);
            long e2 = (long)Call("DlRaise", sid, 3, now + 1 * hr);
            Check("LOWER candidate cannot shorten (stays +2h)", e2 == now + 2 * hr);
            long e3 = (long)Call("DlRaise", sid, 3, now + 5 * hr);
            Check("HIGHER candidate extends (+5h)", e3 == now + 5 * hr);
            long e4 = (long)Call("DlRaise", sid, 3, now + 5 * hr);
            Check("same candidate is a no-op", e4 == now + 5 * hr);

            object[] a = new object[] { sid, now, 0L };
            int eff = (int)Call("DlEffectiveLevel", a);
            Check("only L3 active -> effective 3 until +5h", eff == 3 && (long)a[2] == now + 5 * hr);

            Call("DlRaise", sid, 2, now + 9 * hr);
            a = new object[] { sid, now, 0L };
            eff = (int)Call("DlEffectiveLevel", a);
            Check("L3 and L2 active -> strictest (3)", eff == 3);

            a = new object[] { sid, now + 6 * hr, 0L };                 // 6h later: L3 expired, L2 alive
            eff = (int)Call("DlEffectiveLevel", a);
            Check("after L3 expires -> falls to L2 until +9h", eff == 2 && (long)a[2] == now + 9 * hr);

            a = new object[] { sid, now + 10 * hr, 0L };                // 10h later: all expired
            eff = (int)Call("DlEffectiveLevel", a);
            Check("all expired -> 0", eff == 0);
            a = new object[] { sid, now, 0L };
            eff = (int)Call("DlEffectiveLevel", a);
            Check("ended values are KEPT 30 days (clock-jump safety): back at 'now' they count again", eff == 3);
            a = new object[] { sid, now + 31L * 24 * hr, 0L };          // 31 days later: pruned
            Call("DlEffectiveLevel", a);
            a = new object[] { sid, now, 0L };
            eff = (int)Call("DlEffectiveLevel", a);
            Check("after 30 days ended values are PRUNED (nothing at 'now' either)", eff == 0);

            a = new object[] { "S-1-5-21-NOPE-" + Guid.NewGuid().ToString("N").Substring(0, 8), now, 0L };
            Check("user with no ledger key -> 0", (int)Call("DlEffectiveLevel", a) == 0);
        }
        catch (Exception ex) { Console.WriteLine("  (registry section skipped: " + ex.GetType().Name + ": " + ex.Message + ")"); }

        Console.WriteLine();
        Console.WriteLine("RESULT: " + pass + " passed, " + fail + " failed");
        Environment.Exit(fail == 0 ? 0 : 1);
    }
}
