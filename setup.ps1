# Run from a personal Windows terminal. Only the elevated copy prompts for the keys.
param([string]$CallerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value)
$ErrorActionPreference = 'Stop'
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
if (-not ([Security.Principal.WindowsPrincipal]::new($identity)).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $arguments = '-NoProfile -NoExit -File "{0}" -CallerSid {1}' -f $PSCommandPath, $identity.User.Value
    Start-Process -FilePath "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe" -Verb RunAs -ArgumentList $arguments
    return
}

$sid = [Security.Principal.SecurityIdentifier]::new($CallerSid).Value
$name = 'MorningCli'
$install = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) $name
$private = Join-Path $install 'private'
$exe = Join-Path $install 'morning.exe'
$serviceCommand = '"{0}" --service {1}' -f $exe, $sid
$existing = Get-CimInstance Win32_Service -Filter "Name='$name'"
if ($existing -and ($existing.PathName -ne $serviceCommand -or $existing.StartName -ne "NT SERVICE\$name")) {
    throw "Existing service belongs to a different installation or user."
}

foreach ($directory in @($install, $private)) {
    $folder = New-Item -ItemType Directory -Force -Path $directory
    if ($folder.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw "Unexpected link at $directory" }
}
$compiler = "$env:SystemRoot\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$candidate = Join-Path $install 'candidate.exe'
& $compiler /nologo /target:exe /r:System.Net.Http.dll /r:System.ServiceProcess.dll /r:System.Web.Extensions.dll /r:System.Security.dll "/out:$candidate" "$PSScriptRoot\Morning.cs"
if ($LASTEXITCODE) { throw 'Compilation failed.' }

if (-not $existing) {
    New-Service -Name $name -BinaryPathName $serviceCommand -StartupType Manual | Out-Null
    & "$env:SystemRoot\System32\sc.exe" config $name obj= "NT SERVICE\$name"
    if ($LASTEXITCODE) {
        & "$env:SystemRoot\System32\sc.exe" delete $name
        throw 'Could not assign the dedicated service account.'
    }
}

# Remove inherited user access before the first credential is entered.
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetAccessRuleProtection($true, $false)
$admins = [Security.Principal.SecurityIdentifier]::new('S-1-5-32-544')
$acl.SetOwner($admins)
$serviceSid = [Security.Principal.NTAccount]::new("NT SERVICE\$name").Translate([Security.Principal.SecurityIdentifier])
foreach ($principal in @($admins, [Security.Principal.SecurityIdentifier]::new('S-1-5-18'), $serviceSid)) {
    $rights = if ($principal -eq $serviceSid) { 'ReadAndExecute' } else { 'FullControl' }
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new(
        $principal, $rights, 'ContainerInherit,ObjectInherit', 'None', 'Allow'))
}
Set-Acl -LiteralPath $private -AclObject $acl
& $candidate --configure
if ($LASTEXITCODE) { throw 'Credential check failed. Run setup again to retry.' }

Stop-Service -Name $name
Move-Item -LiteralPath $candidate -Destination $exe -Force
Set-Service -Name $name -StartupType Automatic
Start-Service -Name $name
if ($sid -eq $identity.User.Value) {
    & $exe status
    if ($LASTEXITCODE) { throw 'Service started but authentication failed.' }
}
Write-Host "Ready. Run: & '$exe' status"
