#Requires -Version 7.0
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Authorize native engineering hosts only. Hosted Windows and protected release policy remain separate.
if ([OperatingSystem]::IsWindows()) { return }
if (![OperatingSystem]::IsLinux() -or [Runtime.InteropServices.RuntimeInformation]::OSArchitecture -ne 'X64' -or
    [Runtime.InteropServices.RuntimeInformation]::ProcessArchitecture -ne 'X64') {
    throw 'Unsupported engineering platform.'
}
$distribution = Get-Content -LiteralPath /etc/os-release
if ($distribution -cnotcontains 'ID=ubuntu' -or
    !($distribution -cmatch '^VERSION_ID="(26\.04|24\.04)"$') -or !(Test-Path /usr/bin/setsid -PathType Leaf)) {
    throw 'Expected native Ubuntu 26.04 or 24.04 x64 with setsid.'
}
