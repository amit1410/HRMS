$ErrorActionPreference = 'Stop'
$toolsPath = if ($PSScriptRoot) { Split-Path $PSScriptRoot -Parent } else { Join-Path (Get-Location) 'tools' }
$scriptPath = Join-Path $toolsPath 'RecoveryCredentialHandoff.ps1'
$temp = Join-Path ([IO.Path]::GetTempPath()) ('handoff-test-' + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $temp | Out-Null
try {
    $cert = New-SelfSignedCertificate -DnsName ('handoff-' + [guid]::NewGuid().ToString('N')) -CertStoreLocation Cert:\CurrentUser\My -KeyAlgorithm RSA -KeyLength 2048 -KeyUsage KeyEncipherment -TextExtension @('2.5.29.37={text}1.3.6.1.4.1.311.80.1')
    $thumb = $cert.Thumbprint
    $input = Join-Path $temp 'synthetic.xml'
    $encrypted = Join-Path $temp 'transfer.cms'
    $output = Join-Path $temp 'received.xml'
    ConvertTo-SecureString 'synthetic-test-only-value' -AsPlainText -Force | Export-Clixml -LiteralPath $input
    $identity = [Security.Principal.WindowsIdentity]::GetCurrent().Name
    & $scriptPath -Mode Protect -InputPath $input -OutputPath $encrypted -RecipientThumbprint $thumb -RecipientIdentity $identity -ApproveRealCredential
    if (-not (Test-Path $encrypted)) { throw 'Encrypted transfer was not created.' }
    & $scriptPath -Mode Import -InputPath $encrypted -OutputPath $output -RecipientThumbprint $thumb -RecipientIdentity $identity
    $received = Import-Clixml $output
    $ptr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($received)
    try { $actual = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($ptr); if ($actual -ne 'synthetic-test-only-value') { throw 'Synthetic credential mismatch.' } }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($ptr); $received.Dispose(); $actual = $null }
    'PASS: synthetic CMS credential round trip'
}
finally {
    if ($cert) { Remove-Item "Cert:\CurrentUser\My\$($cert.Thumbprint)" -Force -ErrorAction SilentlyContinue }
    Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
}
