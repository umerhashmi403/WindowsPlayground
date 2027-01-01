using System;
using System.IO;
using System.Web.Script.Serialization;
using CTEnforcer;
static class D
{
    static void Main(string[] args)
    {
        Policy p = new JavaScriptSerializer().Deserialize<Policy>(File.ReadAllText(args[0]));
        DownloadRestrictPolicy d = p.DownloadRestrict;
        Console.WriteLine("DownloadRestrict present: " + (d != null));
        if (d != null) Console.WriteLine("  Enabled=" + d.Enabled + " Users=[" + string.Join(",", d.Users) + "] AllowedLevels=[" + string.Join(",", Array.ConvertAll(d.AllowedLevels, x => x.ToString())) + "] MaxMinutes=" + d.MaxMinutes);
        Console.WriteLine("Existing fields intact: BlockedUsers=" + string.Join(",", p.BlockedUsers)
            + " | UserWebRules=" + p.UserWebRules.Length + " | shared rule domains=" + p.UserWebRules[0].Domains.Length
            + " | AllowWindows=" + p.AllowWindows.Length + " | LockUserPolicyAcl=" + p.LockUserPolicyAcl + " | EnableSaturdayForfeit=" + p.EnableSaturdayForfeit);
        // old policy files (no DownloadRestrict key) must still load with the feature OFF
        Policy old = new JavaScriptSerializer().Deserialize<Policy>("{\"BlockedUsers\":[\"x\"]}");
        Console.WriteLine("Old-style policy -> DownloadRestrict null (feature off): " + (old.DownloadRestrict == null));
    }
}
