# Сопоставляет варианты обработки на одинаковых отрывках книг. Папки запуска разделяют входной
# материал и результаты сравнения.

param(
    [Parameter(Mandatory)] [string]$First,
    [Parameter(Mandatory)] [string]$Second,
    [string]$Output = (Join-Path $PSScriptRoot '../work/quality-comparison')
)
$ErrorActionPreference = 'Stop'
function Read-Sample([string]$directory) {
    $sample = Get-Content -LiteralPath (Join-Path $directory 'quality-sample.json') -Raw -Encoding utf8 | ConvertFrom-Json
    [pscustomobject]@{
        Stats = $sample
        Source = [IO.File]::ReadAllText((Join-Path $directory 'quality-original.txt'))
        Text = [IO.File]::ReadAllText((Join-Path $directory 'quality-edition.txt'))
        Directory = (Resolve-Path -LiteralPath $directory).Path
    }
}
$samples = @((Read-Sample $First), (Read-Sample $Second))
if ($samples[0].Directory -eq $samples[1].Directory) { throw 'Укажите два разных прогона.' }
if ($samples[0].Stats.route -ne $samples[1].Stats.route -or $samples[0].Stats.Title -cne $samples[1].Stats.Title -or
    $samples[0].Stats.start -ne $samples[1].Stats.start -or $samples[0].Stats.end -ne $samples[1].Stats.end -or
    $samples[0].Source -cne $samples[1].Source) { throw 'Для сравнения нужны один маршрут и один отрывок одной книги.' }
$folder = New-Item -ItemType Directory -Path (Join-Path $Output ([guid]::NewGuid().ToString('N'))) -Force
$index = Get-Random -Minimum 0 -Maximum 2
$a = $samples[$index]
$b = $samples[1-$index]
$questions = if ($a.Stats.route -eq 'fiction') {
    'Кто что сделал и сказал? Сохранился ли порядок событий? Понятно ли, к кому относятся местоимения?'
} else {
    'Совпадает ли тезис с оригиналом? Сохранены ли оговорки и примеры? Можно ли проверить утверждение по источнику?'
}
[IO.File]::WriteAllLines((Join-Path $folder.FullName 'comparison.txt'),@($a.Stats.Title, '', 'Оригинал', $a.Source,
    '', 'Вариант A', $a.Text, '', 'Вариант B', $b.Text, '', $questions, 'Для каждого расхождения запишите цитату. Итог: A / B / равно.'))
[ordered]@{A=@{directory=$a.Directory;metrics=$a.Stats};B=@{directory=$b.Directory;metrics=$b.Stats}} |
    ConvertTo-Json -Depth 8 | Set-Content -LiteralPath (Join-Path $folder.FullName 'key.json') -Encoding utf8
Write-Output $folder.FullName
