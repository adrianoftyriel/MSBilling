using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace BillingTool
{
    public class DeviceCodeInfo
    {
        public string UserCode;
        public string VerificationUri;
        public string Message;
    }

    // ------------------------------------------------------------------
    // Standard Microsoft device-code sign-in. Tokens are kept in memory only.
    // ------------------------------------------------------------------
    public static class DeviceCodeAuth
    {
        public static async Task<string> SignIn(string tenant, string clientId, string scope, Action<DeviceCodeInfo> onCode, CancellationToken ct)
        {
            string baseUrl = "https://login.microsoftonline.com/" + tenant + "/oauth2/v2.0";
            using (HttpClient http = new HttpClient())
            {
                Dictionary<string, string> f = new Dictionary<string, string>();
                f["client_id"] = clientId;
                f["scope"] = scope;
                HttpResponseMessage r = await http.PostAsync(baseUrl + "/devicecode", new FormUrlEncodedContent(f), ct);
                string text = await r.Content.ReadAsStringAsync();
                if (!r.IsSuccessStatusCode) throw new Exception("Could not start sign-in: " + OAuthError(text));
                object j = Json.Parse(text);
                DeviceCodeInfo info = new DeviceCodeInfo();
                info.UserCode = Json.Str(j, "user_code");
                info.VerificationUri = Json.Str(j, "verification_uri");
                info.Message = Json.Str(j, "message");
                string deviceCode = Json.Str(j, "device_code");
                int expires = 900, interval = 5;
                int.TryParse(Json.Str(j, "expires_in"), out expires);
                int.TryParse(Json.Str(j, "interval"), out interval);
                if (interval < 1) interval = 5;
                if (expires < 30) expires = 900;
                onCode(info);

                DateTime deadline = DateTime.UtcNow.AddSeconds(expires);
                while (DateTime.UtcNow < deadline)
                {
                    await Task.Delay(interval * 1000, ct);
                    Dictionary<string, string> t = new Dictionary<string, string>();
                    t["grant_type"] = "urn:ietf:params:oauth:grant-type:device_code";
                    t["client_id"] = clientId;
                    t["device_code"] = deviceCode;
                    HttpResponseMessage tr = await http.PostAsync(baseUrl + "/token", new FormUrlEncodedContent(t), ct);
                    string tt = await tr.Content.ReadAsStringAsync();
                    if (tr.IsSuccessStatusCode) return Json.Str(Json.Parse(tt), "access_token");
                    string err = Json.Str(Json.Parse(tt), "error");
                    if (err == "authorization_pending") continue;
                    if (err == "slow_down") { interval += 5; continue; }
                    throw new Exception("Sign-in failed: " + OAuthError(tt));
                }
                throw new Exception("Sign-in timed out. Start again.");
            }
        }

        static string OAuthError(string body)
        {
            try
            {
                object j = Json.Parse(body);
                string d = Json.Str(j, "error_description");
                string e = Json.Str(j, "error");
                if (d.Length > 0) { int nl = d.IndexOf('\r'); if (nl > 0) d = d.Substring(0, nl); return e + " - " + d; }
                return e;
            }
            catch { return body; }
        }
    }

    // ------------------------------------------------------------------
    // Shared HTTP helper with retry on throttling
    // ------------------------------------------------------------------
    public class AuthorizedHttp
    {
        public static readonly HttpClient Client = Create();
        static HttpClient Create()
        {
            ServicePointManager.SecurityProtocol = ServicePointManager.SecurityProtocol | (SecurityProtocolType)3072;
            HttpClient c = new HttpClient();
            c.Timeout = TimeSpan.FromMinutes(5);
            return c;
        }

        readonly string token;
        public AuthorizedHttp(string accessToken) { token = accessToken; }

        public async Task<HttpResponseMessage> Send(HttpMethod method, string url)
        {
            int attempt = 0;
            while (true)
            {
                attempt++;
                HttpRequestMessage req = new HttpRequestMessage(method, url);
                req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                if (method == HttpMethod.Post) req.Content = new StringContent("", System.Text.Encoding.UTF8, "application/json");
                HttpResponseMessage resp = await Client.SendAsync(req);
                int code = (int)resp.StatusCode;
                if ((code == 429 || code == 503 || code == 504) && attempt < 5)
                {
                    await Task.Delay(5000 * attempt);
                    continue;
                }
                return resp;
            }
        }

        public async Task<object> GetJson(string url)
        {
            HttpResponseMessage r = await Send(HttpMethod.Get, url);
            string text = await r.Content.ReadAsStringAsync();
            if (!r.IsSuccessStatusCode)
            {
                if ((int)r.StatusCode == 401) throw new Exception("Your sign-in has expired. Sign in again. (" + Trim(text) + ")");
                throw new Exception("HTTP " + (int)r.StatusCode + " from " + url + " : " + Trim(text));
            }
            return Json.Parse(text);
        }

        public static string Trim(string s)
        {
            if (s == null) return "";
            s = s.Trim();
            return s.Length > 400 ? s.Substring(0, 400) + "..." : s;
        }
    }

    // ------------------------------------------------------------------
    // Azure Billing REST API: list and download Microsoft invoices
    // ------------------------------------------------------------------
    public class OnlineInvoice
    {
        public string Account = "";
        public string AccountName = "";
        public string InvoiceName = "";
        public string InvoiceDate = "";
        public string ServicePeriod = "";
        public string Profile = "";
        public string DocKind = "Invoice";
        public string DocName = "";
        public string Amount = "";
        public string FileName = "";
        public string Status = "";
    }

    public class BillingClient
    {
        const string Host = "https://management.azure.com";
        const string Api = "2024-04-01";
        readonly AuthorizedHttp http;
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

        public BillingClient(string token) { http = new AuthorizedHttp(token); }

        async Task<List<object>> GetList(string pathOrUrl)
        {
            List<object> all = new List<object>();
            string next = pathOrUrl.StartsWith("http") ? pathOrUrl : Host + pathOrUrl;
            while (!string.IsNullOrEmpty(next))
            {
                object j = await http.GetJson(next);
                all.AddRange(Json.List(Json.Get(j, "value")));
                next = Json.Str(j, "nextLink");
            }
            return all;
        }

        public async Task<List<object>> GetAccounts()
        {
            return await GetList("/providers/Microsoft.Billing/billingAccounts?api-version=" + Api);
        }

        async Task<List<object>> ListByDates(string account, DateTime from, DateTime to)
        {
            Exception last = null;
            foreach (string fmt in new string[] { "yyyy-MM-dd", "MM-dd-yyyy" })
            {
                string path = "/providers/Microsoft.Billing/billingAccounts/" + account + "/invoices?api-version=" + Api
                    + "&periodStartDate=" + from.ToString(fmt, Inv) + "&periodEndDate=" + to.ToString(fmt, Inv);
                try { return await GetList(path); }
                catch (Exception ex) { last = ex; }
            }
            throw last;
        }

        async Task<List<object>> ListByProfile(string account, DateTime from, DateTime to)
        {
            List<object> all = new List<object>();
            List<object> profiles = await GetList("/providers/Microsoft.Billing/billingAccounts/" + account + "/billingProfiles?api-version=" + Api);
            foreach (object bp in profiles)
            {
                string name = Json.Str(bp, "name");
                foreach (string fmt in new string[] { "yyyy-MM-dd", "MM-dd-yyyy" })
                {
                    string path = "/providers/Microsoft.Billing/billingAccounts/" + account + "/billingProfiles/" + name + "/invoices?api-version=" + Api
                        + "&periodStartDate=" + from.ToString(fmt, Inv) + "&periodEndDate=" + to.ToString(fmt, Inv);
                    try { all.AddRange(await GetList(path)); break; } catch { }
                }
            }
            return all;
        }

        // Direct lookup by invoice number (E0601..., G0...), searching the account and each billing profile.
        async Task<List<object>> LookupNames(string account, string[] names, Action<string> log)
        {
            List<object> found = new List<object>();
            List<string> profiles = new List<string>();
            foreach (string n in names)
            {
                string name = n.Trim().ToUpperInvariant();
                if (name.Length == 0) continue;
                object inv = await TryGet(Host + "/providers/Microsoft.Billing/billingAccounts/" + account + "/invoices/" + name + "?api-version=" + Api);
                if (inv == null)
                {
                    if (profiles.Count == 0)
                        foreach (object bp in await GetList("/providers/Microsoft.Billing/billingAccounts/" + account + "/billingProfiles?api-version=" + Api)) profiles.Add(Json.Str(bp, "name"));
                    foreach (string bp in profiles)
                    {
                        inv = await TryGet(Host + "/providers/Microsoft.Billing/billingAccounts/" + account + "/billingProfiles/" + bp + "/invoices/" + name + "?api-version=" + Api);
                        if (inv != null) break;
                    }
                }
                if (inv != null) { found.Add(inv); log("  Found " + name); }
                else log("  " + name + " is not on this account.");
            }
            return found;
        }

        async Task<object> TryGet(string url)
        {
            try { return await http.GetJson(url); } catch { return null; }
        }

        public async Task<List<OnlineInvoice>> ListInvoices(DateTime from, DateTime to, string prefix, bool includeCredit, string accountFilter, string[] names, Action<string> log)
        {
            List<OnlineInvoice> result = new List<OnlineInvoice>();
            log("Finding billing accounts...");
            List<object> accounts = await GetAccounts();
            if (accounts.Count == 0) throw new Exception("No billing accounts are visible to this sign-in. A billing role on the billing account or billing profile is required.");
            foreach (object a in accounts)
            {
                string acctName = Json.Str(a, "name");
                string acctLabel = Json.Str(a, "properties", "displayName");
                string agreement = Json.Str(a, "properties", "agreementType");
                if (!string.IsNullOrEmpty(accountFilter) && acctName != accountFilter && acctLabel != accountFilter) continue;
                log("Account: " + acctLabel + " (" + agreement + ")");

                List<object> invoices = new List<object>();
                try
                {
                    if (names != null && names.Length > 0)
                    {
                        invoices = await LookupNames(acctName, names, log);
                    }
                    else
                    {
                        // Ask at account level AND per billing profile, then merge: either alone can miss invoices.
                        List<object> byAccount = new List<object>();
                        try { byAccount = await ListByDates(acctName, from, to); }
                        catch (Exception ex) { log("  Account-level list failed: " + Errors.Flatten(ex)); }
                        List<object> byProfile = new List<object>();
                        try { byProfile = await ListByProfile(acctName, from, to); }
                        catch (Exception ex) { log("  Profile-level list failed: " + Errors.Flatten(ex)); }
                        log("  Found " + byAccount.Count + " at account level, " + byProfile.Count + " via billing profiles.");
                        HashSet<string> seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        foreach (object o in byAccount) { if (seen.Add(Json.Str(o, "name"))) invoices.Add(o); }
                        foreach (object o in byProfile) { if (seen.Add(Json.Str(o, "name"))) invoices.Add(o); }
                    }
                }
                catch (Exception ex) { log("  Could not list invoices: " + Errors.Flatten(ex)); continue; }
                log("  Invoices: " + invoices.Count);
                foreach (object inv0 in invoices)
                    log("    " + Json.Str(inv0, "name") + "  dated " + ShortDate(Json.Str(inv0, "properties", "invoiceDate"))
                        + "  period " + ShortDate(Json.Str(inv0, "properties", "invoicePeriodStartDate")) + " to " + ShortDate(Json.Str(inv0, "properties", "invoicePeriodEndDate"))
                        + "  status " + Json.Str(inv0, "properties", "status"));

                foreach (object inv in invoices)
                {
                    string name = Json.Str(inv, "name");
                    if (!string.IsNullOrEmpty(prefix) && !name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                    string invDate = ShortDate(Json.Str(inv, "properties", "invoiceDate"));
                    string ps = ShortDate(Json.Str(inv, "properties", "invoicePeriodStartDate"));
                    string pe = ShortDate(Json.Str(inv, "properties", "invoicePeriodEndDate"));
                    string profile = Json.Str(inv, "properties", "billingProfileDisplayName");
                    string amount = Json.Str(inv, "properties", "totalAmount", "value");
                    string cur = Json.Str(inv, "properties", "totalAmount", "currency");
                    if (amount.Length > 0) amount = amount + " " + cur;

                    List<object> docs = Json.List(Json.Get(inv, "properties", "documents"));
                    List<Dictionary<string, object>> targets = new List<Dictionary<string, object>>();
                    foreach (object d in docs)
                    {
                        string kind = Json.Str(d, "kind");
                        if (kind == "Invoice" || (includeCredit && kind == "CreditNote")) targets.Add(Json.Obj(d));
                    }
                    if (targets.Count == 0)
                    {
                        Dictionary<string, object> dflt = new Dictionary<string, object>();
                        dflt["kind"] = "Invoice";
                        targets.Add(dflt);
                    }
                    foreach (Dictionary<string, object> d in targets)
                    {
                        OnlineInvoice o = new OnlineInvoice();
                        o.Account = acctLabel; o.AccountName = acctName; o.InvoiceName = name; o.InvoiceDate = invDate;
                        o.ServicePeriod = (ps.Length > 0 && pe.Length > 0) ? ps + " to " + pe : "";
                        o.Profile = profile; o.Amount = amount;
                        o.DocKind = Json.Str(d, "kind");
                        o.DocName = d.ContainsKey("name") ? Json.Str(d, "name") : "";
                        int sameKind = 0;
                        foreach (Dictionary<string, object> t in targets) { if (Json.Str(t, "kind") == o.DocKind) sameKind++; }
                        string fb = name + "_" + o.DocKind;
                        if (sameKind > 1 && o.DocName.Length > 0) fb += "_" + o.DocName;
                        o.FileName = Paths.SafeFileName(fb) + ".pdf";
                        result.Add(o);
                    }
                }
            }
            return result;
        }

        static string ShortDate(string iso)
        {
            if (string.IsNullOrEmpty(iso)) return "";
            DateTimeOffset d;
            if (DateTimeOffset.TryParse(iso, Inv, DateTimeStyles.AssumeUniversal, out d)) return d.UtcDateTime.ToString("yyyy-MM-dd", Inv);
            return iso;
        }

        public async Task Download(OnlineInvoice inv, string outFile)
        {
            string path = Host + "/providers/Microsoft.Billing/billingAccounts/" + inv.AccountName + "/invoices/" + inv.InvoiceName + "/download?api-version=" + Api;
            if (!string.IsNullOrEmpty(inv.DocName)) path += "&documentName=" + inv.DocName;
            HttpResponseMessage resp = await http.Send(HttpMethod.Post, path);
            int tries = 0;
            while ((int)resp.StatusCode == 202 && tries < 30)
            {
                string loc = null;
                IEnumerable<string> vals;
                if (resp.Headers.TryGetValues("Location", out vals)) { foreach (string v in vals) { loc = v; break; } }
                if (loc == null) throw new Exception("Download was accepted but no Location header was returned.");
                int wait = 5;
                if (resp.Headers.RetryAfter != null && resp.Headers.RetryAfter.Delta.HasValue) wait = (int)resp.Headers.RetryAfter.Delta.Value.TotalSeconds;
                if (wait < 1) wait = 5;
                await Task.Delay(wait * 1000);
                resp = await http.Send(HttpMethod.Get, loc);
                tries++;
            }
            string body = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode) throw new Exception("Download failed. HTTP " + (int)resp.StatusCode + ": " + AuthorizedHttp.Trim(body));
            string url = Json.Str(Json.Parse(body), "url");
            if (url.Length == 0) throw new Exception("No download URL was returned.");
            // The returned URL is pre-signed: fetch it without the bearer token.
            byte[] bytes = await AuthorizedHttp.Client.GetByteArrayAsync(url);
            if (bytes.Length < 100) throw new Exception("Downloaded file is empty.");
            File.WriteAllBytes(outFile, bytes);
        }
    }
}
