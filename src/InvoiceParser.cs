using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;

namespace BillingTool
{
    public static class InvoiceParser
    {
        static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        const string Num = @"[\d,]+\.\d{2}";

        // ------------------------------------------------------------
        // pdftotext
        // ------------------------------------------------------------
        public static string FindPdfToText(string configured)
        {
            if (!string.IsNullOrEmpty(configured) && File.Exists(configured)) return configured;
            string path = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in path.Split(new char[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try
                {
                    string c = Path.Combine(dir.Trim().Trim('"'), "pdftotext.exe");
                    if (File.Exists(c)) return c;
                }
                catch { }
            }
            string[] common = new string[] {
                @"C:\Program Files\Git\ucrt64\bin\pdftotext.exe",
                @"C:\Program Files\Git\mingw64\bin\pdftotext.exe",
                @"C:\msys64\ucrt64\bin\pdftotext.exe",
                @"C:\poppler\Library\bin\pdftotext.exe"
            };
            foreach (string c in common) { if (File.Exists(c)) return c; }
            return null;
        }

        public static string ExtractText(string pdftotext, string pdfPath)
        {
            string tmp = Path.GetTempFileName();
            try
            {
                ProcessStartInfo psi = new ProcessStartInfo();
                psi.FileName = pdftotext;
                psi.Arguments = "-layout -enc UTF-8 \"" + pdfPath + "\" \"" + tmp + "\"";
                psi.UseShellExecute = false;
                psi.CreateNoWindow = true;
                psi.RedirectStandardError = true;
                psi.WorkingDirectory = Path.GetDirectoryName(pdftotext);
                using (Process p = Process.Start(psi))
                {
                    string err = p.StandardError.ReadToEnd();
                    p.WaitForExit();
                    if (p.ExitCode != 0) throw new Exception("pdftotext failed for " + Path.GetFileName(pdfPath) + ": " + err.Trim());
                }
                return File.ReadAllText(tmp, Encoding.UTF8);
            }
            finally { try { File.Delete(tmp); } catch { } }
        }

        // ------------------------------------------------------------
        // Parse one invoice PDF
        // ------------------------------------------------------------
        public static InvoiceInfo Parse(string pdftotext, string pdfPath, List<ProductEntry> map)
        {
            InvoiceInfo inv = new InvoiceInfo();
            inv.PdfPath = pdfPath;
            inv.FileName = Path.GetFileName(pdfPath);
            try
            {
                string raw = ExtractText(pdftotext, pdfPath);
                inv.Flat = Regex.Replace(raw ?? "", @"\s+", " ");
                string flat = inv.Flat;

                DateTime? start = null, end = null;

                // 1. Service period "yyyy-MM-dd - yyyy-MM-dd" (E-number invoices).
                //    The order header also carries a "Billing Period" range (the PREVIOUS term), and where it lands in
                //    the extracted text depends on the pdftotext version. So take the first range that appears after
                //    the charges table heading ("Service period" / "Formula for charges") instead.
                int anchor = flat.IndexOf("Service period", StringComparison.Ordinal);
                if (anchor < 0) anchor = flat.IndexOf("Formula for charges", StringComparison.OrdinalIgnoreCase);
                if (anchor >= 0)
                {
                    Match am = Regex.Match(flat.Substring(anchor), @"(\d{4}-\d{2}-\d{2})\s*-\s*(\d{4}-\d{2}-\d{2})");
                    if (am.Success)
                    {
                        start = DateTime.ParseExact(am.Groups[1].Value, "yyyy-MM-dd", Inv);
                        end = DateTime.ParseExact(am.Groups[2].Value, "yyyy-MM-dd", Inv);
                    }
                }
                if (!start.HasValue)
                {
                    foreach (Match m in Regex.Matches(flat, @"(\d{4}-\d{2}-\d{2})\s*-\s*(\d{4}-\d{2}-\d{2})"))
                    {
                        int look = Math.Max(0, m.Index - 25);
                        string before = flat.Substring(look, m.Index - look);
                        if (Regex.IsMatch(before, @"Billing\s+Period:?\s*$")) continue;
                        start = DateTime.ParseExact(m.Groups[1].Value, "yyyy-MM-dd", Inv);
                        end = DateTime.ParseExact(m.Groups[2].Value, "yyyy-MM-dd", Inv);
                        break;
                    }
                }
                if (!start.HasValue)
                {
                    Match m = Regex.Match(flat, @"(\d{4}-\d{2}-\d{2})\s*-\s*(\d{4}-\d{2}-\d{2})");
                    if (m.Success)
                    {
                        start = DateTime.ParseExact(m.Groups[1].Value, "yyyy-MM-dd", Inv);
                        end = DateTime.ParseExact(m.Groups[2].Value, "yyyy-MM-dd", Inv);
                    }
                }
                // 2. Charge rows "dd/MM/yyyy-dd/MM/yyyy" (G-number invoices)
                if (!start.HasValue)
                {
                    Match m = Regex.Match(flat, @"(\d{2}/\d{2}/\d{4})-(\d{2}/\d{2}/\d{4})");
                    if (m.Success)
                    {
                        start = DateTime.ParseExact(m.Groups[1].Value, "dd/MM/yyyy", Inv);
                        end = DateTime.ParseExact(m.Groups[2].Value, "dd/MM/yyyy", Inv);
                    }
                }
                // 3. "billing period dd/MM/yyyy - dd/MM/yyyy" sentence (usage invoices)
                if (!start.HasValue)
                {
                    Match m = Regex.Match(flat, @"(?i)billing\s+period\s+(\d{2}/\d{2}/\d{4})\s*-\s*(\d{2}/\d{2}/\d{4})");
                    if (m.Success)
                    {
                        start = DateTime.ParseExact(m.Groups[1].Value, "dd/MM/yyyy", Inv);
                        end = DateTime.ParseExact(m.Groups[2].Value, "dd/MM/yyyy", Inv);
                    }
                }
                inv.PeriodStart = start;
                inv.PeriodEnd = end;
                if (start.HasValue && end.HasValue)
                {
                    int days = (end.Value - start.Value).Days + 1;
                    inv.Term = days >= 300 ? "Annual" : "Monthly";
                }

                // Invoice numbers
                Match n = Regex.Match(flat, @"\bG\d{9}\b");
                if (n.Success) inv.InvoiceNumber = n.Value;
                else
                {
                    n = Regex.Match(flat, @"Invoice\s+Number:?\s*(E[0-9A-Z]{9})");
                    if (n.Success) inv.InvoiceNumber = n.Groups[1].Value;
                }
                n = Regex.Match(flat, @"CA-TI\d+");
                if (n.Success) inv.TaxInvoiceNumber = n.Value;

                // Invoice (bill) date and due date
                inv.InvoiceDate = FindDate(flat, @"Invoice\s+Date:?\s*");
                inv.DueDate = FindDate(flat, @"Due\s+Date:?\s*");

                // Amount and currency, e.g. "3,196.80 CAD" in the page header
                n = Regex.Match(flat, "(" + Num + @")\s*(CAD|USD|EUR|GBP|AUD)\b");
                if (n.Success)
                {
                    inv.Amount = decimal.Parse(n.Groups[1].Value.Replace(",", ""), Inv);
                    inv.Currency = n.Groups[2].Value;
                }
                else
                {
                    n = Regex.Match(flat, "Grand\\s+Total\\s+(" + Num + ")");
                    if (n.Success) inv.Amount = decimal.Parse(n.Groups[1].Value.Replace(",", ""), Inv);
                }

                // Billed quantity (best effort)
                int? qty = null;
                n = Regex.Match(flat, @"(?i)Total\s+subscription\s+qty:?\s*(\d+)");
                if (n.Success) qty = int.Parse(n.Groups[1].Value);
                if (!qty.HasValue)
                {
                    n = Regex.Match(flat, @"\d{2}/\d{2}/\d{4}-\d{2}/\d{2}/\d{4}\s+" + Num + @"\s+(\d+)\s+" + Num);
                    if (n.Success) qty = int.Parse(n.Groups[1].Value);
                }
                if (!qty.HasValue)
                {
                    n = Regex.Match(flat, @"charges\s+(\d+)\s+" + Num + @"\s+\d+\s+" + Num);
                    if (n.Success) qty = int.Parse(n.Groups[1].Value);
                }
                if (!qty.HasValue)
                {
                    n = Regex.Match(flat, @"\d{4}-\d{2}-\d{2}\s*-\s*\d{4}-\d{2}-\d{2}\*?\s+\d+\s+(\d+)\s+" + Num + @"\s+" + Num);
                    if (n.Success) qty = int.Parse(n.Groups[1].Value);
                }
                inv.Qty = qty;

                // Which products are on this invoice
                foreach (ProductEntry e in map)
                {
                    try { if (Regex.IsMatch(flat, e.InvoicePattern)) inv.Products.Add(e); }
                    catch (ArgumentException) { }
                }
            }
            catch (Exception ex) { inv.Error = ex.Message; }
            return inv;
        }

        static DateTime? FindDate(string flat, string label)
        {
            Match m = Regex.Match(flat, label + @"(\d{4}-\d{2}-\d{2})");
            if (m.Success) return DateTime.ParseExact(m.Groups[1].Value, "yyyy-MM-dd", Inv);
            m = Regex.Match(flat, label + @"(\d{2}/\d{2}/\d{4})");
            if (m.Success) return DateTime.ParseExact(m.Groups[1].Value, "dd/MM/yyyy", Inv);
            return null;
        }
    }
}
