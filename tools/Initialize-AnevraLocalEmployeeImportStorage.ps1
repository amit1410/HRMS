[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
if ([Security.Principal.WindowsIdentity]::GetCurrent().Name -ine 'DESKTOP-CO7URUL\amitk') {
    throw 'Run under the normal Windows account to protect the workbook key profile for that account.'
}

. (Join-Path $PSScriptRoot 'LocalEmployeeImportStorage.ps1')
$local = [Environment]::GetFolderPath('LocalApplicationData')
$directory = Join-Path $local 'HRMS-AnevraLocalQa'
$profile = Join-Path $directory 'employee-import-storage.profile.xml'
if (-not (Test-Path -LiteralPath $profile) -and
    @(Get-ChildItem Env: | Where-Object { $_.Name -like 'EmployeeImportStorage__*' -and $_.Value }).Count) {
    throw 'An external storage configuration is already present. Keep its artifact location and original keys.'
}
Initialize-LocalEmployeeImportStorageProfile $profile
'LOCAL_EMPLOYEE_IMPORT_STORAGE_PROFILE_READY'
