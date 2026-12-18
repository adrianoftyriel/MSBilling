# Microsoft Billing to ApprovalMax Package Tool

A Windows desktop tool that turns Microsoft invoice PDFs into a bill package for ApprovalMax: the invoice PDF
named the way you file it, the license text (who held each license during the billing period), the bill date and
the amount. It prepares everything for you to drag or paste into ApprovalMax yourself; nothing is sent to ApprovalMax.

Run `MicrosoftBillingTool.exe`. Work left to right through the tabs and check each step.

1. **Pull invoices** - signs in to Microsoft (device code), lists and downloads invoice PDFs (read only), then reads every
   PDF in the invoice folder and shows invoice number, bill date, due date, amount, service period and products.
2. **Match licenses** - signs in to Microsoft 365 (device code, read only), finds who held each license during each
   invoice period, and checks the count against the quantity billed. The license text is editable.
3. **Bill package** - one package per invoice: PDF named like `Project Plan 3 271.40.pdf`, a matching `.txt` with the
   license text, bill date, due date, amount, invoice number. Drag the PDF/TXT boxes into the browser, or use Copy.

Files created beside the exe: `settings.json` (folders, tenant), `productmap.json` (how invoice wording maps to
license SKUs; edit it to add a product) and `billingtool.log`. Sign-in tokens are never saved.

## Requirements

- Windows 10/11 with .NET Framework 4.x (built in).
- `pdftotext.exe` from [poppler](https://poppler.freedesktop.org/) (for example `winget install oschwartz10612.Poppler`).
- A Microsoft account with a billing role (to download invoices) and permission to read licenses and the Entra audit log.

## Build

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1 -Version 1.0.0
```

Uses the C# compiler built into Windows; there is nothing to install.

## Automatic builds and releases

GitHub Actions (`.github/workflows/build-and-release.yml`) builds on every push and pull request and keeps the zip as a
workflow artifact. To publish a release, either:

- push a tag: `git tag v1.0.0 && git push origin v1.0.0`, or
- run the workflow from the Actions tab and enter a version such as `1.0.0`.

The release contains `MicrosoftBillingTool-<version>.zip` (the exe and this README) with generated release notes.
