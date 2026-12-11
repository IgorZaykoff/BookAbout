# Запускает группы автономных проверок в отдельных каталогах. Общий код завершения отражает ошибки
# всех выполненных групп.

param([string]$Results = (Join-Path $PSScriptRoot '../work/windows-checks'))
$ErrorActionPreference = 'Stop'
$project = Join-Path $PSScriptRoot 'Checks.csproj'
dotnet build $project -c Release --nologo
if ($LASTEXITCODE) { exit $LASTEXITCODE }

# Для каждого маршрута своя библиотека: повторное открытие проверяет только данные этого прогона.
$run = Join-Path ([IO.Path]::GetFullPath($Results)) ([Guid]::NewGuid().ToString('N'))
$modes = @(
    'full', 'nonfiction-work-only', 'nonfiction-only', 'nonfiction-presentation-only',
    'source-preflight', 'prompt-checks', 'scene-retelling', 'thesis-workflows', 'fast-graph-checks',
    'accounting-only', 'local-runtime-checks', 'mello-stage-models', 'mello-workspace-progress',
    'work-model-profiles', 'improvements-only', 'fragment-workspace', 'cover-checks',
    'graph-regression-only', 'quick-about-only', 'fragment-only', 'plan-coverage-only',
    'material-review-only', 'stage-edit-only', 'rating-recovery-only', 'pipeline-ui-only',
    'evidence-only', 'context-hierarchy-only', 'understanding-only', 'architecture-only',
    'progress-only', 'event-ui-only', 'finishing-only', 'structural-only', 'power-only'
)
$failed = @()
$previousRoot = $env:BOOKABOUT_DATA_ROOT
$previousSettings = $env:BOOKABOUT_SETTINGS_ROOT
try {
    foreach ($mode in $modes) {
        $folder = Join-Path $run $mode
        $null = New-Item -ItemType Directory -Path $folder -Force
        $env:BOOKABOUT_DATA_ROOT = Join-Path $folder 'data'
        $env:BOOKABOUT_SETTINGS_ROOT = Join-Path $folder 'settings'
        $arguments = @($folder)
        if ($mode -ne 'full') { $arguments += "--$mode" }
        # В Windows PowerShell 5 перенаправленный stderr считается ошибкой оболочки.
        # Решение о результате принимает код завершения процесса после записи полного стека.
        & {
            $ErrorActionPreference = 'Continue'
            dotnet run --project $project -c Release --no-build -- @arguments
        } *> (Join-Path $folder 'checks.log')
        if ($LASTEXITCODE) {
            $failed += $mode
            Get-Content (Join-Path $folder 'checks.log') | Select-String '^(FAIL|Unhandled)'
        } else { Write-Host "PASS $mode" }
    }
} finally {
    $env:BOOKABOUT_DATA_ROOT = $previousRoot
    $env:BOOKABOUT_SETTINGS_ROOT = $previousSettings
}
Write-Host "Отчёты: $run"
if ($failed.Count) { Write-Host "Не прошли: $($failed -join ', ')"; exit 1 }
