[CmdletBinding()]
param()
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot
. (Join-Path $PSScriptRoot 'RecoveryInputPolicy.ps1')
$out=Join-Path ([IO.Path]::GetTempPath()) ('RecoveryInputPolicy-'+[Guid]::NewGuid().ToString('N'))
[IO.Directory]::CreateDirectory($out)|Out-Null
$source=[IO.File]::ReadAllText((Join-Path $root 'fast\tools\RecoveryPasswordDialog.xaml.cs'))
$match=[regex]::Match($source,'#if !FAST_RECOVERY_INPUT_TEST\s+InputHook.RequireManualInput\(this\);\s+#endif')
if(!$match.Success){throw 'RECOVERY_INPUT_COMPILE_BRANCH_MISSING'}
$probe='class InputHook { public static int Calls; public static void RequireManualInput(object value){Calls++;} } class Probe { public void Run(){'+[Environment]::NewLine+$match.Value+[Environment]::NewLine+'} static int Main(string[] args){new Probe().Run();return InputHook.Calls==int.Parse(args[0])?0:1;} }'
[IO.File]::WriteAllText((Join-Path $out 'Probe.cs'),$probe)
$csc=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$wpf=Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\WPF'
$checks=@()
foreach($mode in @('manual','test')){
    $exe=Join-Path $out ($mode+'.exe')
    $arguments=@('/nologo','/target:exe',('/out:'+$exe),('/r:'+(Join-Path $wpf 'PresentationFramework.dll')),('/r:'+(Join-Path $wpf 'WindowsBase.dll')),(Join-Path $out 'Probe.cs'),(Join-Path $root 'fast\Properties\AssemblyInfo.cs'))
    if($mode -eq 'test'){$arguments+='/define:FAST_RECOVERY_INPUT_TEST'}
    & $csc @arguments
    if($LASTEXITCODE -ne 0){throw 'PROBE_BUILD_FAILED'}
    $expected=if($mode -eq 'manual'){'1'}else{'0'}
    & $exe $expected
    if($LASTEXITCODE -ne 0){throw 'COMPILE_BRANCH_FAILED'}
    $checks+=($mode+': actual source directive branch passed')
    Assert-FastRecoveryInputPolicy $exe -TestPackage:($mode -eq 'test')
    $checks+=($mode+': expected artifact policy accepted')
    $rejected=$false
    try { Assert-FastRecoveryInputPolicy $exe -TestPackage:($mode -ne 'test') } catch { $rejected=$true }
    if(!$rejected){throw 'WRONG_PACKAGE_POLICY_ACCEPTED'}
    $checks+=($mode+': wrong artifact policy rejected')
}
$checks | ConvertTo-Json | Set-Content (Join-Path $out 'checks.json') -Encoding UTF8
Write-Output ("PASS {0}; evidence={1}; no product/UI/Core execution" -f $checks.Count,$out)
