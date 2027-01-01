using System; using System.Reflection; using System.Windows.Forms;
static class Shot { [STAThread] static void Main(string[] a) {
  Application.EnableVisualStyles();
  Type t = typeof(CTRequest.UiPolicy).Assembly.GetType("CTRequest.RequestForm");
  Form f = (Form)Activator.CreateInstance(t, true);
  f.StartPosition = FormStartPosition.Manual; f.Location = new System.Drawing.Point(10, 10);
  TabControl tabs = (TabControl)t.GetField("_tabs", BindingFlags.NonPublic|BindingFlags.Instance).GetValue(f);
  tabs.SelectedIndex = int.Parse(a[0]);
  f.Shown += delegate { MethodInfo rr = t.GetMethod("RefreshRules", BindingFlags.NonPublic|BindingFlags.Instance); if (rr != null && tabs.SelectedIndex == 4) rr.Invoke(f, null); };
  Timer q = new Timer(); q.Interval = 7000; q.Tick += delegate { f.Close(); }; q.Start();
  Application.Run(f); } }
