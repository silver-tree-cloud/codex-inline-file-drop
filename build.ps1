$ErrorActionPreference = 'Stop'

$compiler = Join-Path $env:windir 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $compiler)) {
    $compiler = Join-Path $env:windir 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $compiler)) {
    throw 'The .NET Framework C# compiler was not found.'
}

$source = Join-Path $PSScriptRoot 'InlineDrop.cs'
$managedInstall = Join-Path $PSScriptRoot 'ManagedInstall.cs'
$composerLocator = Join-Path $PSScriptRoot 'ComposerLocator.cs'
$wpf = Join-Path (Split-Path -Parent $compiler) 'WPF'
$manifest = Join-Path $PSScriptRoot 'InlineDrop.manifest'
$program = Join-Path $PSScriptRoot 'CodexInlineDrop.exe'
$compilerArgs = @(
    '/nologo'
    '/target:winexe'
    '/platform:anycpu'
    '/optimize+'
    '/codepage:65001'
    "/win32manifest:$manifest"
    "/out:$program"
    '/r:System.Windows.Forms.dll'
    '/r:System.Drawing.dll'
    "/r:$(Join-Path $wpf 'UIAutomationClient.dll')"
    "/r:$(Join-Path $wpf 'UIAutomationTypes.dll')"
    "/r:$(Join-Path $wpf 'WindowsBase.dll')"
    $source
    $managedInstall
    $composerLocator
)
& $compiler @compilerArgs
if ($LASTEXITCODE -ne 0) {
    throw "C# compiler exit code $LASTEXITCODE."
}

$selfTest = Start-Process -FilePath $program -ArgumentList '--self-test' -WindowStyle Hidden -Wait -PassThru
if ($selfTest.ExitCode -ne 0) {
    throw "Self-test exit code $($selfTest.ExitCode)."
}

Write-Output $program
