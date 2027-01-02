# Puts a new build of ClipForge in place of the former one (INST-1…INST-4, docs/PIPELINE_SPEC.md). The data are not changed;
# the former build and a copy of the base stay as the way back.
# A build: dotnet publish src\ClipForge.App -o <folder>, then dotnet publish src\ClipForge.Cli -o <the same folder>
#   powershell -ExecutionPolicy Bypass -File install_app.ps1 -To <folder of the program> -From <build> [-Data <data folder>]
#   powershell -ExecutionPolicy Bypass -File install_app.ps1 -To <folder of the program> -Undo [-WithBase]
# In -To: app (the program), app.previous, base.previous.db. -Data is needed only the first time: later data-folder.txt tells it.
param([Parameter(Mandatory)][string]$To, [string]$From, [string]$Data, [switch]$Undo, [switch]$WithBase)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$script:lock, $script:prepared = $null, $false

function Stop-Here([string]$Why) {
  if ($script:lock) { $script:lock.Dispose() }
  # What was prepared and not used; without app the next start puts the former build back first.
  if ($script:prepared -and [IO.Directory]::Exists($app)) {
    try { Remove-Folder $new; [IO.File]::Delete("$To\base.new.db") } catch { Write-Host "Осталось лишнее: $new. Следующая установка это уберёт." }
  }
  Write-Host $Why
  exit 1
}
trap { Stop-Here "Не получилось: $($_.Exception.Message)" }

function Get-Full([string]$Path) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path).TrimEnd('\') }
function Remove-Folder([string]$Path) { if ([IO.Directory]::Exists($Path)) { [IO.Directory]::Delete($Path, $true) } }
function Get-Size([string]$Folder) { $all = Get-ChildItem -LiteralPath $Folder -Recurse -File -Force | Measure-Object Length -Sum; "$($all.Count) $($all.Sum)" }

# The program of a build on our data. An earlier build does not know data-folder.txt.
function Invoke-Cli([string]$Build, [string[]]$Arguments) {
  $env:CLIPFORGE_DATA = $Data
  $global:LASTEXITCODE = -1
  $said = & "$Build\ClipForge.Cli.exe" @Arguments
  if ($global:LASTEXITCODE -ne 0) { $said | Out-Host }
  $global:LASTEXITCODE
}

# The lock of the data folder, as the program takes it (CMD-4): until the end nobody can open the base.
function Enter-Lock {
  try { $script:lock = New-Object IO.FileStream("$Data\clipforge.lock", 'OpenOrCreate', 'ReadWrite', 'Read') }
  catch [IO.IOException] { Stop-Here 'ClipForge запущен. Закройте его: значок в трее, «Выход». Потом повторите. Ничего не изменено.' }
  $script:lock.SetLength(0)
  $script:lock.Write([Text.Encoding]::ASCII.GetBytes('command'), 0, 7)
  $script:lock.Flush()
}
function Exit-Lock { $script:lock.Dispose(); $script:lock = $null }

# One of this folder may work with other data, or be started by an administrator: then its path is not seen.
function Assert-Closed {
  for ($try = 0; $try -lt 20; $try++) { # one that is just ending has no path either
    $open = Get-CimInstance Win32_Process -Property Name, ExecutablePath |
      Where-Object { if ($_.ExecutablePath) { $_.ExecutablePath.StartsWith("$To\", 'OrdinalIgnoreCase') } else { $_.Name -like 'ClipForge.*' } }
    if (-not $open) { return }
    Start-Sleep -Milliseconds 100
  }
  Stop-Here 'Программа из этой папки запущена. Закройте её: значок в трее, «Выход». Потом повторите. Ничего не изменено.'
}

$To = Get-Full $To
$app, $new, $previous, $base = "$To\app", "$To\app.new", "$To\app.previous", "$To\base.previous.db"
if (-not $Undo -and -not $From) { Stop-Here 'Укажите новую сборку: -From <папка>. Вернуть прежнюю: -Undo.' }
if ($Undo -and $From) { Stop-Here '-From и -Undo вместе не бывают.' }

if (-not $Data) {
  $pointer = @("$app\data-folder.txt", "$previous\data-folder.txt") | Where-Object { [IO.File]::Exists($_) } | Select-Object -First 1
  if (-not $pointer) { Stop-Here 'Укажите папку данных: -Data <папка>.' }
  $Data = [IO.File]::ReadAllText($pointer).Trim()
}
$Data = Get-Full $Data
if (-not [IO.File]::Exists("$Data\clipforge.db")) { Stop-Here "В папке $Data нет базы ClipForge. Ничего не изменено." }

Enter-Lock
Assert-Closed
# The last time it was broken off between the two renames.
if (-not [IO.Directory]::Exists($app) -and [IO.Directory]::Exists($previous)) {
  [IO.Directory]::Move($previous, $app)
  Write-Host 'Прошлая установка оборвалась: прежняя сборка возвращена на место.'
  if ($Undo) { Exit-Lock; exit 0 }
}

if ($Undo) {
  if (-not [IO.File]::Exists("$previous\ClipForge.App.exe")) { Stop-Here 'Прежней сборки нет, возвращать нечего. Ничего не изменено.' }
  # `status` only reads, and refuses a base of another version.
  if ((Invoke-Cli $previous 'status') -ne 0) {
    if (-not $WithBase) {
      Stop-Here ("Прежняя сборка не открывает нынешнюю базу (причина выше): скорее всего, новая её обновила. Вместе со сборкой можно вернуть копию базы, сделанную перед установкой.`n" +
        "Всё, что вы решили в программе после этого, из базы пропадёт; нынешняя база останется в папке backup.`nСогласны — повторите с -WithBase. Ничего не изменено.")
    }
    if (-not [IO.File]::Exists($base)) { Stop-Here "Копии базы нет: $base. Ничего не изменено." }
    Exit-Lock # `restore` takes it itself; what was published after the copy it knows from releases.jsonl (DB-8)
    if ((Invoke-Cli $previous 'restore', $base) -ne 0) { Stop-Here 'База не возвращена, причина выше. Сборка не менялась.' }
    Enter-Lock
  }
  Remove-Folder $new
  [IO.Directory]::Move($app, $new)
  try { [IO.Directory]::Move($previous, $app) } catch { [IO.Directory]::Move($new, $app); throw }
  Exit-Lock
  Remove-Folder $new
  Write-Host 'Готово: на месте прежняя сборка.'
  if (-not [IO.File]::Exists("$app\data-folder.txt")) { Write-Host 'Сама она папку данных не находит: запускайте её так, как раньше. Автозапуск в ней не работает.' }
  exit 0
}

$From = Get-Full $From
foreach ($file in 'ClipForge.App.exe', 'ClipForge.Cli.exe', 'ClipForge.Engine.dll') {
  if (-not [IO.File]::Exists("$From\$file")) { Stop-Here "В папке $From нет $file`: это не сборка ClipForge. Ничего не изменено." }
}
if ("$From\".StartsWith("$To\", 'OrdinalIgnoreCase') -or "$To\".StartsWith("$From\", 'OrdinalIgnoreCase')) { Stop-Here 'Новая сборка должна лежать отдельно от папки программы. Ничего не изменено.' }

# Everything that can fail for want of room goes first, next to the working program.
Remove-Folder $new
$script:prepared = $true
[IO.Directory]::CreateDirectory($To) | Out-Null
Copy-Item -LiteralPath $From -Destination $new -Recurse -Force
if ((Get-Size $From) -ne (Get-Size $new)) { Stop-Here 'Скопировалось не всё. Прежняя сборка на месте и работает.' }
[IO.File]::WriteAllText("$new\data-folder.txt", $Data)
[IO.File]::Delete("$To\base.new.db")
Exit-Lock # `copy` takes it itself
if ((Invoke-Cli $new 'copy', "$To\base.new.db") -ne 0) { Stop-Here 'Копия базы не сделана, причина выше. Прежняя сборка на месте и работает.' }
Enter-Lock
Assert-Closed

$isUpdate = [IO.Directory]::Exists($app)
if ($isUpdate) { Remove-Folder $previous }
[IO.File]::Delete($base)
[IO.File]::Move("$To\base.new.db", $base)
if ($isUpdate) { [IO.Directory]::Move($app, $previous) }
try { [IO.Directory]::Move($new, $app) } catch { if ($isUpdate) { [IO.Directory]::Move($previous, $app) }; throw }
Exit-Lock
Write-Host "Готово. Запуск: $app\ClipForge.App.exe. Вернуть прежнюю сборку: эта же команда с -Undo вместо -From."
exit 0
