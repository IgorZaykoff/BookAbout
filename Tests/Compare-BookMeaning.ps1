# Готовит сравнение смыслового покрытия редакций по контрольным вопросам. У каждого прогона отдельные
# данные, по которым можно проверить результат.

param(
    [Parameter(Mandatory)] [string]$Before,
    [Parameter(Mandatory)] [string]$After,
    [string]$Output = (Join-Path $PSScriptRoot '../work/meaning-comparisons')
)
$ErrorActionPreference = 'Stop'
$fixture = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'BookMeaningQuestions.json') -Encoding utf8 -Raw | ConvertFrom-Json
$dir = (New-Item -ItemType Directory -Path (Join-Path $Output ([guid]::NewGuid().ToString('N'))) -Force).FullName
foreach ($case in $fixture) {
    $samples = @($Before,$After) | ForEach-Object {
        $path = Join-Path $_ $case.sample
        [pscustomobject]@{
            Stats = Get-Content -LiteralPath (Join-Path $path 'quality-sample.json') -Raw -Encoding utf8 | ConvertFrom-Json
            Text = [IO.File]::ReadAllText((Join-Path $path 'quality-edition.txt'))
            Original = [IO.File]::ReadAllText((Join-Path $path 'quality-original.txt'))
        }
    }
    $old,$new = $samples
    if ($old.Original -cne $new.Original -or $old.Stats.start -ne $new.Stats.start -or $old.Stats.end -ne $new.Stats.end -or
        $old.Stats.route -ne $new.Stats.route -or $old.Stats.Model -ne $new.Stats.Model) {throw "Различаются условия прогонов $($case.sample)"}
    $a = Get-Random -Maximum 2
    $rows = @($old.Stats.Title,'','Оригинал',$old.Original,'','Вариант A',$samples[$a].Text,'','Вариант B',$samples[1-$a].Text,'','Контрольные вопросы')
    foreach ($q in $case.questions) {
        if (!$old.Original.Contains($q.source)) {throw "Эталон $($q.id) не найден в оригинале."}
        $rows += @("$($q.id) $($q.question)", "Ожидаемый смысл — $($q.expected)", "Опора в тексте — $($q.source)",
            'A ___   B ___   Цитаты из версий ___','')
    }
    $rows += '2 — ответ передан полностью, 1 — верна часть существенных деталей, 0 — ответ пропущен или противоречит оригиналу. Синонимы допустимы.'
    [IO.File]::WriteAllLines((Join-Path $dir ($case.sample+'.txt')),[string[]]$rows)
    [ordered]@{A=@('before','after')[$a];B=@('before','after')[1-$a];Before=$old.Stats;After=$new.Stats} |
        ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $dir ($case.sample+'-key.json')) -Encoding utf8
}
Write-Output $dir
