<#
Puts a release together from finished builds. Run it from the root of the repository:
  cargo build --release -p archi-mcp     (with RUSTFLAGS="-C target-feature=+crt-static": no Visual C++ libraries are needed then)
  bash revit/build.sh all
  powershell -File setup\pack.ps1 -Out <empty folder>
#>
param(
    [Parameter(Mandatory)][string]$Out,
    [string]$Bin = '',
    [string]$Addin = ''
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path $PSScriptRoot
if (-not $Bin) { $Bin = Join-Path $repo 'target\release' }
if (-not $Addin) { $Addin = Join-Path $repo 'revit\bin' }
if ((Test-Path -LiteralPath $Out) -and @(Get-ChildItem -LiteralPath $Out -Force).Count) { throw "the folder $Out is not empty" }
New-Item -ItemType Directory -Force $Out, "$Out\revit\roslyn", "$Out\docs" | Out-Null

Copy-Item "$Bin\archi.exe", "$PSScriptRoot\install.ps1", "$repo\LICENSE", "$repo\README.md", "$repo\CHANGELOG.md" $Out
# Only our two libraries and the compiler: the libraries of Revit are Autodesk's and are never taken along.
Copy-Item "$Addin\Archi.Revit.dll", "$Addin\Archi.Revit.Engine.dll" "$Out\revit"
Copy-Item "$Addin\roslyn\Microsoft.CodeAnalysis.dll", "$Addin\roslyn\Microsoft.CodeAnalysis.CSharp.dll" "$Out\revit\roslyn"
Copy-Item "$repo\docs\*.md", "$repo\docs\archi.gif" "$Out\docs"
python -I -X utf8 "$PSScriptRoot\licenses.py" "$repo\Cargo.lock" "$Out\licenses"
if ($LASTEXITCODE -ne 0) { throw 'the licenses were not collected' }
# Rust writes the paths of the libraries into the program, and with them the name of whoever built it.
$text = [Text.Encoding]::GetEncoding(28591).GetString([IO.File]::ReadAllBytes("$Out\archi.exe"))
if ($text.Contains($env:USERPROFILE)) { Write-Warning "archi.exe names $env:USERPROFILE. Before giving it to others build it with --remap-path-prefix=$env:USERPROFILE\.cargo=cargo in RUSTFLAGS" }
"The release is ready: $Out"
