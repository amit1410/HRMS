[CmdletBinding()]
param()

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$expectedOperator = 'AMIT\amit'
$changeId = 'WEB1-TLS-20261113-01'
$backup = "C:\ProgramData\MySQL\MySQL Server 8.0\HRMS-TLS-Backup-$changeId"
$data = 'C:\ProgramData\MySQL\MySQL Server 8.0\Data'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = [Security.Principal.WindowsPrincipal]::new($identity)
if (-not $principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw 'An elevated Administrator PowerShell session is required.'
}
if (-not $identity.Name.Equals($expectedOperator, [StringComparison]::OrdinalIgnoreCase)) {
    throw "Unexpected operator identity. Expected $expectedOperator."
}

$backupFull = [IO.Path]::GetFullPath($backup).TrimEnd('\')
$dataFull = [IO.Path]::GetFullPath($data).TrimEnd('\')
if (-not (Test-Path -LiteralPath ([IO.Path]::GetDirectoryName($backupFull)) -PathType Container)) {
    throw 'The approved MySQL parent directory is unavailable.'
}
if (Test-Path -LiteralPath $backupFull) {
    throw 'Refusing to overwrite an existing backup directory.'
}
if ($backupFull.Equals($dataFull, [StringComparison]::OrdinalIgnoreCase) -or
    $backupFull.StartsWith($dataFull + '\', [StringComparison]::OrdinalIgnoreCase) -or
    $dataFull.StartsWith($backupFull + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'The approved backup directory must be separate from the live MySQL data directory.'
}

New-Item -ItemType Directory -Path $backupFull -Force:$false | Out-Null
try {
    $acl = Get-Acl -LiteralPath $backupFull
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($existingRule in @($acl.Access)) {
        [void]$acl.RemoveAccessRule($existingRule)
    }

    $fullControl = [Security.AccessControl.FileSystemRights]::FullControl
    $none = [Security.AccessControl.InheritanceFlags]::None
    $noPropagation = [Security.AccessControl.PropagationFlags]::None
    foreach ($principalName in @($identity.Name, 'NT AUTHORITY\SYSTEM', 'BUILTIN\Administrators')) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new(
            $principalName,
            $fullControl,
            $none,
            $noPropagation,
            [Security.AccessControl.AccessControlType]::Allow)
        [void]$acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $backupFull -AclObject $acl

    $verified = Get-Acl -LiteralPath $backupFull
    if (-not $verified.AreAccessRulesProtected) { throw 'Backup directory ACL inheritance remains enabled.' }
    $rules = @($verified.GetAccessRules($true, $true, [Security.Principal.SecurityIdentifier]))
    $allowed = @(
        $identity.User.Value,
        'S-1-5-18',
        'S-1-5-32-544'
    )
    foreach ($rule in $rules) {
        if ($rule.IsInherited -or
            $rule.AccessControlType -ne [Security.AccessControl.AccessControlType]::Allow -or
            $rule.IdentityReference.Value -notin $allowed -or
            $rule.FileSystemRights -ne $fullControl) {
            throw 'Backup directory ACL contains an unexpected or inherited rule.'
        }
    }
    if (@($rules | Select-Object -ExpandProperty IdentityReference | ForEach-Object Value -Unique).Count -ne $allowed.Count) {
        throw 'Backup directory ACL does not contain exactly the approved principals.'
    }

    [pscustomobject]@{
        Result = 'DIRECTORY_CREATED_AND_ACL_VERIFIED'
        ChangeReference = $changeId
        Path = $backupFull
        LiveDataPath = $dataFull
        InheritanceProtected = $verified.AreAccessRulesProtected
        ApprovedPrincipalCount = $allowed.Count
        SourceFilesAccessed = $false
        PrivateKeysAccessed = $false
    }
}
catch {
    throw
}
