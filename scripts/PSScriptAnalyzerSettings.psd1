@{
    Severity     = @('Error', 'Warning')
    ExcludeRules = @(
        # Scripts are interactive operator tools; Write-Host is used for coloured console output.
        'PSAvoidUsingWriteHost'
    )
}
