using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace BillingTool
{
    public class TenantSku { public string SkuId; public string PartNumber; public int Consumed; }

    public class TenantUser
    {
        public string Id, DisplayName, Upn, UserType;
        public HashSet<string> Skus = new HashSet<string>();
        public string Name { get { return string.IsNullOrEmpty(DisplayName) ? Upn : DisplayName; } }
    }

    public class AuditRow
    {
        public DateTime When;
        public string UserId, Upn;
        public List<string> OldSkus, NewSkus;
    }

    public class AuditLoad
    {
        public List<AuditRow> Rows = new List<AuditRow>();
        public int Raw;
        public int Unparsed;
    }

    // ------------------------------------------------------------------
    // Microsoft Graph (read only): licenses, users and the Entra audit log
    // ------------------------------------------------------------------
    public class GraphClient
    {
        readonly AuthorizedHttp http;
        const string GuidPattern = "[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}";
        const string AuditBase = "https://graph.microsoft.com/v1.0/auditLogs/directoryAudits";
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        readonly Dictionary<string, KeyValuePair<string, string>> userCache = new Dictionary<string, KeyValuePair<string, string>>();

        public GraphClient(string token) { http = new AuthorizedHttp(token); }

        async Task<List<object>> Pages(string uri)
        {
            List<object> all = new List<object>();
            string next = uri;
            while (!string.IsNullOrEmpty(next))
            {
                object j = await http.GetJson(next);
                all.AddRange(Json.List(Json.Get(j, "value")));
                next = Json.Str(j, "@odata.nextLink");
            }
            return all;
        }

        public async Task<List<TenantSku>> GetSkus()
        {
            List<TenantSku> l = new List<TenantSku>();
            foreach (object r in await Pages("https://graph.microsoft.com/v1.0/subscribedSkus"))
            {
                TenantSku s = new TenantSku();
                s.SkuId = Json.Str(r, "skuId").ToLowerInvariant();
                s.PartNumber = Json.Str(r, "skuPartNumber");
                int c; int.TryParse(Json.Str(r, "consumedUnits"), out c);
                s.Consumed = c;
                l.Add(s);
            }
            return l;
        }

        public async Task<List<TenantUser>> GetUsers(bool includeGuests)
        {
            List<TenantUser> l = new List<TenantUser>();
            string uri = "https://graph.microsoft.com/v1.0/users?$select=id,displayName,userPrincipalName,userType,accountEnabled,assignedLicenses&$top=999";
            foreach (object r in await Pages(uri))
            {
                TenantUser u = new TenantUser();
                u.Id = Json.Str(r, "id").ToLowerInvariant();
                u.DisplayName = Json.Str(r, "displayName");
                u.Upn = Json.Str(r, "userPrincipalName");
                u.UserType = Json.Str(r, "userType");
                foreach (object lic in Json.List(Json.Get(r, "assignedLicenses")))
                {
                    string id = Json.Str(lic, "skuId").ToLowerInvariant();
                    if (id.Length > 0) u.Skus.Add(id);
                }
                if (u.Skus.Count == 0) continue;
                if (!includeGuests && u.UserType != "Member") continue;
                l.Add(u);
            }
            return l;
        }

        static DateTime ToUtc(string s)
        {
            return DateTimeOffset.Parse(s, Inv, DateTimeStyles.AssumeUniversal).UtcDateTime;
        }

        public async Task<AuditLoad> GetAudit(DateTime fromUtc)
        {
            string filter = "activityDisplayName eq 'Change user license' and activityDateTime ge " + fromUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv);
            string uri = AuditBase + "?$filter=" + Uri.EscapeDataString(filter) + "&$top=999";
            List<object> raw = await Pages(uri);
            AuditLoad res = new AuditLoad();
            res.Raw = raw.Count;
            Regex skuRegex = new Regex("SkuId\\W{1,4}(" + GuidPattern + ")");
            foreach (object ev in raw)
            {
                try
                {
                    object target = null;
                    foreach (object t in Json.List(Json.Get(ev, "targetResources")))
                        if (Json.Str(t, "type") == "User") { target = t; break; }
                    if (target == null) { res.Unparsed++; continue; }
                    object prop = null;
                    foreach (object p in Json.List(Json.Get(target, "modifiedProperties")))
                        if (Json.Str(p, "displayName") == "AssignedLicense") { prop = p; break; }
                    if (prop == null) { res.Unparsed++; continue; }
                    AuditRow row = new AuditRow();
                    row.When = ToUtc(Json.Str(ev, "activityDateTime"));
                    row.UserId = Json.Str(target, "id").ToLowerInvariant();
                    row.Upn = Json.Str(target, "userPrincipalName");
                    row.OldSkus = new List<string>();
                    row.NewSkus = new List<string>();
                    foreach (Match m in skuRegex.Matches(Json.Str(prop, "oldValue"))) row.OldSkus.Add(m.Groups[1].Value.ToLowerInvariant());
                    foreach (Match m in skuRegex.Matches(Json.Str(prop, "newValue"))) row.NewSkus.Add(m.Groups[1].Value.ToLowerInvariant());
                    res.Rows.Add(row);
                }
                catch { res.Unparsed++; }
            }
            return res;
        }

        // True when the audit log holds anything at or before the period start,
        // i.e. the history reaches back far enough to trust.
        public async Task<bool> HasAuditBefore(DateTime periodStartUtc)
        {
            try
            {
                string filter = "activityDateTime le " + periodStartUtc.ToString("yyyy-MM-ddTHH:mm:ssZ", Inv);
                string uri = AuditBase + "?$filter=" + Uri.EscapeDataString(filter) + "&$top=1";
                object j = await http.GetJson(uri);
                return Json.List(Json.Get(j, "value")).Count > 0;
            }
            catch { return false; }
        }

        public async Task<KeyValuePair<string, string>> ResolveUser(string userId, string upn)
        {
            string key = userId.ToLowerInvariant();
            if (userCache.ContainsKey(key)) return userCache[key];
            string name = upn ?? "";
            string type = "Member";
            try
            {
                object u = await http.GetJson("https://graph.microsoft.com/v1.0/users/" + userId + "?$select=id,displayName,userPrincipalName,userType");
                string dn = Json.Str(u, "displayName");
                string up = Json.Str(u, "userPrincipalName");
                if (dn.Length > 0) name = dn; else if (up.Length > 0) name = up;
                string ut = Json.Str(u, "userType");
                if (ut.Length > 0) type = ut;
            }
            catch { if (string.IsNullOrEmpty(name)) name = userId; }
            KeyValuePair<string, string> r = new KeyValuePair<string, string>(name, type);
            userCache[key] = r;
            return r;
        }
    }

    // ------------------------------------------------------------------
    // Correlation: which users held each license during each billing period
    // ------------------------------------------------------------------
    public static class LicenseEngine
    {
        public static TenantSku FindSku(ProductEntry entry, List<TenantSku> skus)
        {
            foreach (string pattern in entry.SkuPatterns)
            {
                foreach (TenantSku s in skus)
                {
                    try { if (Regex.IsMatch(s.PartNumber, pattern)) return s; } catch (ArgumentException) { }
                }
            }
            return null;
        }

        public static async Task<List<string>> UsersDuringPeriod(
            string skuId, DateTime periodStart, DateTime periodEnd,
            List<TenantUser> currentUsers, List<AuditRow> audit, GraphClient graph, bool includeGuests)
        {
            string sku = skuId.ToLowerInvariant();
            Dictionary<string, TenantUser> current = new Dictionary<string, TenantUser>();
            foreach (TenantUser u in currentUsers) { if (u.Skus.Contains(sku)) current[u.Id] = u; }

            Dictionary<string, List<AuditEvent>> byUser = new Dictionary<string, List<AuditEvent>>();
            Dictionary<string, string> upnByUser = new Dictionary<string, string>();
            foreach (AuditRow r in audit)
            {
                bool was = r.OldSkus.Contains(sku);
                bool now = r.NewSkus.Contains(sku);
                if (was == now) continue;
                if (!byUser.ContainsKey(r.UserId)) byUser[r.UserId] = new List<AuditEvent>();
                AuditEvent e = new AuditEvent(); e.When = r.When; e.Before = was; e.After = now;
                byUser[r.UserId].Add(e);
                upnByUser[r.UserId] = r.Upn;
            }

            HashSet<string> candidates = new HashSet<string>();
            foreach (string k in current.Keys) candidates.Add(k);
            foreach (string k in byUser.Keys) candidates.Add(k);

            List<string> names = new List<string>();
            foreach (string k in candidates)
            {
                bool holdsNow = current.ContainsKey(k);
                List<AuditEvent> events = byUser.ContainsKey(k) ? new List<AuditEvent>(byUser[k]) : new List<AuditEvent>();
                events.Sort(delegate (AuditEvent a, AuditEvent b) { return a.When.CompareTo(b.When); });

                bool stateAtStart = holdsNow;
                foreach (AuditEvent e in events) { if (e.When >= periodStart) { stateAtStart = e.Before; break; } }
                bool had = stateAtStart;
                if (!had)
                {
                    foreach (AuditEvent e in events) { if (e.When >= periodStart && e.When <= periodEnd && e.After) { had = true; break; } }
                }
                if (!had) continue;

                string name;
                if (current.ContainsKey(k)) name = current[k].Name;
                else
                {
                    KeyValuePair<string, string> info = await graph.ResolveUser(k, upnByUser.ContainsKey(k) ? upnByUser[k] : "");
                    if (!includeGuests && info.Value == "Guest") continue;
                    name = info.Key;
                }
                names.Add(name);
            }
            names.Sort(StringComparer.CurrentCultureIgnoreCase);
            return names;
        }

        class AuditEvent { public DateTime When; public bool Before; public bool After; }

        public static List<string> CurrentUsers(string skuId, List<TenantUser> users)
        {
            string sku = skuId.ToLowerInvariant();
            List<string> names = new List<string>();
            foreach (TenantUser u in users) { if (u.Skus.Contains(sku)) names.Add(u.Name); }
            names.Sort(StringComparer.CurrentCultureIgnoreCase);
            return names;
        }

        // Same layout as the old Export-MicrosoftMonthlyBilling reports.
        public static string BuildText(string display, List<string> names, string periodLabel)
        {
            StringBuilder sb = new StringBuilder();
            sb.AppendLine(display + " Licenses for " + names.Count + (names.Count == 1 ? " user:" : " users:"));
            foreach (string n in names) sb.AppendLine(n);
            sb.AppendLine();
            sb.Append(periodLabel);
            return sb.ToString();
        }

        public static async Task Correlate(
            List<LicenseResult> work, List<TenantSku> skus, List<TenantUser> users, GraphClient graph,
            bool includeGuests, Action<string> log)
        {
            // Load license change history once, from the earliest licensed period.
            DateTime? earliest = null;
            foreach (LicenseResult r in work)
            {
                if (!r.Product.Licensed || !r.Invoice.PeriodStartUtc.HasValue) continue;
                if (!earliest.HasValue || r.Invoice.PeriodStartUtc.Value < earliest.Value) earliest = r.Invoice.PeriodStartUtc;
            }
            List<AuditRow> audit = new List<AuditRow>();
            bool auditLoaded = false;
            if (earliest.HasValue)
            {
                log("Loading license change history since " + earliest.Value.ToString("yyyy-MM-dd") + "...");
                try
                {
                    AuditLoad al = await graph.GetAudit(earliest.Value);
                    audit = al.Rows;
                    auditLoaded = true;
                    log("License change events found: " + al.Raw + " (usable: " + al.Rows.Count + ", unparsed: " + al.Unparsed + ")");
                }
                catch (Exception ex)
                {
                    log("WARNING: could not read the Entra audit log: " + ex.Message);
                    log("         (needs AuditLog.Read.All consent and a Reports Reader role or similar)");
                }
            }

            Dictionary<string, bool> coverage = new Dictionary<string, bool>();
            foreach (LicenseResult r in work)
            {
                InvoiceInfo inv = r.Invoice;
                r.Done = true;
                r.Notes = "";
                if (!r.Product.Licensed)
                {
                    r.Text = r.Product.Display + " charges are usage-based; there are no per-user licenses on this invoice." + Environment.NewLine + Environment.NewLine + inv.PeriodLabel;
                    r.QtyCheck = "n/a (usage)"; r.Coverage = "n/a";
                    continue;
                }
                TenantSku sku = FindSku(r.Product, skus);
                if (sku == null)
                {
                    r.Text = r.Product.Display + " was recognised on this invoice, but no matching license SKU was found in the tenant." + Environment.NewLine + Environment.NewLine + inv.PeriodLabel;
                    r.QtyCheck = "SKU NOT FOUND"; r.Coverage = "n/a";
                    r.Notes = "No tenant SKU matched. Edit this product's SkuPatterns in productmap.json using the SKU list in the log.";
                    continue;
                }
                r.SkuPart = sku.PartNumber;

                bool historyOk = false;
                if (inv.PeriodStartUtc.HasValue && auditLoaded)
                {
                    string key = inv.PeriodStartUtc.Value.ToString("yyyyMMdd");
                    if (!coverage.ContainsKey(key)) coverage[key] = await graph.HasAuditBefore(inv.PeriodStartUtc.Value);
                    historyOk = coverage[key];
                }

                List<string> names;
                if (historyOk)
                {
                    names = await UsersDuringPeriod(sku.SkuId, inv.PeriodStartUtc.Value, inv.PeriodEndUtc.Value, users, audit, graph, includeGuests);
                    r.Coverage = "Verified";
                }
                else
                {
                    names = CurrentUsers(sku.SkuId, users);
                    r.Coverage = "CURRENT ONLY";
                    r.Notes = "License history does not cover this billing period, so this list shows who holds the license TODAY.";
                }
                r.ListedCount = names.Count;
                r.Text = BuildText(r.Product.Display, names, inv.PeriodLabel);

                int productCount = inv.Products.Count;
                if (productCount == 1 && inv.Qty.HasValue)
                {
                    if (inv.Qty.Value == names.Count) r.QtyCheck = "Match";
                    else
                    {
                        r.QtyCheck = "MISMATCH (" + inv.Qty.Value + " billed)";
                        r.Notes = (r.Notes.Length > 0 ? r.Notes + " " : "") + "The invoice billed " + inv.Qty.Value + " license(s) but the list shows " + names.Count + " user(s).";
                    }
                }
                else r.QtyCheck = "Unknown";
                log("Matched: " + r.Product.Display + " (" + sku.PartNumber + "), listed " + names.Count + ", invoice qty " + (inv.Qty.HasValue ? inv.Qty.Value.ToString() : "?") + ", history " + r.Coverage);
            }
        }
    }
}
