# Builds the Rhino plugin, its Rhino package (.yak) and the Blender add-on into .\dist.
# Needs Rhino 9, Blender 4.2 or newer, the .NET 8 runtime and a C# 9 compiler (csc.exe from
# Visual Studio or its Build Tools, 2019 or newer). Pass a path if a program is not found.
param([string]$Csc, [string]$Blender, [string]$Rhino = "$env:ProgramFiles\Rhino 9\System")
$ErrorActionPreference = 'Stop'
$dist = Join-Path $PSScriptRoot 'dist'
if (-not $Csc) {
    $Csc = Get-ChildItem "$env:ProgramFiles\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\Roslyn\csc.exe",
        "${env:ProgramFiles(x86)}\Microsoft Visual Studio\*\*\MSBuild\Current\Bin\Roslyn\csc.exe" -ErrorAction SilentlyContinue |
        Sort-Object FullName | Select-Object -Last 1 -ExpandProperty FullName
}
if (-not $Blender) {
    $Blender = Get-ChildItem "$env:ProgramFiles\Blender Foundation\Blender *\blender.exe" -ErrorAction SilentlyContinue |
        Sort-Object { [version]($_.Directory.Name -replace '[^\d.]', '') } | Select-Object -Last 1 -ExpandProperty FullName
}
$net = Get-ChildItem "$env:ProgramFiles\dotnet\shared\Microsoft.NETCore.App" -Directory -Filter '8.*' -ErrorAction SilentlyContinue |
    Sort-Object { [version]$_.Name } | Select-Object -Last 1
$common = Join-Path $Rhino 'netcore\RhinoCommon.dll'
if (-not $Csc) { throw 'csc.exe was not found. Pass -Csc <path>.' }
if (-not $Blender) { throw 'Blender was not found. Pass -Blender <path to blender.exe>.' }
if (-not $net) { throw 'The .NET 8 runtime was not found.' }
if (-not (Test-Path $common)) { throw 'Rhino 9 was not found. Pass -Rhino <path to its System folder>.' }

New-Item -ItemType Directory -Force (Join-Path $dist 'package\net8.0') | Out-Null
$rhp = Join-Path $dist 'package\net8.0\Rhinder.rhp'
$lines = @('-nostdlib', '-target:library', '-optimize+', '-deterministic', '-warn:4')
$lines += Get-ChildItem $net.FullName -Filter *.dll | Where-Object {
    try { [Reflection.AssemblyName]::GetAssemblyName($_.FullName) | Out-Null; $true } catch { $false }
} | ForEach-Object { '-r:"' + $_.FullName + '"' }
$lines += '-r:"' + (Join-Path $Rhino 'Eto.dll') + '"', ('-r:"' + (Join-Path $Rhino 'netcore\System.Drawing.Common.dll') + '"')
foreach ($i in 'icon.ico', 'icon.png') { $lines += '-resource:"' + (Join-Path $PSScriptRoot "rhino\$i") + '",Rhinder.' + $i }
$lines += '-r:"' + $common + '"', '-out:"' + $rhp + '"', '"' + (Join-Path $PSScriptRoot 'rhino\Rhinder.cs') + '"'
$rsp = Join-Path $dist 'build.rsp'
[IO.File]::WriteAllLines($rsp, $lines)
& $Csc -noconfig -nologo "@$rsp"
if ($LASTEXITCODE -ne 0) { throw 'The Rhino plugin did not compile.' }
Remove-Item $rsp

Copy-Item (Join-Path $PSScriptRoot 'rhino\manifest.yml'), (Join-Path $PSScriptRoot 'images\icon.png'), (Join-Path $PSScriptRoot 'LICENSE') (Join-Path $dist 'package')
Push-Location (Join-Path $dist 'package')
try { & (Join-Path $Rhino 'Yak.exe') build --platform win; if ($LASTEXITCODE -ne 0) { throw 'The Rhino package did not build.' } }
finally { Pop-Location }
Move-Item (Join-Path $dist 'package\*.yak') $dist -Force

$src = Join-Path $PSScriptRoot 'blender\rhinder'
& $Blender --command extension build --source-dir $src --output-filepath (Join-Path $dist 'rhinder-blender-1.3.0.zip')
if ($LASTEXITCODE -ne 0) { throw 'The Blender add-on did not build.' }
Get-ChildItem $dist -File | Select-Object Name, Length