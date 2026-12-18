using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Web.Script.Serialization;

namespace BillingTool
{
    // ------------------------------------------------------------------
    // Product map: how an invoice line is recognised and tied to a tenant SKU.
    // Saved next to the exe as productmap.json so it can be edited without rebuilding.
    // ------------------------------------------------------------------
    public class ProductEntry
    {
        public string Display { get; set; }          // name written inside the license text
        public string FileName { get; set; }         // name used for the finished .pdf / .txt
        public string InvoicePattern { get; set; }   // regex found in the invoice text
        public string[] SkuPatterns { get; set; }    // regexes tried in order against SkuPartNumber
        public bool Licensed { get; set; }           // false for usage based products such as Azure

        public ProductEntry() { SkuPatterns = new string[0]; Licensed = true; }
        public ProductEntry(string display, string fileName, string invoicePattern, string[] skuPatterns, bool licensed)
        {
            Display = display; FileName = fileName; InvoicePattern = invoicePattern; SkuPatterns = skuPatterns; Licensed = licensed;
        }

        public static List<ProductEntry> Defaults()
        {
            List<ProductEntry> l = new List<ProductEntry>();
            l.Add(new ProductEntry("CoPilot For MS365", "CoPilot", @"Microsoft\s+365\s+Copilot|Copilot\s+for\s+Microsoft\s+365", new string[] { "COPILOT_FOR_BUSINESS", "^MICROSOFT_365_COPILOT", "COPILOT" }, true));
            l.Add(new ProductEntry("Power BI Premium Per User", "Power BI Premium Per User", @"Power\s+BI\s+Premium\s+Per\s+User", new string[] { "PBI_PREMIUM_PER_USER", "POWER_?BI.*PREMIUM.*USER" }, true));
            l.Add(new ProductEntry("Microsoft 365 Audio Conferencing", "Audio Conferencing", @"Audio\s+Conferencing", new string[] { "Audio_Conferencing_select_dial_out", "MCOMEETADV", "AUDIO_?CONF" }, true));
            l.Add(new ProductEntry("Microsoft Entra ID P2", "Entra ID P2", @"Entra\s+ID\s+P2", new string[] { "AAD_PREMIUM_P2", "ENTRA.*P2" }, true));
            l.Add(new ProductEntry("Microsoft Entra ID P1", "Entra ID P1", @"Entra\s+ID\s+P1|Azure\s+Active\s+Directory\s+Premium\s+P1", new string[] { "AAD_PREMIUM$", "ENTRA.*P1" }, true));
            l.Add(new ProductEntry("Microsoft 365 Business Premium", "Business Premium", @"Microsoft\s+365\s+Business\s+Premium", new string[] { "^SPB$" }, true));
            l.Add(new ProductEntry("Microsoft 365 Business Basic", "Business Basic", @"Microsoft\s+365\s+Business\s+Basic", new string[] { "O365_BUSINESS_ESSENTIALS", "SMB_BUSINESS_ESSENTIALS" }, true));
            l.Add(new ProductEntry("Office 365 E1", "Office 365 E1", @"Office\s+365\s+E1", new string[] { "^STANDARDPACK", "OFFICE365_E1|O365_E1" }, true));
            l.Add(new ProductEntry("Planner and Project Plan 3", "Project Plan 3", @"Project\s+Plan\s+3", new string[] { "PROJECTPROFESSIONAL", "PROJECT_?PLAN_?3" }, true));
            l.Add(new ProductEntry("Visio Plan 2", "Visio Plan 2", @"Visio\s+Plan\s+2", new string[] { "VISIOCLIENT", "VISIO.*PLAN.?2" }, true));
            l.Add(new ProductEntry("Dynamics 365 Customer Voice", "Customer Voice", @"Customer\s+Voice", new string[] { "Forms_Pro_USL", "FORMS_PRO" }, true));
            l.Add(new ProductEntry("Microsoft Azure", "Azure", @"Usage\s+Charges\s*-\s*Microsoft\s+Azure|Microsoft\s+Azure\s+Standard", new string[0], false));
            return l;
        }
    }

    public class AppSettings
    {
        public string InvoiceFolder { get; set; }
        public string OutputFolder { get; set; }
        public string PdfToTextPath { get; set; }
        public string TenantId { get; set; }
        public string BillingAccountName { get; set; }
        public bool IncludeGuests { get; set; }
        public string AzureClientId { get; set; }
        public string GraphClientId { get; set; }

        public AppSettings()
        {
            TenantId = "organizations";
            AzureClientId = "1950a258-227b-4e31-a9cf-717495945fc2";   // Microsoft Azure PowerShell (public client)
            GraphClientId = "14d82eec-204b-4c2f-b7e8-296a70dab67e";   // Microsoft Graph Command Line Tools (public client)
            PdfToTextPath = "";
            BillingAccountName = "";
        }
    }

    // ------------------------------------------------------------------
    // Parsed invoice
    // ------------------------------------------------------------------
    public class InvoiceInfo
    {
        public string PdfPath;
        public string FileName;
        public string Flat = "";
        public string InvoiceNumber = "Not detected";
        public string TaxInvoiceNumber = "Not detected";
        public DateTime? PeriodStart;
        public DateTime? PeriodEnd;
        public DateTime? InvoiceDate;
        public DateTime? DueDate;
        public decimal? Amount;
        public string Currency = "";
        public int? Qty;
        public string Term = "";
        public List<ProductEntry> Products = new List<ProductEntry>();
        public string Error;

        public string PeriodText
        {
            get
            {
                if (!PeriodStart.HasValue || !PeriodEnd.HasValue) return "Not detected";
                return PeriodStart.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture) + "-" + PeriodEnd.Value.ToString("dd/MM/yyyy", CultureInfo.InvariantCulture);
            }
        }
        public string PeriodLabel
        {
            get
            {
                if (!PeriodStart.HasValue || !PeriodEnd.HasValue) return "Billing period not detected";
                return PeriodText + ". " + Term;
            }
        }
        public DateTime? PeriodStartUtc
        {
            get { return PeriodStart.HasValue ? (DateTime?)DateTime.SpecifyKind(PeriodStart.Value.Date, DateTimeKind.Utc) : null; }
        }
        public DateTime? PeriodEndUtc
        {
            get { return PeriodEnd.HasValue ? (DateTime?)DateTime.SpecifyKind(PeriodEnd.Value.Date.AddDays(1).AddSeconds(-1), DateTimeKind.Utc) : null; }
        }
        public string ProductNames
        {
            get
            {
                List<string> n = new List<string>();
                foreach (ProductEntry p in Products) n.Add(p.Display);
                return string.Join("; ", n.ToArray());
            }
        }
    }

    // One row per invoice x product in step 2.
    public class LicenseResult
    {
        public InvoiceInfo Invoice;
        public ProductEntry Product;
        public string SkuPart = "";
        public int ListedCount;
        public string QtyCheck = "Not run";
        public string Coverage = "Not run";
        public string Text = "";
        public string Notes = "";
        public bool Include = true;
        public bool Done;
    }

    // One bill package per invoice in step 3.
    public class BillPackage
    {
        public InvoiceInfo Invoice;
        public List<LicenseResult> Results = new List<LicenseResult>();
        public string PdfName = "";
        public string TxtName = "";
        public string BillDate = "";
        public string DueDate = "";
        public string Amount = "";
        public string InvoiceNumber = "";
        public string Text = "";
    }

    // ------------------------------------------------------------------
    // Small JSON helpers (JavaScriptSerializer ships with .NET Framework)
    // ------------------------------------------------------------------
    public static class Json
    {
        static JavaScriptSerializer Ser()
        {
            JavaScriptSerializer s = new JavaScriptSerializer();
            s.MaxJsonLength = int.MaxValue;
            s.RecursionLimit = 200;
            return s;
        }
        public static object Parse(string text) { return Ser().DeserializeObject(text); }
        public static string Serialize(object o) { return Ser().Serialize(o); }
        public static T Deserialize<T>(string text) { return Ser().Deserialize<T>(text); }

        public static Dictionary<string, object> Obj(object o) { return o as Dictionary<string, object>; }

        public static List<object> List(object o)
        {
            List<object> r = new List<object>();
            if (o == null || o is string) return r;
            IEnumerable e = o as IEnumerable;
            if (e == null || o is IDictionary) return r;
            foreach (object i in e) r.Add(i);
            return r;
        }

        // Walks nested dictionaries: Get(d, "properties", "invoiceDate")
        public static object Get(object o, params string[] path)
        {
            object cur = o;
            foreach (string k in path)
            {
                Dictionary<string, object> d = cur as Dictionary<string, object>;
                if (d == null || !d.ContainsKey(k)) return null;
                cur = d[k];
            }
            return cur;
        }
        public static string Str(object o, params string[] path)
        {
            object v = Get(o, path);
            return v == null ? "" : Convert.ToString(v, CultureInfo.InvariantCulture);
        }
    }

    public static class Errors
    {
        // "An error occurred while sending the request" hides the real cause in the inner exceptions.
        public static string Flatten(Exception ex)
        {
            StringBuilder sb = new StringBuilder();
            string last = null;
            while (ex != null)
            {
                if (ex.Message != last) { if (sb.Length > 0) sb.Append(" -> "); sb.Append(ex.Message); last = ex.Message; }
                ex = ex.InnerException;
            }
            return sb.ToString();
        }
    }

    public static class Paths
    {
        public static string ExeDir()
        {
            return Path.GetDirectoryName(System.Reflection.Assembly.GetExecutingAssembly().Location);
        }
        public static string BaseDir()
        {
            // The exe lives in <work folder>\BillingTool; Invoice and Output sit beside that folder.
            string exe = ExeDir();
            DirectoryInfo parent = Directory.GetParent(exe);
            if (parent != null && !Directory.Exists(Path.Combine(exe, "Invoice")) && Directory.Exists(Path.Combine(parent.FullName, "Invoice")))
                return parent.FullName;
            return exe;
        }
        public static string SettingsFile() { return Path.Combine(ExeDir(), "settings.json"); }
        public static string ProductMapFile() { return Path.Combine(ExeDir(), "productmap.json"); }

        public static AppSettings LoadSettings()
        {
            AppSettings s = null;
            try { if (File.Exists(SettingsFile())) s = Json.Deserialize<AppSettings>(File.ReadAllText(SettingsFile(), Encoding.UTF8)); }
            catch { s = null; }
            if (s == null) s = new AppSettings();
            if (string.IsNullOrEmpty(s.InvoiceFolder)) s.InvoiceFolder = Path.Combine(BaseDir(), "Invoice");
            if (string.IsNullOrEmpty(s.OutputFolder)) s.OutputFolder = Path.Combine(BaseDir(), "Output");
            if (string.IsNullOrEmpty(s.TenantId)) s.TenantId = "organizations";
            if (string.IsNullOrEmpty(s.AzureClientId)) s.AzureClientId = new AppSettings().AzureClientId;
            if (string.IsNullOrEmpty(s.GraphClientId)) s.GraphClientId = new AppSettings().GraphClientId;
            return s;
        }
        public static void SaveSettings(AppSettings s)
        {
            try { File.WriteAllText(SettingsFile(), Json.Serialize(s), new UTF8Encoding(false)); } catch { }
        }

        public static List<ProductEntry> LoadProductMap()
        {
            try
            {
                if (File.Exists(ProductMapFile()))
                {
                    List<ProductEntry> l = Json.Deserialize<List<ProductEntry>>(File.ReadAllText(ProductMapFile(), Encoding.UTF8));
                    if (l != null && l.Count > 0) return l;
                }
            }
            catch { }
            List<ProductEntry> d = ProductEntry.Defaults();
            SaveProductMap(d);
            return d;
        }
        public static void SaveProductMap(List<ProductEntry> l)
        {
            try { File.WriteAllText(ProductMapFile(), Json.Serialize(l), new UTF8Encoding(false)); } catch { }
        }

        public static string SafeFileName(string s)
        {
            if (s == null) return "";
            char[] bad = Path.GetInvalidFileNameChars();
            StringBuilder b = new StringBuilder();
            foreach (char c in s) b.Append(Array.IndexOf(bad, c) >= 0 ? '-' : c);
            return b.ToString().Trim();
        }
    }
}
