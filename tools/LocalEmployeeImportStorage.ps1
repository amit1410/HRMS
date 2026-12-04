function Get-LocalEmployeeImportStorageRoot([string]$ProfilePath) {
    $directory = [IO.Path]::GetDirectoryName([IO.Path]::GetFullPath($ProfilePath))
    $root = Join-Path $directory 'employee-import-workbooks'
    foreach ($path in $directory, $ProfilePath, $root) {
        if ((Test-Path -LiteralPath $path) -and
            ((Get-Item -LiteralPath $path -Force).Attributes -band [IO.FileAttributes]::ReparsePoint)) {
            throw 'The local workbook storage profile or directory is a reparse point.'
        }
    }
    return $root
}

function Initialize-LocalEmployeeImportStorageProfile([string]$ProfilePath) {
    $root = Get-LocalEmployeeImportStorageRoot $ProfilePath
    if (Test-Path -LiteralPath $ProfilePath) {
        $settings = @{}
        try { Set-LocalEmployeeImportStorageSettings $ProfilePath $settings }
        finally { $settings.Clear() }
        return
    }
    if ((Test-Path -LiteralPath $root) -and @(Get-ChildItem -LiteralPath $root -Force).Count) {
        throw 'Existing workbook artifacts require their original protected key profile.'
    }

    $null = [IO.Directory]::CreateDirectory($root)
    $temporaryProfile = $ProfilePath + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    $random = [Security.Cryptography.RandomNumberGenerator]::Create()
    $bytes = New-Object byte[] 32
    $key = $null
    try {
        $random.GetBytes($bytes)
        $key = ConvertTo-SecureString ([Convert]::ToBase64String($bytes)) -AsPlainText -Force
        @{ ActiveKeyId = 'local-v1'; Keys = @{ 'local-v1' = $key } } |
            Export-Clixml -LiteralPath $temporaryProfile -NoClobber
        [IO.File]::Move($temporaryProfile, $ProfilePath)
    } finally {
        if ($key) { $key.Dispose() }
        [Array]::Clear($bytes, 0, $bytes.Length)
        $random.Dispose()
        if ([IO.File]::Exists($temporaryProfile)) { [IO.File]::Delete($temporaryProfile) }
    }
}

function Set-LocalEmployeeImportStorageSettings([string]$ProfilePath, [hashtable]$Settings) {
    $root = Get-LocalEmployeeImportStorageRoot $ProfilePath
    if (-not (Test-Path -LiteralPath $root -PathType Container)) {
        throw 'The protected local workbook directory is missing.'
    }
    $profile = Import-Clixml -LiteralPath $ProfilePath
    if ($profile -isnot [System.Collections.IDictionary]) {
        throw 'The protected local workbook key profile is invalid.'
    }
    $keys = $profile['Keys']
    $activeKeyId = [string]$profile['ActiveKeyId']
    if ($keys -isnot [System.Collections.IDictionary] -or
        $activeKeyId -cnotmatch '^[A-Za-z0-9._-]{1,64}$' -or -not ($keys.Keys -ccontains $activeKeyId)) {
        throw 'The protected local workbook key profile is invalid.'
    }

    try {
        foreach ($entry in $keys.GetEnumerator()) {
            if ([string]$entry.Key -cnotmatch '^[A-Za-z0-9._-]{1,64}$' -or
                $entry.Value -isnot [Security.SecureString]) {
                throw 'The protected local workbook key profile is invalid.'
            }
            $Settings["EmployeeImportStorage__Encryption__Keys__$($entry.Key)"] =
                [Net.NetworkCredential]::new('', $entry.Value).Password
        }
        $Settings['EmployeeImportStorage__Encryption__ActiveKeyId'] = $activeKeyId
        $Settings['EmployeeImportStorage__RootPath'] = [string]$root
        $Settings['EmployeeImportStorage__Provider'] = 'FileSystem'
        $Settings['EmployeeImportStorage__RetentionDays'] = '30'
    } finally {
        foreach ($entry in $keys.GetEnumerator()) {
            if ($entry.Value -is [Security.SecureString]) { $entry.Value.Dispose() }
        }
    }
}
