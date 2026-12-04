[CmdletBinding()]
param(
    [Parameter(Mandatory)][ValidateSet('Protect','Import')][string]$Mode,
    [Parameter(Mandatory)][string]$InputPath,
    [Parameter(Mandatory)][string]$OutputPath,
    [Parameter(Mandatory)][string]$RecipientThumbprint,
    [Parameter(Mandatory)][string]$RecipientIdentity,
    [switch]$ApproveRealCredential
)

$ErrorActionPreference = 'Stop'

function Get-RecipientCertificate([string]$Thumbprint, [bool]$RequirePrivateKey) {
    $normalized = $Thumbprint -replace '\s', ''
    $cert = Get-ChildItem Cert:\CurrentUser\My | Where-Object Thumbprint -eq $normalized | Select-Object -First 1
    if (-not $cert -or ($RequirePrivateKey -and -not $cert.HasPrivateKey)) { throw 'Required recipient certificate was not found in CurrentUser\My.' }
    return $cert
}

function Set-TransferAcl([string]$Path, [string[]]$Identities) {
    $acl = [Security.AccessControl.FileSecurity]::new()
    $acl.SetAccessRuleProtection($true, $false)
    foreach ($identity in $Identities) {
        $rule = [Security.AccessControl.FileSystemAccessRule]::new($identity, 'FullControl', 'Allow')
        $acl.AddAccessRule($rule)
    }
    Set-Acl -LiteralPath $Path -AclObject $acl
}

if ($Mode -eq 'Protect') {
    $owner = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    if (-not $ApproveRealCredential) { throw 'Explicit owner approval is required. Re-run with -ApproveRealCredential after reviewing the transfer.' }
    $cert = Get-RecipientCertificate $RecipientThumbprint $false
    $secure = Import-Clixml -LiteralPath $InputPath
    if ($secure -isnot [securestring]) { throw 'Input must be a DPAPI-exported SecureString.' }
    $ptr = [IntPtr]::Zero
    try {
        $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
        $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr)
        $cms = Protect-CmsMessage -To $cert -Content $plain
        Set-Content -LiteralPath $OutputPath -Value $cms -Encoding utf8
        $cms = $null
        Set-TransferAcl $OutputPath @($owner, $RecipientIdentity)
    }
    finally {
        if ($ptr -ne [IntPtr]::Zero) { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr) }
        $secure.Dispose()
        $plain = $null
    }
}
else {
    $cert = Get-RecipientCertificate $RecipientThumbprint $true
    $cipher = Get-Content -LiteralPath $InputPath -Raw
    $plain = Unprotect-CmsMessage -Content $cipher
    try {
        $secure = ConvertTo-SecureString $plain -AsPlainText -Force
        Export-Clixml -InputObject $secure -LiteralPath $OutputPath
        Set-TransferAcl $OutputPath @([Security.Principal.WindowsIdentity]::GetCurrent().Name)
    }
    finally { $plain = $null; if ($secure) { $secure.Dispose() } }
}
