param(
    [ValidateSet('Inspect', 'Create')][string]$Operation,
    [string]$File
)
$ErrorActionPreference = 'Stop'
$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent().User

if ($Operation -eq 'Create') {
    $acl = [System.Security.AccessControl.FileSecurity]::new()
    $acl.SetOwner($identity)
    $acl.SetAccessRuleProtection($true, $false)
    $acl.AddAccessRule([System.Security.AccessControl.FileSystemAccessRule]::new(
        $identity, 'FullControl', 'Allow'))
    $stream = [System.IO.FileStream]::new($File, 'CreateNew', 'FullControl', 'None', 4096, 'None', $acl)
    try { [Console]::OpenStandardInput().CopyTo($stream) }
    finally { $stream.Dispose() }
    exit
}

$acl = Get-Acl -LiteralPath $File
$descriptor = [System.Security.AccessControl.RawSecurityDescriptor]::new(
    $acl.GetSecurityDescriptorBinaryForm(), 0)
$trusted = @($identity.Value, 'S-1-5-18', 'S-1-5-32-544')
$readWrite = ([int][System.Security.AccessControl.FileSystemRights]::Read) -bor
    ([int][System.Security.AccessControl.FileSystemRights]::Write)
# Include generic read/write/all and the rights to take ownership or change the DACL.
$readWrite = $readWrite -bor 0xD00C0000
$inheritOnly = [int][System.Security.AccessControl.AceFlags]::InheritOnly
$untrusted = @(
    if ($null -eq $descriptor.DiscretionaryAcl) {
        'S-1-1-0'
    } else {
        foreach ($ace in $descriptor.DiscretionaryAcl) {
            if ($ace -is [System.Security.AccessControl.QualifiedAce] -and
                $ace.AceQualifier -eq 'AccessAllowed' -and
                (([int]$ace.AceFlags -band $inheritOnly) -eq 0) -and
                ($ace.AccessMask -band $readWrite) -and $ace.SecurityIdentifier.Value -notin $trusted) {
                $ace.SecurityIdentifier.Value
            }
        }
    }
)
[Console]::WriteLine((@{
    user = $identity.Value
    ownedByUser = $descriptor.Owner.Value -eq $identity.Value
    untrusted = @($untrusted | Select-Object -Unique)
} | ConvertTo-Json -Compress))
