# Builds MicrosoftBillingTool.exe with the C# compiler that ships with Windows (.NET Framework 4).
# No SDK or downloads needed.
#   powershell -ExecutionPolicy Bypass -File .\build.ps1                 (local build, version 0.0.0)
#   powershell -ExecutionPolicy Bypass -File .\build.ps1 -Version 1.2.3  (stamps the exe with that version)
param([string]$Version = '0.0.0')
$ErrorActionPreference = 'Stop'
if ($Version -notmatch '^\d+\.\d+\.\d+$') { throw "Version must look like 1.2.3 (got '$Version')." }

$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) { throw "csc.exe not found at $csc" }

# Generated assembly info so the exe carries its version (shown in the window title and file properties).
$obj = Join-Path $here 'obj'
New-Item -ItemType Directory -Force -Path $obj | Out-Null
$asmInfo = Join-Path $obj 'AssemblyInfo.cs'
@"
using System.Reflection;
[assembly: AssemblyTitle("Microsoft Billing to ApprovalMax Package Tool")]
[assembly: AssemblyProduct("Microsoft Billing to ApprovalMax Package Tool")]
[assembly: AssemblyVersion("$Version.0")]
[assembly: AssemblyFileVersion("$Version.0")]
[assembly: AssemblyInformationalVersion("$Version")]
"@ | Set-Content -LiteralPath $asmInfo -Encoding UTF8

$out = Join-Path $here 'MicrosoftBillingTool.exe'
$sources = @(Get-ChildItem -LiteralPath (Join-Path $here 'src') -Filter '*.cs' | ForEach-Object { $_.FullName })
$sources += $asmInfo
& $csc /nologo /target:winexe /optimize+ /platform:anycpu "/out:$out" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:System.Net.Http.dll `
    $sources
if ($LASTEXITCODE -ne 0) { throw "Build failed." }
Write-Host "Built: $out (version $Version)" -ForegroundColor Green
