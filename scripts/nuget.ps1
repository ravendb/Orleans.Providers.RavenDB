. "$PSScriptRoot/checkLastExitCode.ps1"

function CreateNugetPackage ($srcDir, $targetFilename, $versionSuffix) {
    # --no-build: pack the DLL that build.ps1 already built and signed; a rebuild here
    # would copy the unsigned DLL from obj/ over the signed one in bin/.
    dotnet pack --no-build --output $targetFilename `
        --configuration "Release" `
        --version-suffix $versionSuffix `
        $srcDir

    CheckLastExitCode
}
