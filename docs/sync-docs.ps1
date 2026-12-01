# Сводим документы агентских прогонов в репозиторий docs.
# Копируем только отсутствующие файлы и те, что в источнике новее. Конфликты печатаем.
$src = 'C:\Projects\VRouter\doc'
$dst = 'C:\Users\User\source\repos\VR.RoutePlanner\docs'

$copied = 0
$conflicts = @()
$same = 0

foreach ($file in Get-ChildItem $src -Recurse -File) {
    $rel = $file.FullName.Substring($src.Length).TrimStart('\')
    $target = Join-Path $dst $rel

    if (-not (Test-Path $target)) {
        New-Item -ItemType Directory -Force -Path (Split-Path $target) | Out-Null
        Copy-Item $file.FullName $target -Force
        $copied++
        continue
    }

    $targetInfo = Get-Item $target
    if ($file.Length -eq $targetInfo.Length) { $same++; continue }

    if ($file.LastWriteTime -gt $targetInfo.LastWriteTime.AddMinutes(1)) {
        $conflicts += "источник новее: $rel ($($file.LastWriteTime.ToString('dd.MM HH:mm')) > $($targetInfo.LastWriteTime.ToString('dd.MM HH:mm')))"
    } else {
        $conflicts += "цель новее: $rel ($($targetInfo.LastWriteTime.ToString('dd.MM HH:mm')) >= $($file.LastWriteTime.ToString('dd.MM HH:mm')))"
    }
}

"скопировано новых: $copied"
"идентичных по размеру: $same"
"расхождения: $($conflicts.Count)"
$conflicts | ForEach-Object { $_ }
