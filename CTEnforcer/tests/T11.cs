// T11: the blockset editor (needs a display: run under xvfb-run) and the window -> service round-trip.
// Run with MONO_REGISTRY_PATH set; arg: policy.json
extern alias ui;
using System; using System.IO; using System.Text; using System.Reflection; using System.Collections.Generic;
using System.Web.Script.Serialization; using System.Windows.Forms; using Microsoft.Win32;
static class T11 {
  static int pass=0, fail=0;
  static void C(string n, bool ok){ if(ok)pass++; else {fail++; Console.WriteLine("  FAIL: "+n);} }
  const BindingFlags I = BindingFlags.NonPublic|BindingFlags.Instance|BindingFlags.Public;
  const string Key = @"SOFTWARE\CTEnforcer\Blocksets";
  static Type Ed = typeof(ui::CTRequest.UiPolicy).Assembly.GetType("CTRequest.BlocksetEditor");
  static Type Svc = typeof(CTEnforcer.CTEnforcerService);
  static T Get<T>(object o, string f){ return (T)Ed.GetField(f,I).GetValue(o); }
  static Form Editor(ui::CTEnforcerShared.Blockset orig){ return (Form)Activator.CreateInstance(Ed, I, null, new object[]{ orig, new[]{"UserA","UserB"}, "UserA", 365, 1440, 10080 }, null); }
  // Collect(nowFt, out probe, out err) -> the window's BlocksetEdit (or null and err)
  static ui::CTEnforcerShared.BlocksetEdit Collect(Form f, out string err){
    object[] a = { DateTime.UtcNow.ToFileTimeUtc(), null, null };
    var e = (ui::CTEnforcerShared.BlocksetEdit)Ed.GetMethod("Collect",I).Invoke(f,a); err = (string)a[2]; return e; }
  static string Line(ui::CTEnforcerShared.BlocksetEdit e){ return "BLOCKSET-SAVE " + Convert.ToBase64String(Encoding.UTF8.GetBytes(new JavaScriptSerializer().Serialize(e))); }
  static string Handle(object svc, CTEnforcer.Policy p, string line){ return (string)Svc.GetMethod("HandleRequest",I).Invoke(svc,new object[]{p,"S-1-5-21-1-2-3-1001",line}); }

  [STAThread] static void Main(string[] args){
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    var pol = new JavaScriptSerializer().Deserialize<CTEnforcer.Policy>(File.ReadAllText(args[0]));
    object svc = Activator.CreateInstance(Svc);
    string err;

    Console.WriteLine("== new weekly ==");
    Form f = Editor(null); f.Show();
    C("new: kind weekly, locked a week ahead, current account ticked", Get<RadioButton>(f,"_weekly").Checked && Get<CheckBox>(f,"_lockOn").Checked
      && Math.Abs((Get<DateTimePicker>(f,"_lockDate").Value - DateTime.Now).TotalDays - 7) < 1 && Get<List<CheckBox>>(f,"_users")[0].Checked && !Get<List<CheckBox>>(f,"_users")[1].Checked);
    C("empty name refused", Collect(f, out err)==null && err=="Give the blockset a name.");
    Get<TextBox>(f,"_name").Text = "Games";
    C("nothing to block refused", Collect(f, out err)==null && err.StartsWith("Add at least one"));
    Get<TextBox>(f,"_apps").Text = "steam.exe\r\n\r\n  epic.exe  \r\n";
    Get<TextBox>(f,"_titles").Text = "*Steam Browser*";
    C("empty grid refused", Collect(f, out err)==null && err.StartsWith("Mark at least one"));
    Ed.GetMethod("Mark",I).Invoke(f,new object[]{true});         // Mon-Fri 09:00-12:00 (the defaults)
    ulong[] days = Get<object>(f,"_grid").GetType().GetField("Days").GetValue(Get<object>(f,"_grid")) as ulong[];
    C("Block button marks Mon-Fri 09:00-12:00", days[1]==(63UL<<18) && days[5]==(63UL<<18) && days[0]==0 && days[6]==0);
    var e1 = Collect(f, out err);
    C("collects: blank lines dropped, trimmed, weekly, lock set ("+err+")", e1!=null && e1.Apps.Length==2 && e1.Apps[1]=="epic.exe" && e1.Kind=="weekly" && e1.LockUntilUtc > DateTime.UtcNow.ToFileTimeUtc());
    string r1 = Handle(svc, pol, Line(e1));
    C("the service accepts exactly what the window sends ("+r1+")", r1.StartsWith("OK Saved \"Games\""));
    Get<DateTimePicker>(f,"_lockDate").Value = DateTime.Now.AddMinutes(-5);
    C("lock date in the past refused by the window", Collect(f, out err)==null && err.StartsWith("The lock date"));
    f.Dispose();

    Console.WriteLine("== locked edit ==");
    ui::CTEnforcerShared.Blockset stored = null;
    foreach (var b in ui::CTEnforcerShared.BlocksetLogic.ReadAll()) stored = b;
    Form g = Editor(stored); g.Show();
    List<CheckBox> us = Get<List<CheckBox>>(g,"_users");
    C("locked: original account can't be unticked, the other can be added", !us[0].Enabled && us[0].Checked && us[1].Enabled);
    C("locked: kind and lock switch fixed; lock can only move later", !Get<RadioButton>(g,"_weekly").Enabled && !Get<CheckBox>(g,"_lockOn").Enabled
      && Get<DateTimePicker>(g,"_lockDate").MinDate == DateTime.FromFileTimeUtc(stored.LockUntilUtc).ToLocalTime());
    object grid = Get<object>(g,"_grid");
    MethodInfo setSlot = grid.GetType().GetMethod("SetSlot");
    C("locked: a blocked half-hour can't be freed on the grid", !(bool)setSlot.Invoke(grid,new object[]{1,18,false}) && ((ulong[])grid.GetType().GetField("Days").GetValue(grid))[1]==(63UL<<18));
    C("locked: a free half-hour can be blocked", (bool)setSlot.Invoke(grid,new object[]{1,30,true}));
    var same = Collect(g, out err);
    C("unchanged lock date is sent exactly ("+err+")", same!=null && same.LockUntilUtc==stored.LockUntilUtc);
    Get<TextBox>(g,"_apps").Text = "steam.exe";
    C("locked: removing a program caught by the window", Collect(g, out err)==null && err.Contains("only be made stricter") && err.Contains("epic.exe"));
    Get<TextBox>(g,"_apps").Text = "steam.exe\r\nEPIC.EXE\r\ngog.exe"; us[1].Checked = true; Get<TextBox>(g,"_sites").Text = "store.steampowered.com";
    var e2 = Collect(g, out err);
    string r2 = (e2==null) ? err : Handle(svc, pol, Line(e2));
    C("locked: stricter edit (case-insensitive kept items) accepted end to end ("+r2+")", r2.StartsWith("OK Updated"));
    g.Dispose();

    Console.WriteLine("== one-time ==");
    Form o = Editor(null); o.Show();
    Get<TextBox>(o,"_name").Text = "Focus"; Get<TextBox>(o,"_titles").Text = "*YouTube*"; Get<RadioButton>(o,"_once").Checked = true;
    C("one-time shows its own panel", !Get<GroupBox>(o,"_gWeek").Visible && Get<GroupBox>(o,"_gOnce").Visible);
    Get<NumericUpDown>(o,"_onceDelay").Value = 25; Get<ComboBox>(o,"_onceDelayUnit").SelectedIndex = 1;   // 25 hours
    C("start past 24 h refused by the window", Collect(o, out err)==null && err.StartsWith("The latest start"));
    Get<NumericUpDown>(o,"_onceDelay").Value = 0; Get<NumericUpDown>(o,"_onceLen").Value = 90; Get<ComboBox>(o,"_onceLenUnit").SelectedIndex = 0;
    var e3 = Collect(o, out err);
    C("x=0, y=90 min collected", e3!=null && e3.Kind=="once" && e3.StartInMinutes==0 && e3.Minutes==90);
    string r3 = Handle(svc, pol, Line(e3));
    C("one-time accepted by the service and in force at once ("+r3+")", r3.StartsWith("OK Saved \"Focus\""));
    o.Dispose();
    ui::CTEnforcerShared.Blockset focus = null;
    foreach (var b in ui::CTEnforcerShared.BlocksetLogic.ReadAll()) if (b.Name=="Focus") focus = b;
    C("stored one-time: 90 minutes from now, in force", focus!=null && focus.EndUtc-focus.StartUtc==90*TimeSpan.TicksPerMinute && ui::CTEnforcerShared.BlocksetLogic.ActiveAt(focus, DateTime.Now, DateTime.UtcNow.ToFileTimeUtc()));
    Form oe = Editor(focus); oe.Show();
    C("editing a one-time: times shown as text only", !Get<NumericUpDown>(oe,"_onceDelay").Visible && Get<Label>(oe,"_onceInfo").Text.Contains("can't change"));
    C("editing a one-time: the times panel is what shows", Get<GroupBox>(oe,"_gOnce").Visible && Get<Label>(oe,"_onceInfo").Visible);
    Get<TextBox>(oe,"_titles").Text = "*Twitch*";
    C("one-time: swapping its title for another caught", Collect(oe, out err)==null && err.Contains("only be made stricter"));
    Get<TextBox>(oe,"_titles").Text = "";
    C("one-time: emptying it caught", Collect(oe, out err)==null && err.StartsWith("Add at least one"));
    oe.Dispose();
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    Console.WriteLine("\nRESULT: "+pass+" passed, "+fail+" failed");
  }
}
