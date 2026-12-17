$ErrorActionPreference='Stop'
Set-Location $PSScriptRoot
cargo build --release --locked
if ($LASTEXITCODE) {throw 'Rust build failed'}
$target = if ($env:CARGO_TARGET_DIR) {$env:CARGO_TARGET_DIR} else {'target'}
$fw="$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319"
& "$fw\csc.exe" /nologo /codepage:65001 /platform:x64 /target:winexe /out:../DataBridge-Desktop.exe /resource:Desktop.xaml,Desktop.xaml "/resource:$target\release\databridge.exe,engine" "/r:$fw\WPF\PresentationCore.dll" "/r:$fw\WPF\PresentationFramework.dll" "/r:$fw\WPF\WindowsBase.dll" /r:System.Xaml.dll /r:System.Data.dll /r:System.Windows.Forms.dll /r:System.Web.Extensions.dll /r:Microsoft.VisualBasic.dll /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll Desktop.cs Drivers.cs TemporarySql.cs
if ($LASTEXITCODE) {throw 'Desktop build failed'}
