# ZT-Setup — подключить ПК дизайнера к проекту Zero Tolerance (ZT/design-setup.md).
# Запуск: двойной щелчок по ZT-Setup.cmd рядом с Builder.exe. Запускать можно сколько угодно раз: сделанное пропускается,
# ответы прошлого запуска помнятся (%LOCALAPPDATA%\ZTWorkbench\zt-setup.json).
# Шаги: программы (Git, .NET 10, ssh) → ключ SSH → машина по коду подключения от владельца (с проверкой отпечатка) →
# подпись правок → проект на ветке design → свой Claude на машине (установка и вход своей подпиской) → папка игры,
# по желанию папка UZDoom и файл setup.json, по которому UDB при запуске сам берёт папку проекта и настраивает игру.
param(
	[string]$Code,                                                  # код подключения: «ZT design@<IP> SHA256:…»
	[string]$ProjectDir = 'C:\ZT\ZeroTolerance',                    # куда скачать проект
	[string]$GameDir,                                               # папка игры (где gzdoom.exe); пусто — спросить
	[string]$UzdoomDir,                                             # папка UZDoom (где uzdoom.exe), по желанию; пусто — спросить
	[string]$KeyPath = (Join-Path $env:USERPROFILE '.ssh\zt_design'),
	[string]$Branch = 'design',
	[switch]$NoRemote                                               # для проверки: не трогать машину (git, Claude)
)

# Ошибки внешних программ проверяются по коду выхода: в Windows PowerShell 5.1 при 'Stop' любой вывод в stderr — исключение
$ErrorActionPreference = 'Continue'
try { [Console]::OutputEncoding = [Text.Encoding]::UTF8 } catch { }
$utf8 = New-Object Text.UTF8Encoding $false
$state = Join-Path $env:LOCALAPPDATA 'ZTWorkbench'
New-Item -ItemType Directory -Force $state | Out-Null
$savefile = Join-Path $state 'zt-setup.json'
$saved = @{}
if (Test-Path $savefile) {
	try { (Get-Content $savefile -Raw -Encoding UTF8 | ConvertFrom-Json).psobject.Properties | ForEach-Object { $saved[$_.Name] = $_.Value } } catch { }
}
function Save-State { [IO.File]::WriteAllText($savefile, ($saved | ConvertTo-Json), $utf8) }

$total = 7
function Step($n, $text) { Write-Host ''; Write-Host "=== Шаг $n из ${total}: $text ===" -ForegroundColor Cyan }
function Ok($text) { Write-Host "  [OK] $text" -ForegroundColor Green }
function Say($text) { Write-Host "  $text" }
function Warn($text) { Write-Host "  [!] $text" -ForegroundColor Yellow }
function Stop-Setup($text) { Write-Host ''; Write-Host "  [!] $text" -ForegroundColor Yellow; Write-Host ''; exit 1 }
function Has($cmd) { [bool](Get-Command $cmd -ErrorAction SilentlyContinue) }
function No($answer) { return $answer -match '^\s*[нnN]' }
# Путь без пробелов и не-ASCII (короткое имя 8.3): он уходит в core.sshCommand и в ssh -o, где пробел разрезает путь
function Plain-Path($p) {
	if ($p -match '[^\x21-\x7E]') {
		try { $sp = (New-Object -ComObject Scripting.FileSystemObject).GetFile($p).ShortPath; if ($sp -notmatch '[^\x21-\x7E]') { return $sp } } catch { }
	}
	return $p
}

Write-Host 'ZT-Setup: подключение этого ПК к проекту Zero Tolerance' -ForegroundColor White

# ---------------------------------------------------------------------------------------------------------------------
Step 1 'программы'
$need = @()
if (-not (Has git)) { $need += ,@('Git', 'Git.Git', 'https://git-scm.com/download/win') }
$net10 = $false
if (Has dotnet) { $net10 = [bool]((& dotnet --list-runtimes 2>$null) -match '^Microsoft\.NETCore\.App 10\.') }
if (-not $net10) { $need += ,@('.NET 10 Runtime', 'Microsoft.DotNet.Runtime.10', 'https://dotnet.microsoft.com/download/dotnet/10.0') }
if (-not (Has ssh)) {
	Stop-Setup 'Нет клиента OpenSSH. Параметры Windows → Система → Дополнительные компоненты → «Добавить» → «Клиент OpenSSH». Потом запусти ZT-Setup ещё раз.'
}
if ($need.Count -gt 0) {
	Say ('Не хватает: ' + (($need | ForEach-Object { $_[0] }) -join ', ') + '.')
	if (Has winget) {
		if (-not (No (Read-Host '  Установить сейчас? (Enter — да, н — нет)'))) {
			foreach ($p in $need) { Say "Ставлю $($p[0])…"; & winget install --id $p[1] -e }
			Stop-Setup 'Готово. Закрой это окно и запусти ZT-Setup ещё раз (новые программы видны только в новом окне).'
		}
	}
	foreach ($p in $need) { Say "$($p[0]): $($p[2])"; Start-Process $p[2] }
	Stop-Setup 'Скачай и установи программы по ссылкам (они открылись в браузере), потом запусти ZT-Setup ещё раз.'
}
Ok 'Git, .NET 10 и ssh на месте'

# ---------------------------------------------------------------------------------------------------------------------
Step 2 'ключ для входа на машину'
$pub = "$KeyPath.pub"
if (-not (Test-Path $KeyPath)) {
	New-Item -ItemType Directory -Force (Split-Path $KeyPath) | Out-Null
	# пароль ключа пустой: UDB запускает ssh без окна, ввести пароль ему негде
	$p = Start-Process ssh-keygen -ArgumentList ('-q -t ed25519 -N "" -C zt-design -f "' + $KeyPath + '"') -NoNewWindow -Wait -PassThru
	if ($p.ExitCode -ne 0 -or -not (Test-Path $pub)) { Stop-Setup 'ssh-keygen не создал ключ.' }
	Ok "ключ создан: $KeyPath"
}
else { Ok "ключ уже есть: $KeyPath" }

# ---------------------------------------------------------------------------------------------------------------------
Step 3 'подключение к машине'
if (-not $Code) { $Code = $saved.code }
if (-not $Code) {
	$text = (Get-Content $pub -Raw).Trim()
	try { Set-Clipboard $text } catch { }
	Say 'Отправь владельцу проекта свой ключ — он уже скопирован, просто вставь его в мессенджер:'
	Write-Host ''
	Write-Host "  $text" -ForegroundColor White
	Write-Host ''
	Say 'Владелец ответит кодом подключения — строкой вида «ZT design@1.2.3.4 SHA256:…».'
	$Code = Read-Host '  Вставь код подключения (или просто Enter — выйти и запустить ZT-Setup, когда код придёт)'
	if (-not $Code) { Stop-Setup 'Жду код подключения от владельца. Когда придёт — запусти ZT-Setup ещё раз.' }
}
$Code = $Code.Trim()
if ($Code -notmatch '^ZT\s+(\S+)@(\S+)\s+(SHA256:\S+)$') {
	$saved.Remove('code'); Save-State
	Stop-Setup "Это не код подключения: «$Code». Нужна строка вида «ZT design@1.2.3.4 SHA256:…» — запусти ZT-Setup ещё раз."
}
$user = $Matches[1]; $ip = $Matches[2]; $fp = $Matches[3]
$target = "$user@$ip"

# Ключ машины — в known_hosts, только если его отпечаток совпал с кодом владельца. ssh-keyscan из Windows OpenSSH 9.5 с
# машиной не договаривается (unsupported KEX sntrup761…), поэтому ключ записывает сам ssh — во временный файл, до входа
$known = Join-Path $env:USERPROFILE '.ssh\known_hosts'
$have = if (Test-Path $known) { & ssh-keygen -F $ip -f $known 2>$null } else { $null }
if (-not $have) {
	$tmp = [IO.Path]::GetTempFileName()
	& ssh -i $KeyPath -o BatchMode=yes -o StrictHostKeyChecking=accept-new -o "UserKnownHostsFile=$(Plain-Path $tmp)" `
		-o HostKeyAlgorithms=ssh-ed25519 -o ConnectTimeout=20 $target exit 2>$null | Out-Null
	$line = Get-Content $tmp | Where-Object { $_ -match '^\S+ ssh-ed25519 ' } | Select-Object -First 1
	$got = if ($line) { ((& ssh-keygen -lf $tmp) -split '\s+')[1] } else { $null }
	Remove-Item $tmp
	if (-not $line) { Stop-Setup "Машина $ip не отвечает. Проверь интернет и код подключения." }
	if ($got -ne $fp) { Stop-Setup "Отпечаток машины не совпал (у машины $got, в коде $fp). Не подключаюсь — напиши владельцу." }
	$prefix = ''
	if ((Test-Path $known) -and (Get-Item $known).Length -gt 0 -and [IO.File]::ReadAllBytes($known)[-1] -ne 10) { $prefix = "`n" }
	[IO.File]::AppendAllText($known, $prefix + $line + "`n")
	Ok 'машина проверена по отпечатку'
}
$sshopt = @('-i', $KeyPath, '-o', 'BatchMode=yes')
$r = & ssh @sshopt $target 'echo ZTOK' 2>&1
if (-not ($r -match 'ZTOK')) {
	Stop-Setup ("Машина не пускает: " + (($r | ForEach-Object { "$_" }) -join ' ') + "`n  Владелец уже добавил твой ключ? Если нет — отправь ему ключ ещё раз.")
}
$saved.code = $Code; Save-State
Ok "вход на машину: $target"

# ---------------------------------------------------------------------------------------------------------------------
Step 4 'подпись твоих правок'
if (-not $saved.name) {
	$n = (Read-Host '  Твой ник на GitHub (им подписываются твои правки)').Trim()
	if (-not $n) { Stop-Setup 'Нужен ник — запусти ZT-Setup ещё раз.' }
	$e = (Read-Host "  E-mail для подписи (Enter — $n@users.noreply.github.com)").Trim()
	if (-not $e) { $e = "$n@users.noreply.github.com" }
	$saved.name = $n; $saved.email = $e; Save-State
}
Ok "правки подписываются: $($saved.name) <$($saved.email)>"

# ---------------------------------------------------------------------------------------------------------------------
Step 5 'проект'
$keyfs = (Plain-Path $KeyPath) -replace '\\', '/'      # прямые слеши, без пробелов: ту же команду ssh берёт чат UDB
if ($keyfs -match '[^\x21-\x7E]') { Warn "В пути к ключу есть пробелы или не латиница ($keyfs) — git и чат UDB могут его не найти." }
if (-not (Test-Path (Join-Path $ProjectDir '.git'))) {
	New-Item -ItemType Directory -Force (Split-Path $ProjectDir) | Out-Null
	Say "Скачиваю проект в $ProjectDir (около 650 МБ, несколько минут)…"
	& git clone -c core.autocrlf=false -c "core.sshCommand=ssh -i $keyfs -o BatchMode=yes" "${target}:/srv/git/ZeroTolerance.git" $ProjectDir
	if ($LASTEXITCODE -ne 0) { Stop-Setup 'Проект не скачался (ошибка выше). Запусти ZT-Setup ещё раз.' }
}
& git -C $ProjectDir config core.autocrlf false
& git -C $ProjectDir config core.sshCommand "ssh -i $keyfs -o BatchMode=yes"
& git -C $ProjectDir config user.name $saved.name
& git -C $ProjectDir config user.email $saved.email
& git -C $ProjectDir fetch -q origin
$cur = "$(& git -C $ProjectDir branch --show-current)".Trim()
if ($cur -ne $Branch) {
	& git -C $ProjectDir switch -q $Branch
	if ($LASTEXITCODE -ne 0) { Stop-Setup "Не переключился на ветку $Branch (ошибка выше). Напиши владельцу." }
}
Ok "проект: $ProjectDir, ветка $Branch"

# ---------------------------------------------------------------------------------------------------------------------
Step 6 'твой Claude на машине'
if ($NoRemote) { Say 'пропущено (-NoRemote)' }
else {
	function Q($s) { "'" + ($s -replace "'", "'\''") + "'" }
	$rules = "# Правила`n" +
	         "- Рабочая копия — ~/projects/ZeroTolerance, ветка $Branch. В main и dev не писать (хук всё равно отклонит).`n" +
	         "- Запрос выполнен и файлы проекта изменены — коммит с сообщением по-русски и сразу git push origin ${Branch}:`n" +
	         "  дизайнер заберёт правку кнопкой «Получить» в UDB.`n" +
	         "- Историю не переписывать: без --force, без rebase отправленного, ветки не удалять.`n" +
	         "- Файлы не для проекта (картинки, отчёты) — в ~/out.`n"
	$sh = "set -e`n" +
	      "git config --global user.name $(Q $saved.name)`n" +
	      "git config --global user.email $(Q $saved.email)`n" +
	      "if [ ! -x ~/.local/bin/claude ]; then echo 'ZTSAY ставлю Claude Code на машину…'; curl -fsSL https://claude.ai/install.sh | bash > /dev/null; fi`n" +
	      "mkdir -p ~/.claude`n" +
	      "[ -f ~/.claude/CLAUDE.md ] || cat > ~/.claude/CLAUDE.md <<'ZTEOF'`n" + $rules + "ZTEOF`n" +
	      "[ -s ~/.claude/.credentials.json ] && echo ZTLOGIN yes || echo ZTLOGIN no`n"
	$b64 = [Convert]::ToBase64String($utf8.GetBytes($sh))
	Say 'Настраиваю машину…'
	$out = & ssh @sshopt $target "echo $b64 | base64 -d | bash" 2>&1 | ForEach-Object { "$_" }
	$out | Where-Object { $_ -like 'ZTSAY *' } | ForEach-Object { Say $_.Substring(6) }
	if (-not ($out -match '^ZTLOGIN ')) { Stop-Setup ('Машина не настроилась: ' + ($out -join ' ')) }
	if ($out -match '^ZTLOGIN yes') { Ok 'Claude на машине уже вошёл в твою подписку' }
	else {
		Say 'Сейчас в этом окне откроется Claude на машине. Что делать:'
		Say '  1. Выбери оформление — просто Enter.'
		Say '  2. Выбери вход подпиской Claude (Pro, Max или Team).'
		Say '  3. Открой ссылку из окна в браузере и войди СВОИМ аккаунтом Claude.'
		Say '  4. Если браузер покажет код — скопируй его, вставь сюда и нажми Enter.'
		Say '  5. Если Claude спросит, доверяешь ли папке, — Enter (Yes).'
		Say '  6. Когда Claude готов и ждёт вопрос — набери /exit и нажми Enter.'
		[void](Read-Host '  Нажми Enter, чтобы начать')
		& ssh -t @sshopt $target '~/.local/bin/claude'
		$chk = & ssh @sshopt $target '[ -s ~/.claude/.credentials.json ] && echo ZTLOGIN yes || echo ZTLOGIN no' 2>&1 | ForEach-Object { "$_" }
		if ($chk -match '^ZTLOGIN yes') { Ok 'вход в Claude сделан' }
		else { Warn 'Вход в Claude не найден — чат в UDB без него не заработает. Запусти ZT-Setup ещё раз, когда будет время.' }
	}
}

# ---------------------------------------------------------------------------------------------------------------------
Step 7 'папка игры и UDB'
if (-not $GameDir) { $GameDir = $saved.game }
while (-not $GameDir -or -not (Test-Path (Join-Path $GameDir 'gzdoom.exe'))) {
	if ($GameDir) { Warn "В папке «$GameDir» нет gzdoom.exe." }
	$GameDir = (Read-Host '  Папка игры, где лежит gzdoom.exe (можно перетащить папку в это окно и нажать Enter)').Trim().Trim('"')
	if (-not $GameDir) { Stop-Setup 'Нужна папка игры — запусти ZT-Setup ещё раз.' }
}
$GameDir = (Resolve-Path $GameDir).Path
$saved.game = $GameDir; Save-State
# Сторонние моды (laser-sight, ZFootSteps, LastWeapon, StatusReportBigFont, DAMAGEFX, aim_assist) с 05.12.2026 встроены в
# ZeroTolerance.pk3: в папке игры нужен только ZeroTolerance.bat, а из bat-файлов запуска их убираем — иначе двойная
# загрузка (дубли классов и cvar). Прежний bat остаётся рядом (.bak-mods)
$files = @('ZeroTolerance.bat')
$embedded = 'laser-sight-v0.6.pk3', 'ZFootSteps.pk3', 'LastWeapon.pk3', 'StatusReportBigFont.pk3', 'DAMAGEFX.wad',
	'aim_assist_0.8.1.pk3', 'aim_assist_0.8.2.pk3'
function Remove-EmbeddedMods($dir) {
	$latin1 = [Text.Encoding]::GetEncoding(28591)   # байт в байт: bat может быть не в UTF-8
	foreach ($b in 'ZeroTolerance.bat', 'ZeroTolerance Freedoom.bat', 'UZDoom-ZeroTolerance.bat') {
		$bp = Join-Path $dir $b
		if (-not (Test-Path $bp)) { continue }
		$text = [IO.File]::ReadAllText($bp, $latin1)
		$new = $text
		foreach ($m in $embedded) { $new = $new -replace ('[ \t]+-file[ \t]+"?' + [regex]::Escape($m) + '"?'), '' }
		if ($new -ne $text) {
			Copy-Item $bp "$bp.bak-mods" -Force
			[IO.File]::WriteAllText($bp, $new, $latin1)
			Ok "${b}: встроенные в pk3 моды убраны из запуска (прежний — $b.bak-mods)"
		}
	}
}
Remove-EmbeddedMods $GameDir
$missing = @($files | Where-Object { -not (Test-Path (Join-Path $GameDir $_)) })
if (-not ((Test-Path (Join-Path $GameDir 'doom2.wad')) -or (Test-Path (Join-Path $GameDir 'freedoom2.wad')))) { $missing += 'doom2.wad (или freedoom2.wad)' }
if ($missing.Count -gt 0) {
	Warn ('В папке игры нет: ' + ($missing -join ', ') + '.')
	Warn 'Попроси у владельца архив zt-game-files.zip и распакуй его в папку игры (doom2.wad — свой).'
}
else { Ok "папка игры: $GameDir" }

# UZDoom — по желанию: второй движок для проверок и теста карты на этом ПК (ZT → Движок). Отладке из чата он не нужен:
# игра под отладчиком идёт на машине. Ответ «нет» помнится — повторный запуск не спрашивает (папку можно дать -UzdoomDir)
if (-not $UzdoomDir) { $UzdoomDir = $saved.uzdoom }
if (-not $UzdoomDir -and -not $saved.uzdoomskip) {
	Say 'UZDoom (по желанию) — второй движок: проверки мода и тест карты в нём на этом ПК. Для отладки из чата не нужен.'
	Say 'Взять: https://github.com/UZDoom/UZDoom/releases — версия 5.0.3, архив для Windows, распаковать в свою папку.'
	$UzdoomDir = (Read-Host '  Папка, где лежит uzdoom.exe (Enter — без UZDoom)').Trim().Trim('"')
	if (-not $UzdoomDir) { $saved.uzdoomskip = $true; Save-State; Say 'без UZDoom (добавить потом — в UDB ZT → Движок: UZDoom, затем ZT → «Настроить игру по папке UZDoom…»)' }
}
if ($UzdoomDir) {
	if (-not (Test-Path (Join-Path $UzdoomDir 'uzdoom.exe'))) {
		Warn "В папке «$UzdoomDir» нет uzdoom.exe — UZDoom пропущен (запусти ZT-Setup ещё раз с верной папкой)."
		$UzdoomDir = $null
	}
	else {
		$UzdoomDir = (Resolve-Path $UzdoomDir).Path
		$saved.uzdoom = $UzdoomDir; $saved.Remove('uzdoomskip'); Save-State
		# моды, порядок загрузки и IWAD — те же, что у GZDoom: недостающие копируются из папки игры
		$copied = @()
		foreach ($f in ($files + @('doom2.wad', 'freedoom2.wad'))) {
			$src = Join-Path $GameDir $f
			if ((Test-Path $src) -and -not (Test-Path (Join-Path $UzdoomDir $f))) { Copy-Item $src $UzdoomDir; $copied += $f }
		}
		if ($copied.Count -gt 0) { Say ('скопировано из папки игры: ' + ($copied -join ', ')) }
		Remove-EmbeddedMods $UzdoomDir
		Ok "папка UZDoom: $UzdoomDir"
	}
}

# Для UDB: при следующем запуске плагин ZT возьмёт папку проекта и папки игры и настроит игровые конфигурации
$cfg = @{ projectdir = (Resolve-Path $ProjectDir).Path; gzdoomdir = $GameDir }
if ($UzdoomDir) { $cfg.uzdoomdir = $UzdoomDir }
$setup = $cfg | ConvertTo-Json
[IO.File]::WriteAllText((Join-Path $state 'setup.json'), $setup, $utf8)
Ok 'UDB при следующем запуске сам возьмёт папку проекта и настроит игру'

Write-Host ''
Write-Host '  Готово!' -ForegroundColor Green
Say 'Дальше в UDB (Builder.exe):'
Say '  1. ZT → «Получить сборку» — скачает свежую сборку мода (в первый раз — минут 10).'
Say '  2. ZT → «Открыть карту проекта…» → MAP01.'
Say '  3. ZT → «Чат с Claude» → «Новый чат».'
$udb = Join-Path $PSScriptRoot 'Builder.exe'
if (Test-Path $udb) {
	if (Get-Process Builder -ErrorAction SilentlyContinue) { Warn 'UDB уже открыт — закрой его и запусти снова, чтобы он взял настройки.' }
	elseif (-not (No (Read-Host '  Запустить UDB сейчас? (Enter — да, н — нет)'))) { Start-Process $udb -WorkingDirectory $PSScriptRoot }
}
