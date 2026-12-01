$root = 'C:\Users\User\source\repos\VR.RoutePlanner'
$old = Join-Path $root 'doc'
$new = Join-Path $root 'docs'

$moved = 0
$same = 0
$conflicts = @()

Get-ChildItem $old -Recurse -File | ForEach-Object {
    $relative = $_.FullName.Substring($old.Length).TrimStart('\')
    $target = Join-Path $new $relative
    $targetDir = Split-Path $target -Parent
    if (-not (Test-Path $targetDir)) { New-Item -ItemType Directory -Force -Path $targetDir | Out-Null }

    if (Test-Path $target) {
        $a = (Get-FileHash $_.FullName).Hash
        $b = (Get-FileHash $target).Hash
        if ($a -eq $b) { $same++ } else { $conflicts += $relative }
    } else {
        Move-Item $_.FullName $target -Force
        $moved++
    }
}

"moved: $moved, identical: $same, conflicts: $($conflicts.Count)"
if ($conflicts.Count -gt 0) { $conflicts -join '; ' }
