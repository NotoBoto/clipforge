# Puts a new build of ClipForge in place of the former one (INST-1…INST-4, docs/PIPELINE_SPEC.md). The data are not changed;
# the former build and a copy of the base stay as the way back.
# The user, with the folders of this PC, from the main folder of the repository on `main`; the build is made here:
#   powershell -ExecutionPolicy Bypass -File C:\dev\AutoTikToks\tools\install_app.ps1 [-Undo [-WithBase]]
# Anywhere else every path is given:
#   install_app.ps1 -To <folder of the program> -From <build> [-Data <data folder>]
#   install_app.ps1 -To <folder of the program> -Undo [-WithBase]
# A build: dotnet publish src\ClipForge.App -o <folder>, then dotnet publish src\ClipForge.Cli -o <the same folder>
# In -To: app (the program), app.previous, base.previous.db; app.new, app.old and base.new.db only while it works.
# -Data is needed only the first time: later data-folder.txt tells it.
param([string]$To, [string]$From, [string]$Data, [switch]$Undo, [switch]$WithBase)
$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$script:lock, $script:prepared, $script:built = $null, $false, $null
$script:state = 'Ничего не изменено.' # what a refusal says about the work so far
$here = 'C:\dev\clipforge-data\data'
$again = "powershell -ExecutionPolicy Bypass -File `"$PSCommandPath`"" + $(if ($To) { " -To `"$To`"" })

function Stop-Here([string]$Why) {
  if ($script:lock) { $script:lock.Dispose() }
  # What was prepared and not used. The base first: without app.new it would mean a finished swap (Repair).
  # Not between the two renames: the next start puts everything right.
  if ($script:prepared -and ([IO.Directory]::Exists($app) -or -not [IO.Directory]::Exists($previous))) {
    try { Remove-NewBase; Remove-Folder $new } catch { Write-Host "Осталось лишнее: $new. Следующая установка это уберёт." }
  }
  if ($script:built) { try { Remove-Folder $script:built } catch { Write-Host "Осталось лишнее: $script:built." } }
  Write-Host $Why
  exit 1
}
trap { Stop-Here "Не получилось: $($_.Exception.Message) $script:state" }

function Get-Full([string]$Path) { $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($Path).TrimEnd('\') }
function Remove-Folder([string]$Path) { if ([IO.Directory]::Exists($Path)) { [IO.Directory]::Delete($Path, $true) } }
# What a build consists of; data-folder.txt is written here, and Python keeps its own copies next to the worker.
# Not Get-FileHash: started from PowerShell 7, Windows PowerShell does not find it.
function Get-Print([string]$Build) {
  $sha = [Security.Cryptography.SHA256]::Create()
  (Get-ChildItem -LiteralPath $Build -Recurse -File -Force | Where-Object { $_.Name -ne 'data-folder.txt' -and $_.Directory.Name -ne '__pycache__' } | ForEach-Object {
    $file = [IO.File]::OpenRead($_.FullName)
    try { $_.FullName.Substring($Build.Length) + ' ' + [BitConverter]::ToString($sha.ComputeHash($file)) } finally { $file.Dispose() }
  } | Sort-Object) -join "`n"
}

function Remove-NewBase { foreach ($file in 'base.new.db', 'base.new.part.db') { [IO.File]::Delete("$To\$file") } }
function Get-Pointer([string]$Build) { if ([IO.File]::Exists("$Build\data-folder.txt")) { Get-Full ([IO.File]::ReadAllText("$Build\data-folder.txt").Trim()) } }

# What in a folder is not of a build of ClipForge: any name at its top that is not known, and a base however deep.
# A new library of the program is added here; the tests compare the names with the build.
function Get-Strange([string]$Folder) {
  Get-ChildItem -LiteralPath $Folder -Force | ForEach-Object Name | Where-Object {
    $_ -notmatch '^(ClipForge\.(App|Cli|Engine)\..+|SQLitePCLRaw\..+|Microsoft\.Data\.Sqlite\.dll|System\.Security\.Cryptography\..+|Montage|runtimes|worker|data-folder\.txt)$' }
  Get-ChildItem -LiteralPath $Folder -Recurse -Force -Filter 'clipforge.db*' | ForEach-Object FullName
}

# Rule 11: the script moves and deletes these folders whole, so each must be the program and nothing else. The data folder may be called app too.
# A copying or a deleting that was broken off leaves only a part of a build, so only app must be whole.
function Assert-Ours([string]$Folder) {
  if (-not [IO.Directory]::Exists($Folder)) { return }
  $strange = @(Get-Strange $Folder)
  if ($strange) {
    Stop-Here "В папке $Folder есть не только программа ClipForge: $(($strange | Select-Object -First 5) -join ', '). Проверьте -To: нужна папка, в которой лежит программа. Если это ваши файлы, перенесите их в другое место. $script:state"
  }
  if ($Folder -eq $app -and -not [IO.File]::Exists("$app\ClipForge.App.exe")) { Stop-Here "В папке $Folder нет программы ClipForge. $script:state" }
}

# Finishes or takes back what was broken off, by what lies there. Order of an installation: app.previous -> app.old, app -> app.previous, app.new -> app.
function Repair {
  if (-not [IO.Directory]::Exists($app) -and [IO.Directory]::Exists($previous)) { [IO.Directory]::Move($previous, $app) }
  if (-not [IO.Directory]::Exists($app)) { return }
  if ([IO.Directory]::Exists($old) -and -not [IO.Directory]::Exists($previous)) { [IO.Directory]::Move($old, $previous) }
  if ([IO.File]::Exists("$To\base.new.db") -and -not [IO.Directory]::Exists($new)) { # the new build is in its place
    [IO.File]::Delete($base)
    [IO.File]::Move("$To\base.new.db", $base)
  }
  Remove-Folder $old
}

# The program of a build on our data. An earlier build does not know data-folder.txt.
function Invoke-Cli([string]$Build, [string[]]$Arguments) {
  $former = $env:CLIPFORGE_DATA
  try { # it must not stay in the terminal of the user
    $env:CLIPFORGE_DATA = $Data
    $global:LASTEXITCODE = -1
    $said = & "$Build\ClipForge.Cli.exe" @Arguments
  } finally { $env:CLIPFORGE_DATA = $former }
  if ($global:LASTEXITCODE -ne 0) { $said | Out-Host }
  $global:LASTEXITCODE
}

# The lock of the data folder, as the program takes it (CMD-4): until the end nobody can open the base.
function Enter-Lock {
  try { $script:lock = New-Object IO.FileStream("$Data\clipforge.lock", 'OpenOrCreate', 'ReadWrite', 'Read') }
  catch [IO.IOException] { Stop-Here "ClipForge запущен. Закройте его: значок в трее, «Выход». Потом повторите. $script:state" }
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
  Stop-Here "Программа из этой папки запущена. Закройте её: значок в трее, «Выход». Потом повторите. $script:state"
}

$repo = Split-Path $PSScriptRoot
$isHere = -not $To
if ($isHere) {
  # The real program of the user: only from main, never a build of a worktree. Which commit it is, is printed before the build.
  if ($From -or $Data) { Stop-Here 'Вместе с -From или -Data укажите и папку программы: -To <папка>.' }
  if (-not [IO.Directory]::Exists("$repo\.git") -or (git -C $repo rev-parse --abbrev-ref HEAD) -ne 'main' -or (git -C $repo status --porcelain --untracked-files=no)) {
    Stop-Here 'Без -To скрипт запускают только из основной папки репозитория, на ветке main и без правок. Ничего не изменено.'
  }
  $extra = git -C $repo -c core.quotePath=false status --porcelain --untracked-files=all -- src worker 'Directory.*' # they would get into the build
  if ($extra) { Stop-Here "В исходниках лишние файлы, они попали бы в сборку:`n$($extra -join "`n")`nНичего не изменено." }
  $To = "$here\program"
}
$To = Get-Full $To
$app, $new, $previous, $old, $base = "$To\app", "$To\app.new", "$To\app.previous", "$To\app.old", "$To\base.previous.db"
if (-not $Undo -and -not $From -and -not $isHere) { Stop-Here 'Укажите новую сборку: -From <папка>. Вернуть прежнюю: -Undo.' }
if ($Undo -and $From) { Stop-Here '-From и -Undo вместе не бывают.' }
if ([IO.File]::Exists("$To\clipforge.db")) { Stop-Here "$To — папка данных, а не программы. Ничего не изменено." }
foreach ($folder in $app, $new, $previous, $old) { Assert-Ours $folder }

$Data = if ($Data) { Get-Full $Data }
foreach ($build in $app, $previous) {
  $written = Get-Pointer $build
  if (-not $written) { continue }
  if (-not $Data) { $Data = $written }
  # An update passes the folder on; only a return would go back to the one of the former build.
  if ($written -ne $Data -and ($build -eq $app -or $Undo)) {
    Stop-Here "Папки данных расходятся: $Data и $written (файл $build\data-folder.txt). Одна программа — одна папка данных. Ничего не изменено."
  }
}
if (-not $Data -and $isHere) { $Data = "$here\app" }
if (-not $Data) { Stop-Here 'Укажите папку данных: -Data <папка>.' }
foreach ($folder in $app, $new, $previous, $old) {
  if ("$Data\".StartsWith("$folder\", 'OrdinalIgnoreCase')) { Stop-Here "Папка данных $Data лежит внутри папки программы. Ничего не изменено." }
}
if (-not [IO.File]::Exists("$Data\clipforge.db")) {
  if (-not [IO.File]::Exists("$Data\clipforge.db.restore")) { Stop-Here "В папке $Data нет базы ClipForge. Ничего не изменено." }
  # DB-8: `restore` was broken off; repeating it with the same copy finishes it.
  if (-not ($Undo -and $WithBase)) { Stop-Here "Возврат базы к копии оборвался. Если вы возвращали прежнюю сборку, повторите:`n$again -Undo -WithBase`nНичего не изменено." }
}

Enter-Lock
Assert-Closed
$isBroken = -not [IO.Directory]::Exists($app) -and [IO.Directory]::Exists($previous)
Repair
if ($isBroken) {
  $script:state = 'Прежняя сборка возвращена на место, больше ничего не изменено.'
  Write-Host 'Прошлая установка или возврат оборвались: прежняя сборка возвращена на место.'
  if ($Undo) { Exit-Lock; Remove-NewBase; Remove-Folder $new; exit 0 }
}

if ($Undo) {
  if (-not [IO.File]::Exists("$previous\ClipForge.App.exe")) { Stop-Here "Прежней сборки нет, возвращать нечего. $script:state" }
  # `status` only reads, and refuses a base of another version.
  if ((Invoke-Cli $previous 'status') -ne 0) {
    if (-not $WithBase) {
      Stop-Here ("Прежняя сборка не открывает нынешнюю базу (причина выше): скорее всего, новая её обновила. Вместе со сборкой можно вернуть копию базы, сделанную перед установкой.`n" +
        "Что при этом будет:`n" +
        "- всё, что вы сделали в программе после установки, из базы пропадёт; нынешняя база останется в папке backup;`n" +
        "- готовые клипы вернутся на проверку: принимать и отклонять придётся заново, даже решённое до установки;`n" +
        "- очередь публикации опустеет, публикация остановится, пока вы не нажмёте «Продолжить»;`n" +
        "- уже вышедшие клипы второй раз не уйдут.`n" +
        "Согласны — выполните:`n$again -Undo -WithBase`n$script:state")
    }
    if (-not [IO.File]::Exists($base)) { Stop-Here "Копии базы нет: $base. $script:state" }
    Exit-Lock # `restore` takes it itself; what was published after the copy it knows from releases.jsonl (DB-8)
    if ((Invoke-Cli $previous 'restore', $base) -ne 0) { Stop-Here 'База не возвращена, причина выше. Сборка не менялась. Повторить можно той же командой.' }
    $script:state = 'База уже возвращена к копии, сборка ещё нет: повторите ту же команду, она закончит.'
    Enter-Lock
    Assert-Closed
  }
  Remove-NewBase
  Remove-Folder $new
  [IO.Directory]::Move($app, $new)
  try { [IO.Directory]::Move($previous, $app) } catch { [IO.Directory]::Move($new, $app); throw }
  Exit-Lock
  try { Remove-Folder $new } catch { Write-Host "Осталось лишнее: $new. Следующая установка это уберёт." }
  Write-Host "Готово: на месте прежняя сборка. Данные: $Data."
  if (-not [IO.File]::Exists("$app\data-folder.txt")) { Write-Host 'Сама она папку данных не находит: запускайте её так, как раньше. Автозапуск в ней не работает.' }
  exit 0
}

if ($isHere) {
  # Left by a start that was killed: its process is gone, and there is nothing but a part of a build.
  foreach ($left in Get-ChildItem -LiteralPath ([IO.Path]::GetTempPath()) -Directory -Filter 'clipforge-build-*') {
    if ($left.Name -notmatch '^clipforge-build-(\d{1,9})$' -or (Get-Process -Id $Matches[1] -ErrorAction SilentlyContinue) -or (Get-Strange $left.FullName)) { continue }
    try { Remove-Folder $left.FullName } catch { Write-Host "Осталось лишнее: $($left.FullName)." }
  }
  $From = $script:built = Join-Path ([IO.Path]::GetTempPath()) "clipforge-build-$PID"
  Write-Host "Собираю версию $(git -C $repo log -1 --format='%h от %cs'). Это займёт минуту-две."
  Push-Location $repo # global.json is looked for from the current folder
  try {
    foreach ($project in 'ClipForge.App', 'ClipForge.Cli') {
      dotnet publish "src\$project" -o $From --disable-build-servers | Out-Host
      if ($LASTEXITCODE -ne 0) { Stop-Here "Сборка не удалась, причина выше. $script:state" }
    }
  } finally { Pop-Location }
}
$From = Get-Full $From
foreach ($file in 'ClipForge.App.exe', 'ClipForge.Cli.exe', 'ClipForge.Engine.dll') {
  if (-not [IO.File]::Exists("$From\$file")) { Stop-Here "В папке $From нет $file`: это не сборка ClipForge. $script:state" }
}
if ("$From\".StartsWith("$To\", 'OrdinalIgnoreCase') -or "$To\".StartsWith("$From\", 'OrdinalIgnoreCase')) { Stop-Here "Новая сборка должна лежать отдельно от папки программы. $script:state" }

$strange = @(Get-Strange $From)
if ($strange) { Stop-Here "В новой сборке есть незнакомое: $(($strange | Select-Object -First 5) -join ', '). $script:state" }

# The same build once more would take the place of the former one, and its copy of the base the place of that one.
$print = Get-Print $From
if ([IO.Directory]::Exists($app) -and (Get-Print $app) -eq $print) {
  if (-not (Get-Pointer $app)) { [IO.File]::WriteAllText("$app\data-folder.txt", $Data) }
  Remove-NewBase
  Remove-Folder $new
  Exit-Lock
  if ($script:built) { Remove-Folder $script:built }
  Write-Host "Эта сборка уже стоит, второй раз не ставлю. Прежняя сборка и копия базы не тронуты. Запуск: $app\ClipForge.App.exe. Данные: $Data."
  exit 0
}

# Everything that can fail for want of room goes first, next to the working program.
[IO.Directory]::CreateDirectory($To) | Out-Null
Remove-NewBase
Remove-Folder $new
$script:prepared = $true
Copy-Item -LiteralPath $From -Destination $new -Recurse -Force
if ((Get-Print $new) -ne $print) { Stop-Here 'Скопировалось не всё. Прежняя сборка на месте и работает.' }
[IO.File]::WriteAllText("$new\data-folder.txt", $Data)
Exit-Lock # `copy` takes it itself
if ((Invoke-Cli $new 'copy', "$To\base.new.db") -ne 0) { Stop-Here 'Копия базы не сделана, причина выше. Прежняя сборка на месте и работает.' }
Enter-Lock
Assert-Closed

try {
  if ([IO.Directory]::Exists($previous)) { [IO.Directory]::Move($previous, $old) }
  if ([IO.Directory]::Exists($app)) { [IO.Directory]::Move($app, $previous) }
  [IO.Directory]::Move($new, $app)
} catch {
  $why = $_
  Repair
  throw $why
}
$script:prepared = $false
# The new build works already: what is left is finished by the next start, if not now.
try { Repair } catch { Write-Host "Уборка не закончена: $($_.Exception.Message) Следующий запуск этой команды закончит её." }
Exit-Lock
if ($script:built) { try { Remove-Folder $script:built } catch { Write-Host "Осталось лишнее: $script:built." } }
Write-Host "Готово. Запуск: $app\ClipForge.App.exe. Данные: $Data."
Write-Host "Вернуть прежнюю сборку: $again -Undo"
exit 0
