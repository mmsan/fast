<# .SYNOPSIS Runs the private synthetic publisher regression. #>
& (Join-Path (Split-Path -Parent (Split-Path -Parent $PSScriptRoot)) 'fast-core\tests\host\tools\check-three-provider-transaction.ps1')
