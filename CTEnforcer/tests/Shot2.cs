extern alias ui;
// Shot2: screenshots of the Blocksets tab and the editor (run under Xvfb). arg: tab | new | edit | once
using System; using System.Reflection; using System.Windows.Forms; using Microsoft.Win32; using ui::CTEnforcerShared;
static class Shot2 {
  static void Seed(){
    const string Key = @"SOFTWARE\CTEnforcer\Blocksets";
    try { Registry.LocalMachine.DeleteSubKeyTree(Key,false); } catch {}
    long now = DateTime.UtcNow.ToFileTimeUtc(), D = TimeSpan.TicksPerDay, M = TimeSpan.TicksPerMinute;
    ulong[] d = new ulong[7];
    for (int day = 1; day <= 5; day++) { for (int i = 18; i < 34; i++) d[day] |= 1UL << i; for (int i = 44; i < 48; i++) d[day] |= 1UL << i; }
    for (int i = 0; i < 12; i++) d[6] |= 1UL << i;
    d[(int)DateTime.Now.DayOfWeek] |= 1UL << BlocksetLogic.SlotOf(DateTime.Now);
    Blockset a = new Blockset(); a.Id = "B" + (now - 2*D); a.Rev = 2; a.Name = "Weekday games"; a.Kind = "weekly"; a.Week = BlocksetLogic.FormatWeek(d);
    a.LockUntilUtc = now + 20*D; a.Users = new[]{"UserA","UserB"}; a.Apps = new[]{"steam.exe", @"C:\Program Files\Epic Games\Launcher\EpicGamesLauncher.exe"};
    a.Titles = new[]{"*Steam Browser*"}; a.Sites = new[]{"store.steampowered.com","twitch.tv"}; a.CreatedBy = @"PC\UserA"; a.CreatedUtc = now - 2*D; a.ChangedBy = @"PC\UserB"; a.ChangedUtc = now - D;
    Blockset b = new Blockset(); b.Id = "B" + (now - M); b.Rev = 1; b.Name = "Exam focus"; b.Kind = "once"; b.StartUtc = now + 30*M; b.EndUtc = now + 210*M; b.LockUntilUtc = b.EndUtc;
    b.Users = new[]{"UserB"}; b.Titles = new[]{"*YouTube*","*Netflix*"}; b.Sites = new[]{"youtube.com"}; b.CreatedBy = @"PC\UserB"; b.CreatedUtc = now - M; b.ChangedBy = b.CreatedBy; b.ChangedUtc = b.CreatedUtc;
    Blockset c = new Blockset(); c.Id = "B" + (now - 9*D); c.Rev = 1; c.Name = "Late-night videos"; c.Kind = "weekly"; ulong[] e = new ulong[7]; for (int day = 0; day < 7; day++) for (int i = 2; i < 10; i++) e[day] |= 1UL << i;
    c.Week = BlocksetLogic.FormatWeek(e); c.LockUntilUtc = 0; c.Users = new[]{"UserA"}; c.Sites = new[]{"youtube.com","reddit.com"}; c.CreatedBy = @"PC\UserA"; c.CreatedUtc = now - 9*D; c.ChangedBy = c.CreatedBy; c.ChangedUtc = c.CreatedUtc;
    using (RegistryKey k = Registry.LocalMachine.CreateSubKey(Key)) { k.SetValue(a.Id, BlocksetLogic.ToJson(a)); k.SetValue(b.Id, BlocksetLogic.ToJson(b)); k.SetValue(c.Id, BlocksetLogic.ToJson(c)); }
  }
  [STAThread] static void Main(string[] args) {
    Application.EnableVisualStyles();
    Seed();
    Assembly asm = typeof(ui::CTRequest.UiPolicy).Assembly;
    Type t = asm.GetType("CTRequest.RequestForm");
    Form f;
    if (args[0] == "tab") {
      f = (Form)Activator.CreateInstance(t, true);
      TabControl tabs = (TabControl)t.GetField("_tabs", BindingFlags.NonPublic|BindingFlags.Instance).GetValue(f);
      tabs.SelectedIndex = 2;
      ListView lv = (ListView)t.GetField("_bsList", BindingFlags.NonPublic|BindingFlags.Instance).GetValue(f);
      f.Shown += delegate { if (lv.Items.Count > 0) { lv.Items[0].Selected = true; lv.Select(); } };
    } else {
      Type et = asm.GetType("CTRequest.BlocksetEditor");
      object orig = null;
      if (args[0] != "new") {
        foreach (object x in (System.Collections.IEnumerable)asm.GetType("CTEnforcerShared.BlocksetLogic").GetMethod("ReadAll").Invoke(null, null)) {
          string kind = (string)x.GetType().GetProperty("Kind").GetValue(x, null), name = (string)x.GetType().GetProperty("Name").GetValue(x, null);
          if ((args[0] == "edit" && name == "Weekday games") || (args[0] == "once" && kind == "once")) orig = x;
        }
      }
      f = (Form)Activator.CreateInstance(et, BindingFlags.Public|BindingFlags.Instance, null, new object[]{ orig, new[]{"UserA","UserB"}, "UserA", 365, 1440, 10080 }, null);
    }
    f.StartPosition = FormStartPosition.Manual; f.Location = new System.Drawing.Point(10, 10);
    Timer q = new Timer(); q.Interval = 7000; q.Tick += delegate { f.Close(); }; q.Start();
    Application.Run(f);
  }
}
