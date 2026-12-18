using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace BillingTool
{
    // ------------------------------------------------------------------
    // Device-code sign-in window: shows the code, opens the browser page.
    // ------------------------------------------------------------------
    public class SignInForm : Form
    {
        readonly CancellationTokenSource cts;
        Label lblMsg;
        TextBox txtCode;
        Button btnCopy, btnOpen, btnCancel;
        string url = "https://microsoft.com/devicelogin";

        public SignInForm(string title, CancellationTokenSource source)
        {
            cts = source;
            Text = title;
            FormBorderStyle = FormBorderStyle.FixedDialog;
            StartPosition = FormStartPosition.CenterParent;
            MaximizeBox = false; MinimizeBox = false; ShowInTaskbar = false;
            ClientSize = new Size(520, 220);
            Font = new Font("Segoe UI", 9F);

            lblMsg = new Label();
            lblMsg.SetBounds(16, 14, 488, 60);
            lblMsg.Text = "Contacting Microsoft...";
            Controls.Add(lblMsg);

            txtCode = new TextBox();
            txtCode.SetBounds(16, 84, 300, 40);
            txtCode.Font = new Font("Consolas", 20F, FontStyle.Bold);
            txtCode.ReadOnly = true;
            txtCode.TextAlign = HorizontalAlignment.Center;
            Controls.Add(txtCode);

            btnCopy = new Button(); btnCopy.Text = "Copy code"; btnCopy.SetBounds(326, 84, 86, 36); btnCopy.Enabled = false;
            btnCopy.Click += delegate { Clipboard.SetText(txtCode.Text); };
            Controls.Add(btnCopy);

            btnOpen = new Button(); btnOpen.Text = "Open page"; btnOpen.SetBounds(418, 84, 86, 36); btnOpen.Enabled = false;
            btnOpen.Click += delegate { try { Process.Start(url); } catch { } };
            Controls.Add(btnOpen);

            Label hint = new Label();
            hint.SetBounds(16, 138, 488, 36);
            hint.ForeColor = Color.DimGray;
            hint.Text = "Sign in with an account that has the access this step needs. This window closes by itself when sign-in completes. Nothing is stored on disk.";
            Controls.Add(hint);

            btnCancel = new Button(); btnCancel.Text = "Cancel"; btnCancel.SetBounds(418, 178, 86, 30);
            btnCancel.Click += delegate { cts.Cancel(); };
            Controls.Add(btnCancel);

            FormClosing += delegate { if (!cts.IsCancellationRequested) { try { cts.Cancel(); } catch { } } };
        }

        public void SetCode(DeviceCodeInfo i)
        {
            if (!string.IsNullOrEmpty(i.VerificationUri)) url = i.VerificationUri;
            txtCode.Text = i.UserCode;
            lblMsg.Text = "1. Click \"Open page\" (" + url + ")\r\n2. Type the code below when asked, then sign in and approve.";
            btnCopy.Enabled = true; btnOpen.Enabled = true;
            try { Clipboard.SetText(i.UserCode); } catch { }
        }
    }

    // ------------------------------------------------------------------
    // Main window
    // ------------------------------------------------------------------
    public class MainForm : Form
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        AppSettings settings;
        List<ProductEntry> productMap;

        // state
        string azureToken, graphToken;
        List<OnlineInvoice> online = new List<OnlineInvoice>();
        List<InvoiceInfo> invoices = new List<InvoiceInfo>();
        List<LicenseResult> results = new List<LicenseResult>();
        List<BillPackage> packages = null;
        List<TenantSku> skus; List<TenantUser> users; GraphClient graph;
        bool busy, loading;

        // shared
        TabControl tabs; TextBox txtLog;
        // tab 1
        DateTimePicker dtpFrom, dtpTo; TextBox txtPrefix, txtNames; CheckBox chkCredit, chkOverwrite;
        Button btnListOnline, btnDownload, btnScan, btnOpenInvoices;
        ListView lvOnline, lvLocal; Label lblOnline, lblLocal;
        // tab 2
        Button btnGraph, btnCorrelate; CheckBox chkGuests; Label lblGraph; ListView lvResults; TextBox txtNotes, txtLicense;
        // tab 3
        Button btnBuild, btnSaveAll, btnOpenOutput; Label lblPkg; ListView lvPackages;
        TextBox pPdf, pTxt, pBill, pDue, pAmount, pInvNo, pText; Label lblBillHuman, lblDragPdf, lblDragTxt;
        // settings
        TextBox sInvoice, sOutput, sPdf, sTenant, sAccount, sAzureClient, sGraphClient; Label lblPdfFound;

        public MainForm()
        {
            settings = Paths.LoadSettings();
            productMap = Paths.LoadProductMap();

            string ver = "";
            try { ver = " v" + FileVersionInfo.GetVersionInfo(System.Reflection.Assembly.GetExecutingAssembly().Location).ProductVersion; } catch { }
            Text = "Microsoft Billing to ApprovalMax Package Tool" + ver;
            AutoScaleMode = AutoScaleMode.Dpi;
            AutoScaleDimensions = new SizeF(96F, 96F);
            Font = new Font("Segoe UI", 9F);
            ClientSize = new Size(1200, 860);
            MinimumSize = new Size(1000, 720);

            SplitContainer split = new SplitContainer();
            split.Dock = DockStyle.Fill;
            split.Orientation = Orientation.Horizontal;
            split.FixedPanel = FixedPanel.Panel2;
            split.Panel2MinSize = 80;
            Controls.Add(split);
            split.SplitterDistance = 680;

            txtLog = new TextBox();
            txtLog.Multiline = true; txtLog.ReadOnly = true; txtLog.ScrollBars = ScrollBars.Vertical;
            txtLog.Dock = DockStyle.Fill; txtLog.Font = new Font("Consolas", 8.5F); txtLog.BackColor = Color.White;
            split.Panel2.Controls.Add(txtLog);

            tabs = new TabControl();
            tabs.Dock = DockStyle.Fill;
            split.Panel1.Controls.Add(tabs);

            t1 = new TabPage("1. Pull invoices");
            t2 = new TabPage("2. Match licenses");
            t3 = new TabPage("3. Bill package");
            t4 = new TabPage("Settings");
            tabs.TabPages.Add(t1); tabs.TabPages.Add(t2); tabs.TabPages.Add(t3); tabs.TabPages.Add(t4);
            // The tab contents are built in OnLoad, once the pages have their real size,
            // so right/bottom anchored controls start in the right place.

            tabs.SelectedIndexChanged += delegate
            {
                if (tabs.SelectedIndex == 2 && packages == null && results.Any(delegate (LicenseResult r) { return r.Done; })) BuildPackages();
            };
            FormClosing += delegate { ReadSettings(); Paths.SaveSettings(settings); };
            Shown += delegate
            {
                Log("Ready. Work left to right: 1. Pull invoices, 2. Match licenses, 3. Bill package.");
                string p = InvoiceParser.FindPdfToText(settings.PdfToTextPath);
                if (p == null) Log("WARNING: pdftotext.exe was not found. Set its path on the Settings tab (needed to read invoice PDFs).");
                else Log("pdftotext: " + p);
                Log("Invoice folder: " + settings.InvoiceFolder);
                Log("Output folder:  " + settings.OutputFolder);
                if (Directory.Exists(settings.InvoiceFolder) && Directory.GetFiles(settings.InvoiceFolder, "*.pdf").Length > 0)
                    Guard(ScanFolder);
            };
        }

        TabPage t1, t2, t3, t4;

        protected override void OnLoad(EventArgs e)
        {
            base.OnLoad(e);
            BuildTab1(t1); BuildTab2(t2); BuildTab3(t3); BuildTab4(t4);
            LoadSettingsToUi();
        }

        // ============================================================
        // Small UI helpers
        // ============================================================
        Label L(Control parent, string text, int x, int y, int w, int h)
        {
            Label l = new Label(); l.Text = text; l.SetBounds(x, y, w, h); parent.Controls.Add(l); return l;
        }
        Button B(Control parent, string text, int x, int y, int w, int h, EventHandler click)
        {
            Button b = new Button(); b.Text = text; b.SetBounds(x, y, w, h); b.UseVisualStyleBackColor = true; b.Click += click; parent.Controls.Add(b); return b;
        }
        TextBox T(Control parent, int x, int y, int w, bool multi)
        {
            TextBox t = new TextBox(); t.SetBounds(x, y, w, multi ? 100 : 23); if (multi) { t.Multiline = true; t.ScrollBars = ScrollBars.Vertical; t.AcceptsReturn = true; } parent.Controls.Add(t); return t;
        }
        ListView LV(Control parent, bool checks, int x, int y, int w, int h, string[] cols)
        {
            ListView lv = new ListView();
            lv.SetBounds(x, y, w, h);
            lv.View = View.Details; lv.FullRowSelect = true; lv.GridLines = true; lv.HideSelection = false; lv.CheckBoxes = checks; lv.MultiSelect = false;
            foreach (string c in cols)
            {
                string[] p = c.Split('|');
                lv.Columns.Add(p[0], int.Parse(p[1]));
            }
            parent.Controls.Add(lv);
            return lv;
        }

        public void Log(string msg)
        {
            if (txtLog.InvokeRequired) { txtLog.BeginInvoke(new Action<string>(Log), msg); return; }
            string line = DateTime.Now.ToString("HH:mm:ss") + "  " + msg + Environment.NewLine;
            txtLog.AppendText(line);
            // Also keep a copy on disk (billingtool.log beside the exe) so problems can be shared easily.
            try { File.AppendAllText(Path.Combine(Paths.ExeDir(), "billingtool.log"), DateTime.Now.ToString("yyyy-MM-dd ") + line, Encoding.UTF8); } catch { }
        }

        async void Guard(Func<Task> action)
        {
            if (busy) { Log("Busy - wait for the current step to finish."); return; }
            busy = true;
            Cursor = Cursors.AppStarting;
            try { ReadSettings(); await action(); }
            catch (OperationCanceledException) { Log("Cancelled."); }
            catch (Exception ex)
            {
                string detail = Errors.Flatten(ex);
                Log("ERROR: " + detail);
                if (detail.IndexOf("expired", StringComparison.OrdinalIgnoreCase) >= 0) { azureToken = null; graphToken = null; graph = null; }
                MessageBox.Show(this, detail, "Problem", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
            finally { busy = false; Cursor = Cursors.Default; }
        }

        async Task<string> SignIn(string title, string clientId, string scope)
        {
            using (CancellationTokenSource cts = new CancellationTokenSource())
            {
                SignInForm f = new SignInForm(title, cts);
                f.Show(this);
                try
                {
                    return await DeviceCodeAuth.SignIn(settings.TenantId, clientId, scope, delegate (DeviceCodeInfo i)
                    {
                        f.SetCode(i);
                        Log("Sign-in code: " + i.UserCode + "  (page: " + i.VerificationUri + ")");
                    }, cts.Token);
                }
                finally { f.Close(); }
            }
        }

        static string D(DateTime? d, string fmt) { return d.HasValue ? d.Value.ToString(fmt, Inv) : ""; }
        static string Money(decimal? m) { return m.HasValue ? m.Value.ToString("0.00", Inv) : ""; }

        // ============================================================
        // Tab 1: pull invoices
        // ============================================================
        void BuildTab1(TabPage t)
        {
            L(t, "Verify: the invoices listed below are the ones you expect, and that each PDF was read correctly (number, date, amount, period, products). Untick any you want to skip.", 8, 6, 1150, 18);

            GroupBox gb = new GroupBox(); gb.Text = "Download from Microsoft (Azure Billing API, read only)";
            gb.SetBounds(8, 28, 1160, 250); gb.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            t.Controls.Add(gb);

            L(gb, "Invoices dated from", 10, 26, 110, 18);
            dtpFrom = new DateTimePicker(); dtpFrom.Format = DateTimePickerFormat.Short; dtpFrom.SetBounds(122, 22, 110, 23);
            dtpFrom.Value = DateTime.Today.AddDays(-45); gb.Controls.Add(dtpFrom);
            L(gb, "to", 240, 26, 20, 18);
            dtpTo = new DateTimePicker(); dtpTo.Format = DateTimePickerFormat.Short; dtpTo.SetBounds(262, 22, 110, 23);
            dtpTo.Value = DateTime.Today; gb.Controls.Add(dtpTo);
            L(gb, "Number starts with", 390, 26, 110, 18);
            txtPrefix = T(gb, 502, 22, 60, false);
            chkCredit = new CheckBox(); chkCredit.Text = "Include credit notes"; chkCredit.SetBounds(580, 22, 140, 23); gb.Controls.Add(chkCredit);
            chkOverwrite = new CheckBox(); chkOverwrite.Text = "Overwrite existing files"; chkOverwrite.SetBounds(726, 22, 160, 23); gb.Controls.Add(chkOverwrite);

            btnListOnline = B(gb, "Sign in and list invoices", 10, 52, 190, 28, delegate { Guard(ListOnline); });
            btnDownload = B(gb, "Download ticked invoices", 208, 52, 190, 28, delegate { Guard(DownloadChecked); });
            L(gb, "or look up invoice numbers:", 410, 58, 150, 18);
            txtNames = T(gb, 562, 54, 260, false);
            lblOnline = L(gb, "Not signed in.", 832, 58, 320, 18);

            lvOnline = LV(gb, true, 10, 88, 1138, 152, new string[] { "Invoice|120", "Invoice date|90", "Service period|180", "Document|80", "Amount|100", "Billing profile|200", "Account|170", "Status|170" });
            lvOnline.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;

            L(t, "Invoice PDFs in the invoice folder, as read by this tool:", 8, 288, 500, 18);
            btnScan = B(t, "Re-read PDFs in folder", 520, 283, 170, 26, delegate { Guard(ScanFolder); });
            btnOpenInvoices = B(t, "Open invoice folder", 698, 283, 150, 26, delegate { OpenFolder(settings.InvoiceFolder); });
            lblLocal = L(t, "", 860, 288, 300, 18);

            lvLocal = LV(t, true, 8, 316, 1160, 300, new string[] { "PDF file|170", "Invoice no.|100", "Invoice (bill) date|110", "Due date|80", "Amount|80", "Service period|150", "Term|65", "Qty|45", "Products recognised|260", "Problems|200" });
            lvLocal.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            lvLocal.ItemChecked += delegate { if (!fillingLocal) RefreshPendingResults(); };
        }

        bool fillingLocal;

        // Step 2 lists the invoices ticked in step 1 right away (marked "Not matched yet"),
        // so you can see what will be matched before clicking the Match button.
        void RefreshPendingResults()
        {
            foreach (LicenseResult r in results) { if (r.Done) return; }   // keep real results; re-run Match to refresh
            List<LicenseResult> l = new List<LicenseResult>();
            foreach (ListViewItem it in lvLocal.Items)
            {
                if (!it.Checked) continue;
                InvoiceInfo inv = (InvoiceInfo)it.Tag;
                foreach (ProductEntry p in inv.Products)
                {
                    LicenseResult r = new LicenseResult(); r.Invoice = inv; r.Product = p; r.QtyCheck = "Not matched yet"; r.Coverage = "";
                    l.Add(r);
                }
            }
            results = l; packages = null;
            FillResults();
        }

        async Task ListOnline()
        {
            if (azureToken == null)
                azureToken = await SignIn("Sign in to Microsoft billing", settings.AzureClientId, "https://management.azure.com/user_impersonation");
            BillingClient c = new BillingClient(azureToken);
            DateTime from = dtpFrom.Value.Date, to = dtpTo.Value.Date;
            Log("Listing invoices dated " + from.ToString("yyyy-MM-dd") + " to " + to.ToString("yyyy-MM-dd") + "...");
            string[] names = null;
            if (txtNames.Text.Trim().Length > 0) names = txtNames.Text.Split(new char[] { ',', ';', ' ', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            if (names != null) Log("Looking up invoice number(s): " + string.Join(", ", names));
            online = await c.ListInvoices(from, to, txtPrefix.Text.Trim(), chkCredit.Checked, settings.BillingAccountName, names, Log);
            lvOnline.Items.Clear();
            foreach (OnlineInvoice o in online)
            {
                bool exists = File.Exists(Path.Combine(settings.InvoiceFolder, o.FileName));
                o.Status = exists ? "Already in folder" : "";
                ListViewItem it = new ListViewItem(o.InvoiceName);
                it.SubItems.Add(o.InvoiceDate); it.SubItems.Add(o.ServicePeriod); it.SubItems.Add(o.DocKind);
                it.SubItems.Add(o.Amount); it.SubItems.Add(o.Profile); it.SubItems.Add(o.Account); it.SubItems.Add(o.Status);
                it.Tag = o; it.Checked = !exists;
                lvOnline.Items.Add(it);
            }
            lblOnline.Text = "Signed in. " + online.Count + " document(s) found.";
            Log(online.Count + " document(s) found. Tick the ones to download.");
        }

        async Task DownloadChecked()
        {
            if (azureToken == null) throw new Exception("List the invoices first (this signs you in).");
            BillingClient c = new BillingClient(azureToken);
            Directory.CreateDirectory(settings.InvoiceFolder);
            int ok = 0, skipped = 0, failed = 0;
            foreach (ListViewItem it in lvOnline.Items.Cast<ListViewItem>().ToList())
            {
                if (!it.Checked) continue;
                OnlineInvoice o = (OnlineInvoice)it.Tag;
                string file = Path.Combine(settings.InvoiceFolder, o.FileName);
                if (File.Exists(file) && !chkOverwrite.Checked) { it.SubItems[7].Text = "Skipped (exists)"; skipped++; continue; }
                try
                {
                    it.SubItems[7].Text = "Downloading...";
                    await c.Download(o, file);
                    it.SubItems[7].Text = "Downloaded"; ok++;
                    Log("Downloaded " + o.FileName);
                }
                catch (Exception ex)
                {
                    it.SubItems[7].Text = "FAILED"; failed++;
                    Log("Download failed for " + o.InvoiceName + ": " + Errors.Flatten(ex));
                }
            }
            Log("Download finished: " + ok + " downloaded, " + skipped + " skipped, " + failed + " failed.");
            await ScanFolder();
        }

        string ResolvePdfToText()
        {
            string p = InvoiceParser.FindPdfToText(settings.PdfToTextPath);
            if (p == null) throw new Exception("pdftotext.exe was not found. Set its path on the Settings tab.");
            return p;
        }

        async Task ScanFolder()
        {
            string pdftotext = ResolvePdfToText();
            if (!Directory.Exists(settings.InvoiceFolder)) throw new Exception("Invoice folder not found: " + settings.InvoiceFolder);
            string[] files = Directory.GetFiles(settings.InvoiceFolder, "*.pdf");
            Array.Sort(files, StringComparer.OrdinalIgnoreCase);
            List<ProductEntry> map = productMap;
            Log("Reading " + files.Length + " PDF(s)...");
            invoices = await Task.Run(delegate
            {
                List<InvoiceInfo> l = new List<InvoiceInfo>();
                foreach (string f in files) l.Add(InvoiceParser.Parse(pdftotext, f, map));
                return l;
            });
            invoices = invoices.OrderBy(delegate (InvoiceInfo i) { return i.InvoiceDate ?? DateTime.MinValue; }).ThenBy(delegate (InvoiceInfo i) { return i.FileName; }).ToList();
            fillingLocal = true;
            lvLocal.Items.Clear();
            foreach (InvoiceInfo i in invoices)
            {
                List<string> problems = new List<string>();
                if (i.Error != null) problems.Add(i.Error);
                if (i.Products.Count == 0 && i.Error == null) problems.Add("No product recognised (add it to productmap.json)");
                if (!i.InvoiceDate.HasValue && i.Error == null) problems.Add("Invoice date not found");
                if (!i.Amount.HasValue && i.Error == null) problems.Add("Amount not found");
                ListViewItem it = new ListViewItem(i.FileName);
                it.SubItems.Add(i.InvoiceNumber);
                it.SubItems.Add(D(i.InvoiceDate, "yyyy-MM-dd"));
                it.SubItems.Add(D(i.DueDate, "yyyy-MM-dd"));
                it.SubItems.Add(i.Amount.HasValue ? Money(i.Amount) + " " + i.Currency : "");
                it.SubItems.Add(i.PeriodText);
                it.SubItems.Add(i.Term);
                it.SubItems.Add(i.Qty.HasValue ? i.Qty.Value.ToString() : "");
                it.SubItems.Add(i.ProductNames);
                it.SubItems.Add(string.Join("; ", problems.ToArray()));
                it.Tag = i;
                if (problems.Count > 0) it.BackColor = Color.MistyRose;
                it.Checked = i.Products.Count > 0 && i.Error == null;
                lvLocal.Items.Add(it);
                Log("  " + i.FileName + " -> " + i.InvoiceNumber + ", " + D(i.InvoiceDate, "yyyy-MM-dd") + ", " + Money(i.Amount) + ", " + i.PeriodText + ", " + (i.ProductNames.Length > 0 ? i.ProductNames : "NO PRODUCT"));
            }
            lblLocal.Text = invoices.Count + " PDF(s) read.";
            fillingLocal = false;
            results = new List<LicenseResult>(); packages = null;
            lvPackages.Items.Clear();
            RefreshPendingResults();
        }

        // ============================================================
        // Tab 2: match licenses
        // ============================================================
        void BuildTab2(TabPage t)
        {
            L(t, "The invoices ticked in step 1 are listed here. Click \"Match licenses\" to fill in who held each license. Orange/red rows need a look. The text box is what goes into ApprovalMax; you can edit it.", 8, 6, 1150, 18);
            btnGraph = B(t, "Sign in to Microsoft 365 and load licenses", 8, 30, 280, 28, delegate { Guard(LoadTenant); });
            btnCorrelate = B(t, "Match licenses to ticked invoices", 296, 30, 250, 28, delegate { Guard(Correlate); });
            chkGuests = new CheckBox(); chkGuests.Text = "Include guest users"; chkGuests.SetBounds(556, 33, 150, 23); t.Controls.Add(chkGuests);
            lblGraph = L(t, "Not signed in.", 712, 36, 450, 18);

            lvResults = LV(t, true, 8, 66, 1160, 230, new string[] { "Invoice no.|100", "Invoice total|105", "Product|200", "Tenant SKU|175", "Service period|160", "Billed qty|65", "Listed users|75", "Qty check|140", "License history|110" });
            lvResults.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lvResults.SelectedIndexChanged += delegate { ShowSelectedResult(); };
            lvResults.ItemChecked += delegate (object s, ItemCheckedEventArgs e)
            {
                LicenseResult r = e.Item.Tag as LicenseResult;
                if (r != null) { r.Include = e.Item.Checked; packages = null; }
            };

            L(t, "Warnings for the selected row:", 8, 304, 300, 18);
            txtNotes = T(t, 8, 324, 1160, true); txtNotes.Height = 44; txtNotes.ReadOnly = true; txtNotes.BackColor = Color.LightYellow;
            txtNotes.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            L(t, "License text for ApprovalMax (editable):", 8, 376, 400, 18);
            txtLicense = T(t, 8, 396, 1160, true); txtLicense.Height = 220;
            txtLicense.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            txtLicense.TextChanged += delegate
            {
                if (loading || lvResults.SelectedItems.Count == 0) return;
                LicenseResult r = lvResults.SelectedItems[0].Tag as LicenseResult;
                if (r != null) { r.Text = txtLicense.Text; packages = null; }
            };
        }

        async Task LoadTenant()
        {
            if (graphToken == null)
                graphToken = await SignIn("Sign in to Microsoft 365", settings.GraphClientId,
                    "https://graph.microsoft.com/User.Read.All https://graph.microsoft.com/Organization.Read.All https://graph.microsoft.com/AuditLog.Read.All https://graph.microsoft.com/Directory.Read.All");
            graph = new GraphClient(graphToken);
            Log("Loading Microsoft licenses...");
            skus = await graph.GetSkus();
            Log("License SKUs in the tenant:");
            foreach (TenantSku s in skus) Log("  " + s.PartNumber + "  (assigned: " + s.Consumed + ")");
            Log("Loading licensed users...");
            users = await graph.GetUsers(chkGuests.Checked);
            Log("  Licensed users: " + users.Count);
            lblGraph.Text = "Signed in. " + skus.Count + " SKUs, " + users.Count + " licensed users loaded.";
        }

        async Task Correlate()
        {
            List<InvoiceInfo> chosen = new List<InvoiceInfo>();
            foreach (ListViewItem it in lvLocal.Items) { if (it.Checked) chosen.Add((InvoiceInfo)it.Tag); }
            if (chosen.Count == 0) throw new Exception("No invoices are ticked in step 1.");
            if (graph == null || skus == null || users == null) await LoadTenant();

            List<LicenseResult> work = new List<LicenseResult>();
            foreach (InvoiceInfo inv in chosen)
                foreach (ProductEntry p in inv.Products)
                {
                    LicenseResult r = new LicenseResult(); r.Invoice = inv; r.Product = p; work.Add(r);
                }
            if (work.Count == 0) throw new Exception("None of the ticked invoices has a recognised product.");
            await LicenseEngine.Correlate(work, skus, users, graph, chkGuests.Checked, Log);
            results = work; packages = null;
            FillResults();
            Log("Matching finished: " + work.Count + " row(s). Review step 2, then go to step 3.");
        }

        void FillResults()
        {
            loading = true;
            lvResults.Items.Clear();
            foreach (LicenseResult r in results)
            {
                ListViewItem it = new ListViewItem(r.Invoice.InvoiceNumber);
                // Invoice total, tax included. On an invoice with several products the total covers all of them.
                it.SubItems.Add(r.Invoice.Amount.HasValue ? r.Invoice.Amount.Value.ToString("N2", Inv) + " " + r.Invoice.Currency : "");
                it.SubItems.Add(r.Product.Display);
                it.SubItems.Add(r.SkuPart);
                it.SubItems.Add(r.Invoice.PeriodText);
                it.SubItems.Add(r.Invoice.Products.Count == 1 && r.Invoice.Qty.HasValue ? r.Invoice.Qty.Value.ToString() : "");
                it.SubItems.Add(r.Done && r.Product.Licensed ? r.ListedCount.ToString() : "");
                it.SubItems.Add(r.QtyCheck);
                it.SubItems.Add(r.Coverage);
                it.Tag = r;
                if (r.QtyCheck.StartsWith("SKU NOT FOUND")) it.BackColor = Color.LightCoral;
                else if (r.QtyCheck.StartsWith("MISMATCH") || r.Coverage == "CURRENT ONLY") it.BackColor = Color.Moccasin;
                it.Checked = r.Include;
                lvResults.Items.Add(it);
            }
            loading = false;
            if (lvResults.Items.Count > 0) lvResults.Items[0].Selected = true;
        }

        void ShowSelectedResult()
        {
            loading = true;
            if (lvResults.SelectedItems.Count == 0) { txtNotes.Text = ""; txtLicense.Text = ""; }
            else
            {
                LicenseResult r = (LicenseResult)lvResults.SelectedItems[0].Tag;
                txtNotes.Text = r.Notes;
                txtLicense.Text = r.Text;
            }
            loading = false;
        }

        // ============================================================
        // Tab 3: bill package
        // ============================================================
        void BuildTab3(TabPage t)
        {
            L(t, "Verify, then drag the PDF and TXT into ApprovalMax, or copy each field with its button. Everything here is editable.", 8, 6, 1150, 18);
            btnBuild = B(t, "Rebuild from step 2", 8, 28, 160, 28, delegate { if (!results.Any(delegate (LicenseResult r) { return r.Done; })) { MessageBox.Show(this, "Run step 2 first.", "Nothing to build"); return; } BuildPackages(); });
            btnSaveAll = B(t, "Save all package files", 176, 28, 180, 28, delegate { Guard(SaveAll); });
            btnOpenOutput = B(t, "Open output folder", 364, 28, 150, 28, delegate { OpenFolder(settings.OutputFolder); });
            lblPkg = L(t, "", 524, 34, 640, 18);

            lvPackages = LV(t, false, 8, 62, 1160, 120, new string[] { "Invoice no.|110", "Package name|450", "Bill date|90", "Due date|90", "Amount|90", "Files saved|90" });
            lvPackages.Anchor = AnchorStyles.Top | AnchorStyles.Left | AnchorStyles.Right;
            lvPackages.SelectedIndexChanged += delegate { ShowSelectedPackage(); };

            int y = 194;
            pPdf = PRow(t, "PDF file name", y, null); y += 30;
            pTxt = PRow(t, "TXT file name", y, null); y += 30;
            pBill = PRow(t, "Bill date", y, "bill"); y += 30;
            pDue = PRow(t, "Due date", y, null); y += 30;
            pAmount = PRow(t, "Amount (tax incl.)", y, null); y += 30;
            pInvNo = PRow(t, "Invoice number", y, null); y += 30;

            lblDragPdf = new Label(); lblDragPdf.SetBounds(820, 194, 170, 110); lblDragPdf.Text = "PDF\r\n\r\nDrag this into the ApprovalMax page";
            lblDragTxt = new Label(); lblDragTxt.SetBounds(1000, 194, 170, 110); lblDragTxt.Text = "TXT\r\n\r\nDrag this into the ApprovalMax page";
            foreach (Label d in new Label[] { lblDragPdf, lblDragTxt })
            {
                d.BorderStyle = BorderStyle.FixedSingle; d.BackColor = Color.AliceBlue; d.TextAlign = ContentAlignment.MiddleCenter; d.Cursor = Cursors.Hand;
                d.Font = new Font("Segoe UI", 10F, FontStyle.Bold);
                d.Anchor = AnchorStyles.Top | AnchorStyles.Right;
                t.Controls.Add(d);
            }
            lblDragPdf.MouseDown += delegate (object s, MouseEventArgs e) { DragFile(e, true); };
            lblDragTxt.MouseDown += delegate (object s, MouseEventArgs e) { DragFile(e, false); };
            Label hint = L(t, "Dragging saves the file first, named as shown on the left.", 820, 310, 350, 36);
            hint.ForeColor = Color.DimGray; hint.Anchor = AnchorStyles.Top | AnchorStyles.Right;

            L(t, "License text (description):", 8, 380, 300, 18);
            B(t, "Copy text", 1060, 374, 108, 26, delegate { CopyText(pText.Text); }).Anchor = AnchorStyles.Top | AnchorStyles.Right;
            pText = T(t, 8, 402, 1160, true); pText.Height = 210;
            pText.Anchor = AnchorStyles.Top | AnchorStyles.Bottom | AnchorStyles.Left | AnchorStyles.Right;
            pText.TextChanged += delegate { PackageEdited(); };
        }

        TextBox PRow(TabPage t, string label, int y, string kind)
        {
            L(t, label, 8, y + 3, 120, 18);
            TextBox tb = T(t, 132, y, 520, false);
            tb.TextChanged += delegate { PackageEdited(); if (kind == "bill") UpdateBillHuman(); };
            B(t, "Copy", 662, y - 1, 70, 25, delegate { CopyText(tb.Text); });
            if (kind == "bill") { lblBillHuman = L(t, "", 738, y + 3, 80, 18); lblBillHuman.ForeColor = Color.DimGray; }
            return tb;
        }

        void UpdateBillHuman()
        {
            DateTime d;
            if (DateTime.TryParseExact(pBill.Text.Trim(), "yyyy-MM-dd", Inv, DateTimeStyles.None, out d)) lblBillHuman.Text = d.ToString("d MMM yyyy", Inv);
            else lblBillHuman.Text = "";
        }

        void CopyText(string s)
        {
            if (string.IsNullOrEmpty(s)) return;
            try { Clipboard.SetText(s); Log("Copied to clipboard (" + s.Length + " characters)."); } catch (Exception ex) { Log("Clipboard error: " + ex.Message); }
        }

        void BuildPackages()
        {
            List<BillPackage> list = new List<BillPackage>();
            Dictionary<InvoiceInfo, BillPackage> map = new Dictionary<InvoiceInfo, BillPackage>();
            foreach (LicenseResult r in results)
            {
                if (!r.Include || !r.Done) continue;
                BillPackage p;
                if (!map.TryGetValue(r.Invoice, out p)) { p = new BillPackage(); p.Invoice = r.Invoice; map[r.Invoice] = p; list.Add(p); }
                p.Results.Add(r);
            }
            Dictionary<string, int> counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            Dictionary<BillPackage, string> keys = new Dictionary<BillPackage, string>();
            foreach (BillPackage p in list)
            {
                List<string> parts = new List<string>(); List<string> texts = new List<string>();
                foreach (LicenseResult r in p.Results) { parts.Add(r.Product.FileName); texts.Add(r.Text); }
                string key = string.Join(" + ", parts.ToArray());
                string amt = Money(p.Invoice.Amount);
                if (amt.Length > 0) key += " " + amt;
                keys[p] = key;
                counts[key] = counts.ContainsKey(key) ? counts[key] + 1 : 1;
                p.Text = string.Join(Environment.NewLine + Environment.NewLine, texts.ToArray());
                p.BillDate = D(p.Invoice.InvoiceDate, "yyyy-MM-dd");
                p.DueDate = D(p.Invoice.DueDate, "yyyy-MM-dd");
                p.Amount = amt;
                p.InvoiceNumber = p.Invoice.InvoiceNumber;
            }
            foreach (BillPackage p in list)
            {
                string key = keys[p];
                if (counts[key] > 1) key += " - " + p.Invoice.InvoiceNumber;
                key = Paths.SafeFileName(key);
                p.PdfName = key + ".pdf"; p.TxtName = key + ".txt";
            }
            packages = list;
            lvPackages.Items.Clear();
            foreach (BillPackage p in packages)
            {
                ListViewItem it = new ListViewItem(p.InvoiceNumber);
                it.SubItems.Add(p.PdfName); it.SubItems.Add(p.BillDate); it.SubItems.Add(p.DueDate); it.SubItems.Add(p.Amount); it.SubItems.Add("");
                it.Tag = p; lvPackages.Items.Add(it);
            }
            lblPkg.Text = packages.Count + " package(s) built from the ticked rows in step 2.";
            Log(packages.Count + " package(s) built.");
            if (lvPackages.Items.Count > 0) lvPackages.Items[0].Selected = true; else ShowSelectedPackage();
        }

        BillPackage CurrentPackage()
        {
            if (lvPackages.SelectedItems.Count == 0) return null;
            return lvPackages.SelectedItems[0].Tag as BillPackage;
        }

        void ShowSelectedPackage()
        {
            loading = true;
            BillPackage p = CurrentPackage();
            if (p == null) { pPdf.Text = pTxt.Text = pBill.Text = pDue.Text = pAmount.Text = pInvNo.Text = pText.Text = ""; }
            else
            {
                pPdf.Text = p.PdfName; pTxt.Text = p.TxtName; pBill.Text = p.BillDate; pDue.Text = p.DueDate;
                pAmount.Text = p.Amount; pInvNo.Text = p.InvoiceNumber; pText.Text = p.Text;
            }
            loading = false;
            if (lblBillHuman != null) UpdateBillHuman();
        }

        void PackageEdited()
        {
            if (loading) return;
            BillPackage p = CurrentPackage();
            if (p == null) return;
            p.PdfName = pPdf.Text; p.TxtName = pTxt.Text; p.BillDate = pBill.Text; p.DueDate = pDue.Text;
            p.Amount = pAmount.Text; p.InvoiceNumber = pInvNo.Text; p.Text = pText.Text;
            ListViewItem it = lvPackages.SelectedItems[0];
            it.SubItems[0].Text = p.InvoiceNumber; it.SubItems[1].Text = p.PdfName; it.SubItems[2].Text = p.BillDate; it.SubItems[3].Text = p.DueDate; it.SubItems[4].Text = p.Amount;
        }

        // Writes the named PDF copy and the TXT for one package; returns the two paths.
        string[] SavePackage(BillPackage p)
        {
            Directory.CreateDirectory(settings.OutputFolder);
            string pdf = Path.Combine(settings.OutputFolder, Paths.SafeFileName(p.PdfName));
            string txt = Path.Combine(settings.OutputFolder, Paths.SafeFileName(p.TxtName));
            if (!string.Equals(Path.GetFullPath(p.Invoice.PdfPath), Path.GetFullPath(pdf), StringComparison.OrdinalIgnoreCase))
                File.Copy(p.Invoice.PdfPath, pdf, true);
            File.WriteAllText(txt, p.Text, new UTF8Encoding(false));
            foreach (ListViewItem it in lvPackages.Items) { if (it.Tag == p) it.SubItems[5].Text = "Saved"; }
            return new string[] { pdf, txt };
        }

        async Task SaveAll()
        {
            if (packages == null || packages.Count == 0) throw new Exception("There are no packages. Build them first.");
            foreach (BillPackage p in packages)
            {
                string[] f = SavePackage(p);
                Log("Saved " + Path.GetFileName(f[0]) + " and " + Path.GetFileName(f[1]));
            }
            Log("Files are in " + settings.OutputFolder);
            await Task.FromResult(0);
        }

        void DragFile(MouseEventArgs e, bool pdf)
        {
            if (e.Button != MouseButtons.Left) return;
            BillPackage p = CurrentPackage();
            if (p == null) return;
            try
            {
                ReadSettings();
                string[] f = SavePackage(p);
                string path = pdf ? f[0] : f[1];
                DataObject data = new DataObject(DataFormats.FileDrop, new string[] { path });
                (pdf ? lblDragPdf : lblDragTxt).DoDragDrop(data, DragDropEffects.Copy);
            }
            catch (Exception ex) { Log("ERROR: " + ex.Message); MessageBox.Show(this, ex.Message, "Could not prepare the file", MessageBoxButtons.OK, MessageBoxIcon.Warning); }
        }

        // ============================================================
        // Tab 4: settings
        // ============================================================
        void BuildTab4(TabPage t)
        {
            int y = 16;
            sInvoice = SRow(t, "Invoice folder", y, true); y += 34;
            sOutput = SRow(t, "Output folder", y, true); y += 34;
            sPdf = SRow(t, "pdftotext.exe (optional)", y, false);
            B(t, "Browse...", 800, y - 1, 80, 25, delegate
            {
                OpenFileDialog d = new OpenFileDialog(); d.Filter = "pdftotext.exe|pdftotext.exe|All files|*.*";
                if (d.ShowDialog(this) == DialogResult.OK) sPdf.Text = d.FileName;
            });
            y += 28;
            lblPdfFound = L(t, "", 170, y, 800, 18); lblPdfFound.ForeColor = Color.DimGray; y += 34;
            sTenant = SRow(t, "Tenant ID or domain", y, false); y += 34;
            sAccount = SRow(t, "Billing account (blank = all)", y, false); y += 34;
            sAzureClient = SRow(t, "Billing sign-in client ID", y, false); y += 34;
            sGraphClient = SRow(t, "License sign-in client ID", y, false); y += 44;
            B(t, "Edit product map", 170, y, 140, 28, delegate
            {
                Paths.LoadProductMap();
                try { Process.Start("notepad.exe", Paths.ProductMapFile()); } catch (Exception ex) { Log("Could not open the product map: " + ex.Message); }
            });
            B(t, "Reload product map", 318, y, 150, 28, delegate { productMap = Paths.LoadProductMap(); Log("Product map reloaded (" + productMap.Count + " products). Re-read the PDFs in step 1 to apply it."); });
            B(t, "Save settings", 476, y, 120, 28, delegate { ReadSettings(); Paths.SaveSettings(settings); Log("Settings saved."); });
            y += 44;
            Label note = L(t, "Settings and the product map are saved beside the program (settings.json, productmap.json). Sign-in tokens are never saved.\r\nThe product map tells the tool which words on an invoice identify a product and which license SKU in your tenant it belongs to.", 170, y, 900, 40);
            note.ForeColor = Color.DimGray;
        }

        TextBox SRow(TabPage t, string label, int y, bool folder)
        {
            L(t, label, 12, y + 3, 150, 18);
            TextBox tb = T(t, 170, y, 620, false);
            if (folder)
                B(t, "Browse...", 800, y - 1, 80, 25, delegate
                {
                    FolderBrowserDialog d = new FolderBrowserDialog(); d.SelectedPath = tb.Text;
                    if (d.ShowDialog(this) == DialogResult.OK) tb.Text = d.SelectedPath;
                });
            return tb;
        }

        void LoadSettingsToUi()
        {
            sInvoice.Text = settings.InvoiceFolder; sOutput.Text = settings.OutputFolder; sPdf.Text = settings.PdfToTextPath ?? "";
            sTenant.Text = settings.TenantId; sAccount.Text = settings.BillingAccountName ?? "";
            sAzureClient.Text = settings.AzureClientId; sGraphClient.Text = settings.GraphClientId;
            chkGuests.Checked = settings.IncludeGuests;
            ShowPdfFound();
        }

        void ShowPdfFound()
        {
            string p = InvoiceParser.FindPdfToText(sPdf.Text.Trim());
            lblPdfFound.Text = p == null ? "Not found - install poppler (pdftotext) or browse to pdftotext.exe." : "Using: " + p;
        }

        void ReadSettings()
        {
            settings.InvoiceFolder = sInvoice.Text.Trim(); settings.OutputFolder = sOutput.Text.Trim();
            settings.PdfToTextPath = sPdf.Text.Trim(); settings.TenantId = sTenant.Text.Trim().Length == 0 ? "organizations" : sTenant.Text.Trim();
            settings.BillingAccountName = sAccount.Text.Trim(); settings.AzureClientId = sAzureClient.Text.Trim(); settings.GraphClientId = sGraphClient.Text.Trim();
            settings.IncludeGuests = chkGuests.Checked;
            ShowPdfFound();
        }

        void OpenFolder(string path)
        {
            try { Directory.CreateDirectory(path); Process.Start("explorer.exe", "\"" + path + "\""); }
            catch (Exception ex) { Log("Could not open folder: " + ex.Message); }
        }

        // ============================================================
        // Test hooks (used by --selftest / --screenshot, no network)
        // ============================================================
        public void TestScanSync()
        {
            ReadSettings();
            Task t = ScanFolder();
            while (!t.IsCompleted) { Application.DoEvents(); Thread.Sleep(20); }
            if (t.IsFaulted) throw t.Exception.InnerException;
        }

        public void TestFakeCorrelate()
        {
            skus = new List<TenantSku>();
            string[] parts = new string[] { "PROJECTPROFESSIONAL", "VISIOCLIENT", "Microsoft_Teams_Audio_Conferencing_select_dial_out", "SPB", "Forms_Pro_USL", "MCOMEETADV" };
            foreach (string pn in parts) { TenantSku s = new TenantSku(); s.PartNumber = pn; s.SkuId = Guid.NewGuid().ToString(); s.Consumed = 3; skus.Add(s); }
            users = new List<TenantUser>();
            string[] names = new string[] { "Amy Goulet", "Braydon Stewart", "Carrie Twidale", "DeLea Mapstone" };
            foreach (string n in names)
            {
                TenantUser u = new TenantUser(); u.Id = Guid.NewGuid().ToString(); u.DisplayName = n; u.UserType = "Member";
                foreach (TenantSku s in skus) u.Skus.Add(s.SkuId);
                users.Add(u);
            }
            List<LicenseResult> work = new List<LicenseResult>();
            foreach (ListViewItem it in lvLocal.Items)
            {
                if (!it.Checked) continue;
                InvoiceInfo inv = (InvoiceInfo)it.Tag;
                foreach (ProductEntry p in inv.Products)
                {
                    LicenseResult r = new LicenseResult(); r.Invoice = inv; r.Product = p; work.Add(r);
                }
            }
            foreach (LicenseResult r in work)
            {
                TenantSku sku = LicenseEngine.FindSku(r.Product, skus);
                r.Done = true;
                if (sku == null) { r.QtyCheck = "SKU NOT FOUND"; r.Text = r.Product.Display + " (no SKU)"; continue; }
                r.SkuPart = sku.PartNumber;
                List<string> nm = LicenseEngine.CurrentUsers(sku.SkuId, users);
                r.ListedCount = nm.Count; r.Coverage = "CURRENT ONLY";
                r.Text = LicenseEngine.BuildText(r.Product.Display, nm, r.Invoice.PeriodLabel);
                r.Notes = "License history does not cover this billing period, so this list shows who holds the license TODAY.";
                r.QtyCheck = (r.Invoice.Products.Count == 1 && r.Invoice.Qty.HasValue && r.Invoice.Qty.Value != nm.Count) ? "MISMATCH (" + r.Invoice.Qty.Value + " billed)" : "Match";
            }
            results = work; packages = null;
            FillResults();
        }

        public void TestBuildPackages() { BuildPackages(); }
        public string TestSaveAllFiles()
        {
            StringBuilder sb = new StringBuilder();
            // Test runs must never write into the real output folder.
            settings.OutputFolder = Path.Combine(Path.GetTempPath(), "BillingToolSelfTest");
            if (packages != null)
                foreach (BillPackage p in packages) { string[] f = SavePackage(p); sb.AppendLine(f[0] + "  (" + new FileInfo(f[0]).Length + " bytes)"); sb.AppendLine(f[1] + "  (" + new FileInfo(f[1]).Length + " bytes)"); }
            return sb.ToString();
        }
        public void TestSelectTab(int i) { tabs.SelectedIndex = i; }
        public string TestPackageSummary()
        {
            StringBuilder sb = new StringBuilder();
            if (packages != null)
                foreach (BillPackage p in packages)
                    sb.AppendLine(p.InvoiceNumber + " | " + p.PdfName + " | bill " + p.BillDate + " | due " + p.DueDate + " | " + p.Amount
                        + " | period " + p.Invoice.PeriodLabel + " | qty " + (p.Invoice.Qty.HasValue ? p.Invoice.Qty.Value.ToString() : "?"));
            return sb.ToString();
        }
    }
}
