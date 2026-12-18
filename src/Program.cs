using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace BillingTool
{
    static class Program
    {
        [DllImport("user32.dll")] static extern bool SetProcessDPIAware();
        [DllImport("user32.dll")] static extern bool PrintWindow(IntPtr hwnd, IntPtr hdc, uint flags);

        [STAThread]
        static void Main(string[] args)
        {
            try { SetProcessDPIAware(); } catch { }
            // Without a target-framework attribute .NET falls back to legacy defaults (TLS 1.0 only), which
            // Microsoft's endpoints refuse. Ask for TLS 1.2 (and 1.3 where available) before any request.
            try
            {
                System.Net.ServicePointManager.SecurityProtocol = (System.Net.SecurityProtocolType)3072 | (System.Net.SecurityProtocolType)12288;
            }
            catch
            {
                System.Net.ServicePointManager.SecurityProtocol = (System.Net.SecurityProtocolType)3072;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            // Developer hooks, no network: --selftest <outFile>   --screenshot <outFolder>
            if (args.Length >= 2 && args[0] == "--selftest") { SelfTest(args[1]); return; }
            if (args.Length >= 2 && args[0] == "--screenshot") { Screenshots(args[1]); return; }
            if (args.Length >= 2 && args[0] == "--nettest") { NetTest(args[1]); return; }

            Application.ThreadException += delegate (object s, System.Threading.ThreadExceptionEventArgs e)
            {
                MessageBox.Show(e.Exception.ToString(), "Unexpected error");
            };
            Application.Run(new MainForm());
        }

        // Starts a real device-code sign-in for each client, records that Microsoft answered, then cancels. No account needed.
        static void NetTest(string outFile)
        {
            StringBuilder sb = new StringBuilder();
            AppSettings s = new AppSettings();
            string[][] cases = new string[][] {
                new string[] { "Billing", s.AzureClientId, "https://management.azure.com/user_impersonation" },
                new string[] { "Licenses", s.GraphClientId, "https://graph.microsoft.com/User.Read.All https://graph.microsoft.com/AuditLog.Read.All" }
            };
            foreach (string[] c in cases)
            {
                try
                {
                    System.Threading.CancellationTokenSource cts = new System.Threading.CancellationTokenSource();
                    System.Threading.Tasks.Task<string> t = DeviceCodeAuth.SignIn("organizations", c[1], c[2],
                        delegate (DeviceCodeInfo i) { sb.AppendLine(c[0] + ": OK, Microsoft returned a sign-in code (" + i.VerificationUri + ")"); cts.Cancel(); }, cts.Token);
                    try { t.Wait(60000); } catch (AggregateException) { }
                    if (!sb.ToString().Contains(c[0] + ": OK")) sb.AppendLine(c[0] + ": no code returned: " + (t.IsFaulted ? Errors.Flatten(t.Exception) : t.Status.ToString()));
                }
                catch (Exception ex) { sb.AppendLine(c[0] + ": FAILED: " + Errors.Flatten(ex)); }
            }
            sb.AppendLine("TLS setting in use: " + System.Net.ServicePointManager.SecurityProtocol);
            File.WriteAllText(outFile, sb.ToString());
        }

        static void SelfTest(string outFile)
        {
            StringBuilder sb = new StringBuilder();
            try
            {
                MainForm f = new MainForm();
                f.Show();
                f.TestScanSync();
                f.TestFakeCorrelate();
                f.TestBuildPackages();
                sb.AppendLine("PACKAGES:");
                sb.Append(f.TestPackageSummary());
                sb.AppendLine("SAVED FILES:");
                sb.Append(f.TestSaveAllFiles());
                f.Close();
            }
            catch (Exception ex) { sb.AppendLine("FAILED: " + ex); }
            File.WriteAllText(outFile, sb.ToString());
        }

        static void Screenshots(string folder)
        {
            Directory.CreateDirectory(folder);
            MainForm f = new MainForm();
            f.StartPosition = FormStartPosition.Manual;
            f.Location = new Point(-4000, 0);
            f.ShowInTaskbar = false;
            f.Show();
            f.TestScanSync();
            Snap(f, 1, Path.Combine(folder, "tab2_before_matching.png"));
            f.TestFakeCorrelate();
            f.TestBuildPackages();
            for (int i = 0; i < 4; i++) Snap(f, i, Path.Combine(folder, "tab" + (i + 1) + ".png"));
            f.Close();
        }

        static void Snap(MainForm f, int tab, string file)
        {
            f.TestSelectTab(tab);
            Application.DoEvents();
            System.Threading.Thread.Sleep(300);
            Application.DoEvents();
            using (Bitmap bmp = new Bitmap(f.Width, f.Height))
            {
                using (Graphics g = Graphics.FromImage(bmp))
                {
                    IntPtr hdc = g.GetHdc();
                    PrintWindow(f.Handle, hdc, 2);
                    g.ReleaseHdc(hdc);
                }
                bmp.Save(file, ImageFormat.Png);
            }
        }
    }
}
