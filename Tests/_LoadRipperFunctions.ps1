# Loads every function (and the safe top-level config) from Rip-Disc.ps1 WITHOUT running the
# interactive main loop, so the offline unit tests can call the functions directly.
# Dot-source this from a test:  . "$PSScriptRoot\_LoadRipperFunctions.ps1"
param(
    [string]$ScriptPath = (Join-Path $PSScriptRoot "..\Rip-Disc.ps1")
)

$src = Get-Content -Path $ScriptPath -Raw
$tokens = $null
$parseErrors = $null
$ast = [System.Management.Automation.Language.Parser]::ParseInput($src, [ref]$tokens, [ref]$parseErrors)

if ($parseErrors) {
    throw "Rip-Disc.ps1 has parse errors: $($parseErrors | ForEach-Object { $_.Message } | Out-String)"
}

foreach ($statement in $ast.EndBlock.Statements) {
    # Skip the main execution loop (the only top-level try/catch)...
    if ($statement -is [System.Management.Automation.Language.TryStatementAst]) { continue }
    $text = $statement.Extent.Text
    # ...and the two top-level lines that need $PSScriptRoot / write the session log banner.
    if ($text -match '\$PSScriptRoot' -or $text -match 'Out-File -FilePath \$script:LogFilePath') { continue }
    . ([scriptblock]::Create($text))
}

# Functions call Write-Log; give it a harmless target and silence console output for tests.
$script:LogFilePath = [System.IO.Path]::Combine([System.IO.Path]::GetTempPath(), "ripper-tests.log")
function Write-Log { param([string]$Message, [string]$Level = 'Info') }
