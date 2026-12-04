[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'DESKTOP-CO7URUL\amitk') {
    throw 'Run under the normal Windows account to protect the SMTP password.'
}

$directory = Join-Path ([Environment]::GetFolderPath('LocalApplicationData')) 'HRMS-AnevraLocalQa'
$profile = Join-Path $directory 'welcome-smtp.credential.xml'
if (-not (Test-Path -LiteralPath $directory -PathType Container) -or
    ((Get-Item -LiteralPath $directory -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
    throw 'The local protected profile directory is unavailable.'
}
if (Test-Path -LiteralPath $profile) { throw 'An SMTP password is already enrolled for this Windows account.' }

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
$sender = 'amit@anevratechnologies.com'
$form = [Windows.Forms.Form]::new()
$form.Text = 'Anevra SMTP credential'
$form.StartPosition = 'CenterScreen'
$form.FormBorderStyle = 'FixedDialog'
$form.ClientSize = [Drawing.Size]::new(465, 150)
$form.MaximizeBox = $false
$form.MinimizeBox = $false
$form.TopMost = $true
$label = [Windows.Forms.Label]::new()
$label.Location = [Drawing.Point]::new(16, 15)
$label.Size = [Drawing.Size]::new(430, 41)
$label.Text = "Enter the SMTP mailbox password for $sender."
$field = [Windows.Forms.TextBox]::new()
$field.Location = [Drawing.Point]::new(16, 59)
$field.Width = 426
$field.UseSystemPasswordChar = $true
$field.AccessibleName = 'SMTP mailbox password'
$save = [Windows.Forms.Button]::new()
$save.Text = 'Save securely'
$save.Location = [Drawing.Point]::new(237, 102)
$save.Size = [Drawing.Size]::new(112, 29)
$save.Enabled = $false
$save.DialogResult = [Windows.Forms.DialogResult]::OK
$field.Add_TextChanged({ $save.Enabled = $field.TextLength -gt 0 })
$cancel = [Windows.Forms.Button]::new()
$cancel.Text = 'Cancel'
$cancel.Location = [Drawing.Point]::new(358, 102)
$cancel.Size = [Drawing.Size]::new(84, 29)
$cancel.DialogResult = [Windows.Forms.DialogResult]::Cancel
$form.AcceptButton = $save
$form.CancelButton = $cancel
$form.Controls.AddRange([Windows.Forms.Control[]]@($label, $field, $save, $cancel))
$form.Add_Shown({ [void]$field.Focus() })
$secure = $null
$temporary = $profile + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
try {
    if ($form.ShowDialog() -ne [Windows.Forms.DialogResult]::OK) { return }
    $secure = ConvertTo-SecureString -String $field.Text -AsPlainText -Force
    $field.Clear()
    [PSCredential]::new($sender, $secure) | Export-Clixml -LiteralPath $temporary -NoClobber
    [IO.File]::Move($temporary, $profile)
} finally {
    $field.Clear()
    $form.Dispose()
    if ($secure) { $secure.Dispose() }
    if ([IO.File]::Exists($temporary)) { [IO.File]::Delete($temporary) }
}
