# Builds installer\out\VNC-Setup-<version>.exe. Needs the .NET 8 SDK and Inno Setup 6.7 or later.
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot
$stage = Join-Path $PSScriptRoot 'stage'

$iscc = @("$env:LOCALAPPDATA\Programs", ${env:ProgramFiles(x86)}, $env:ProgramFiles) |
    ForEach-Object { Join-Path $_ 'Inno Setup 6\ISCC.exe' } | Where-Object { Test-Path $_ } | Select-Object -First 1
if (-not $iscc) { throw 'Inno Setup 6 was not found. Get it from https://jrsoftware.org/isdl.php' }

$version = ([xml](Get-Content (Join-Path $root 'Directory.Build.props'))).Project.PropertyGroup.Version

# The .NET runtime goes inside, so the installed program needs nothing else.
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
dotnet publish (Join-Path $root 'src\Vnc.App') -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:DebugType=none -o $stage --nologo -v quiet
if ($LASTEXITCODE) { throw 'Publishing failed.' }

# The wizard's corner picture is the program icon: the largest image in the .ico, stored as PNG.
$ico = [IO.File]::ReadAllBytes((Join-Path $root 'src\Vnc.App\app.ico'))
$entry = 0..([BitConverter]::ToUInt16($ico, 4) - 1) | ForEach-Object { 6 + 16 * $_ } |
    Sort-Object { [BitConverter]::ToUInt32($ico, $_ + 8) } | Select-Object -Last 1
$png = New-Object byte[] ([BitConverter]::ToUInt32($ico, $entry + 8))
[Array]::Copy($ico, [BitConverter]::ToUInt32($ico, $entry + 12), $png, 0, $png.Length)
if ($png[1] -ne 0x50) { throw 'The largest icon image is not a PNG.' }
[IO.File]::WriteAllBytes((Join-Path $PSScriptRoot 'stage-icon.png'), $png)

& $iscc /Qp "/DVersion=$version" (Join-Path $PSScriptRoot 'vncsuite.iss')
if ($LASTEXITCODE) { throw 'Compiling the installer failed.' }
Get-Item (Join-Path $PSScriptRoot "out\VNC-Setup-$version.exe") | Select-Object FullName, Length
