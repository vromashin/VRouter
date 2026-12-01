$cfg = Get-Content "$env:USERPROFILE\.config\opencode\opencode.json" -Raw | ConvertFrom-Json

foreach ($name in $cfg.providers.PSObject.Properties.Name) {
    $provider = $cfg.providers.$name
    $base = $provider.options.baseURL
    if (-not $base) { $base = $provider.settings.baseURL }
    $count = 0
    if ($provider.models) { $count = @($provider.models.PSObject.Properties).Count }
    '{0,-14} моделей={1,-4} base={2}' -f $name, $count, $base
}
