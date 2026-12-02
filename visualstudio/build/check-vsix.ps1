# Checks the Visual Studio VSIX that `dotnet build -c Release` produced, then copies it to -Out.
# Used by CI and by the Release workflow, so both hold the package to the same standard:
#   - the manifest version is LocalPilot's (package.json, or $env:VERSION when set);
#   - the bundled CLI and every runtime file it loads are inside (a VSIX without them installs, then never starts);
#   - the licence, the CLI's own licence and notices, the Marketplace overview and the icon are inside.
#
#   pwsh visualstudio/build/check-vsix.ps1 -Out localpilot-visualstudio.vsix
param(
  [Parameter(Mandatory = $true)][string]$Out,
  [string]$BinDir = 'visualstudio/src/LocalPilot.VisualStudio/bin/Release'
)
$ErrorActionPreference = 'Stop'

$vsix = Get-ChildItem $BinDir -Recurse -Filter *.vsix | Sort-Object LastWriteTime -Descending | Select-Object -First 1
if (-not $vsix) { throw "No .vsix under $BinDir" }
$want = if ($env:VERSION) { $env:VERSION } else { (Get-Content package.json -Raw | ConvertFrom-Json).version }

Add-Type -AssemblyName System.IO.Compression.FileSystem
$zip = [System.IO.Compression.ZipFile]::OpenRead($vsix.FullName)
try {
  $names = @($zip.Entries | ForEach-Object { $_.FullName.Replace('\', '/') })
  $entry = $zip.Entries | Where-Object FullName -eq 'extension.vsixmanifest'
  if (-not $entry) { throw 'extension.vsixmanifest is missing from the VSIX' }
  $reader = New-Object System.IO.StreamReader($entry.Open())
  try { $xml = [xml]$reader.ReadToEnd() } finally { $reader.Dispose() }
} finally { $zip.Dispose() }

# Visual Studio versions have four parts: 1.12.0 is built as 1.12.0 or 1.12.0.0, never 1.12.01.
$version = $xml.PackageManifest.Metadata.Identity.Version
if ($version -ne $want -and $version -ne "$want.0") { throw "VSIX carries $version, expected $want" }

$required = @(
  'extension.vsixmanifest',
  'LocalPilot.VisualStudio.dll',
  'LocalPilot.Acp.dll',
  'LICENSE.txt',
  'overview.md',
  'Images/logo.png',
  'cli/LICENSE',
  'cli/dist/cli.js',
  'cli/dist/continuityWorker.js',
  'cli/dist/THIRD_PARTY_NOTICES.txt',
  'cli/dist/sqljs/sql-wasm.wasm',
  'cli/dist/pdf/extract-child.js',
  'cli/dist/pdfjs/pdf.mjs',
  'cli/skills/'
)
$missing = @($required | Where-Object { $f = $_; -not ($names | Where-Object { $_.StartsWith($f) }) })
if ($missing.Count) { throw "Missing from the VSIX: $($missing -join ', ')" }
# Source maps and test output have no place in the package.
$stray = @($names | Where-Object { $_ -match '\.map$|(^|/)(TestResults|obj)/' })
if ($stray.Count) { throw "Unexpected files in the VSIX: $($stray | Select-Object -First 10)" }

Copy-Item $vsix.FullName $Out -Force
"VSIX $version, $([math]::Round($vsix.Length / 1MB, 1)) MB, $($names.Count) files -> $Out"
