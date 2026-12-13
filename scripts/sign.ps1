. "$PSScriptRoot/checkLastExitCode.ps1"

function SignFile ($filePath, $dryRun) {
    if ($dryRun) {
        Write-Host "[DRY RUN] Sign file $filePath..."
        return
    }

    $requiredEnvVars = @("AZURE_CLIENT_ID", "AZURE_CLIENT_SECRET", "AZURE_TENANT_ID")
    foreach ($var in $requiredEnvVars) {
        if ([string]::IsNullOrWhiteSpace([Environment]::GetEnvironmentVariable($var))) {
            throw "Missing required environment variable for Azure Auth: $var. Ensure this is set in TeamCity parameters."
        }
    }

    $signTool = $null

    if (![string]::IsNullOrWhiteSpace($env:BUILD_TOOLS_PATH)) {
        $customPattern = Join-Path $env:BUILD_TOOLS_PATH "Microsoft.Windows.SDK.BuildTools\bin\*\x64\signtool.exe"
        Write-Host "Searching BUILD_TOOLS_PATH: $customPattern"

        $signTool = Get-ChildItem -Path $customPattern -ErrorAction SilentlyContinue |
                    Sort-Object @{Expression={[System.Diagnostics.FileVersionInfo]::GetVersionInfo($_.FullName).FileVersion}; Descending=$true} |
                    Select-Object -First 1 -ExpandProperty FullName
    }

    if ([string]::IsNullOrWhiteSpace($signTool)) {
        $standardPattern = "C:\Program Files (x86)\Windows Kits\10\bin\*\x64\signtool.exe"
        Write-Host "Searching Standard Path: $standardPattern"

        $signTool = Get-ChildItem -Path $standardPattern -ErrorAction SilentlyContinue |
                    Sort-Object @{Expression={[System.Diagnostics.FileVersionInfo]::GetVersionInfo($_.FullName).FileVersion}; Descending=$true} |
                    Select-Object -First 1 -ExpandProperty FullName
    }

    if ([string]::IsNullOrWhiteSpace($signTool)) {
        $signTool = "C:\Program Files (x86)\Microsoft SDKs\ClickOnce\SignTool\signtool.exe"

        if (!(Test-Path $signTool)) {
            throw "SignTool.exe not found."
        }
    }

    $azureLibPath = $env:CODESIGN_AZURELIB_PATH
    if ([string]::IsNullOrWhiteSpace($azureLibPath) -or !(Test-Path $azureLibPath)) {
        throw "Could not find Azure Signing lib path at: $azureLibPath"
    }

    if ([string]::IsNullOrWhiteSpace($env:CODESIGN_METADATA_CONTENT)) {
        throw "Missing environment variable: CODESIGN_METADATA_CONTENT (JSON content required)."
    }

    $tempMetadataPath = [System.IO.Path]::GetTempFileName()
    try {
        Set-Content -Path $tempMetadataPath -Value $env:CODESIGN_METADATA_CONTENT -Encoding UTF8
        Write-Host "Created temporary metadata file at: $tempMetadataPath"

        Write-Host "Signing: $filePath"
        Write-Host "Command: $signTool sign /fd SHA256 /tr `"http://timestamp.digicert.com`" /td SHA256 /d `"RavenDB-Orleans`" /du `"https://ravendb.net`" /dlib `"$azureLibPath`" /dmdf `"$tempMetadataPath`" /v `"$filePath`""
        exec { & $signTool sign /fd SHA256 /tr "http://timestamp.digicert.com" /td SHA256 /d "RavenDB-Orleans" /du "https://ravendb.net" /dlib "$azureLibPath" /dmdf "$tempMetadataPath" /v "$filePath" }
    }
    finally {
        if (Test-Path $tempMetadataPath) {
            Remove-Item -Path $tempMetadataPath -Force -ErrorAction SilentlyContinue
            Write-Host "Cleaned up temporary metadata file."
        }
    }
}
