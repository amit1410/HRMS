Describe 'HRMS readiness launcher parity' {
    BeforeAll {
        $script:deploymentRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..\..')).Path
        $script:standalone = Get-Content -LiteralPath (Join-Path $script:deploymentRoot 'scripts\deployment\Invoke-HRMSWeb1CandidateReadiness.ps1') -Raw
        $script:candidate = Get-Content -LiteralPath (Join-Path $script:deploymentRoot 'scripts\deployment\Invoke-HRMSApiCandidate.ps1') -Raw

        function Get-ReadinessEnvironmentBlock {
            param([string]$Content)
            $match = [regex]::Match($Content, '(?s)\$keys\s*=\s*@\((.*?)\)')
            if (-not $match.Success) { throw 'Readiness environment key list is missing.' }
            return [regex]::Matches($match.Groups[1].Value, "'([^']+)'") |
                ForEach-Object { $_.Groups[1].Value }
        }

        function Assert-Equal {
            param($Actual, $Expected)
            if (-not [object]::Equals($Actual, $Expected)) {
                throw "Expected '$Expected'; received '$Actual'."
            }
        }
    }

    It 'uses the same worker environment keys in standalone and nested readiness' {
        $standaloneKeys = @(Get-ReadinessEnvironmentBlock $script:standalone)
        $candidateKeys = @(Get-ReadinessEnvironmentBlock $script:candidate)
        Assert-Equal ($standaloneKeys -join ',') ($candidateKeys -join ',')
        if ($standaloneKeys -notcontains 'EmployeeBulkImportWorker__TargetOperationId' -or
            $standaloneKeys -notcontains 'AttendanceDeviceWorker__Enabled') {
            throw 'Import worker target or competing-worker environment is not covered.'
        }
    }

    It 'uses the same import mode values, argument, DLL and repository working directory' {
        foreach ($entry in @(
            @{ Content = $script:standalone; Argument = "`$argument = '--deployment-readiness'" },
            @{ Content = $script:candidate; Argument = "`$readinessArgument = '--deployment-readiness'" }
        )) {
            $text = $entry.Content
            foreach ($required in @(
                "`$env:DOTNET_ENVIRONMENT = 'Development'",
                "`$env:ASPNETCORE_ENVIRONMENT = 'Development'",
                "`$env:EmployeeBulkImportWorker__Enabled = 'true'",
                "`$env:EmployeeBulkImportWorker__TargetTenantCode = 'WEB1'",
                "`$env:EmployeeBulkImportWorker__TargetOperationId = 'b89d04aa-1419-4c85-a7e3-48ab1d92d111'",
                $entry.Argument,
                'Push-Location $repositoryRoot',
                '& dotnet $diagnosticDll'
            )) {
                if ($text -notlike "*$required*") { throw "Readiness invocation is missing '$required'." }
            }
        }
    }

    It 'refuses candidate startup unless the fresh nested readiness exit code is zero' {
        $readinessPosition = $script:candidate.IndexOf('if ($readinessExitCode -ne 0)')
        $startupPosition = $script:candidate.IndexOf('& dotnet $apiDll --urls')
        if ($readinessPosition -lt 0 -or $startupPosition -le $readinessPosition) {
            throw 'Candidate startup must remain behind the fresh readiness exit-code check.'
        }
    }

    It 'requires both launcher paths to use an elevated token before listener scanning' {
        $guard = 'IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)'
        foreach ($text in @($script:standalone, $script:candidate)) {
            $guardPosition = $text.IndexOf($guard)
            $readinessPosition = $text.IndexOf('& dotnet $diagnosticDll')
            if ($guardPosition -lt 0 -or $readinessPosition -le $guardPosition -or
                $text -notmatch 'readiness\.administrator_required') {
                throw 'A readiness path can launch the scanner without an elevated Windows token.'
            }
        }
    }
}
