$ErrorActionPreference = 'Stop'
$base = 'http://192.168.31.250:11434'
$models = @('qwen3.5:4b', 'qwen2.5:7b', 'qwen2.5-coder:7b', 'deepseek-r1:8b', 'gemma4:12b')

$tool = @{
    type = 'function'
    ['function'] = @{
        name = 'read_file'
        description = 'Прочитать файл по пути'
        parameters = @{
            type = 'object'
            properties = @{ path = @{ type = 'string'; description = 'путь к файлу' } }
            required = @('path')
        }
    }
}

foreach ($m in $models) {
    $show = $null
    try { $show = Invoke-RestMethod -Uri "$base/api/show" -Method Post -TimeoutSec 20 -Body (@{ model = $m } | ConvertTo-Json) -ContentType 'application/json' } catch { }
    $ctx = 'n/a'
    $hasTools = 'n/a'
    if ($show) {
        if ($show.model_info) {
            $key = ($show.model_info.PSObject.Properties.Name | Where-Object { $_ -like '*context_length' } | Select-Object -First 1)
            if ($key) { $ctx = $show.model_info.$key }
        }
        if ($show.template) { $hasTools = if ($show.template -match '\.Tools|tools') { 'да' } else { 'нет' } }
    }

    $body = @{
        model = $m
        stream = $false
        messages = @(@{ role = 'user'; content = 'Прочитай файл src/program.cs. Если есть инструмент для чтения файла, вызови его.' })
        tools = @($tool)
        options = @{ num_ctx = 8192 }
    } | ConvertTo-Json -Depth 12

    $tools = 'нет'
    $answer = ''
    try {
        $r = Invoke-RestMethod -Uri "$base/api/chat" -Method Post -TimeoutSec 120 -Body $body -ContentType 'application/json'
        if ($r.message.tool_calls) { $tools = 'ВЫЗОВ: ' + ($r.message.tool_calls[0].function.name) }
        $answer = ($r.message.content -replace '\s+', ' ')
        if ($answer.Length -gt 90) { $answer = $answer.Substring(0, 90) + '...' }
    } catch { $tools = 'ошибка: ' + $_.Exception.Message }

    "{0,-18} ctx={1,-7} шаблон-с-tools={2,-4} вызов-инструмента={3,-22} текст={4}" -f $m, $ctx, $hasTools, $tools, $answer
}
