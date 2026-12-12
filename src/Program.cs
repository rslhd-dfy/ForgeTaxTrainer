using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Windows.Forms;
using ForgeTaxTrainer.Core;

namespace ForgeTaxTrainer
{
    internal static class Program
    {
        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                if (args.FirstOrDefault() == "probe") return Diag.Probe.Run(args.Skip(1).ToArray());
                if (args.FirstOrDefault() == "--help")
                {
                    Console.WriteLine("ForgeTax 修改器 1.1 · F2 显示/隐藏；再次启动显示面板。");
                    return 0;
                }
                using var show = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\ForgeTaxTrainer_Show_v11");
                using var mutex = new Mutex(true, @"Local\ForgeTaxTrainer_v11", out bool first);
                if (!first)
                {
                    // Transfer foreground permission only to the running copy of this application.
                    foreach (var peer in Process.GetProcessesByName("ForgeTaxTrainer"))
                    using (peer)
                    {
                        if (peer.Id == Environment.ProcessId) continue;
                        try { if (peer.MainModule?.FileName == Environment.ProcessPath) Native.AllowSetForegroundWindow(peer.Id); }
                        catch (System.ComponentModel.Win32Exception) { }
                    }
                    show.Set();
                    return 0;
                }
                Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                int tab = args.Length >= 2 && args[0] == "--tab" && int.TryParse(args[1], out int i) ? i : 0;
                using var panel = new UI.PanelForm(tab, show);
                Application.Run(panel);
                return 0;
            }
            catch (Exception ex)
            {
                MessageBox.Show(ex.Message, "ForgeTax 修改器启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                return 1;
            }
        }
    }
}
