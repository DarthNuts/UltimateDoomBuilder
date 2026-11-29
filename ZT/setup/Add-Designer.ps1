# Завести дизайнера на ИИ-машине одной командой (ZT/design-setup.md, часть владельца). Запуск на ПК владельца:
#   .\ZT\setup\Add-Designer.ps1                        — откроется окно выбора файла ключа дизайнера (zt_design.pub)
#   .\ZT\setup\Add-Designer.ps1 C:\…\zt_design.pub     — или путь сразу (можно и сам текст ключа «ssh-ed25519 …»)
# Кладёт на машину ключ, ZT/machine/add-designer.sh и новый хук post-receive и запускает скрипт под root (ключ zt_vm).
# В конце — код подключения для дизайнера, он уже в буфере обмена: отправить дизайнеру. Повторный запуск безопасен.
param(
	[string]$PubKey,
	[string]$VmHost,                                              # адрес машины; пусто — из клона проекта на ПК или ZT_VM
	[string]$Key = (Join-Path $env:USERPROFILE '.ssh\zt_vm'),
	[string]$Base = 'main'                                        # от какой ветки создать design
)

[Console]::OutputEncoding = [Text.Encoding]::UTF8
$machine = Join-Path (Split-Path -Parent $PSScriptRoot) 'machine'

# Ключ дизайнера: файл .pub или сам текст
if (-not $PubKey) {
	Add-Type -AssemblyName System.Windows.Forms
	$dlg = New-Object System.Windows.Forms.OpenFileDialog
	$dlg.Title = 'ZT: ключ дизайнера (zt_design.pub)'
	$dlg.Filter = 'Ключ SSH (*.pub)|*.pub|Все файлы (*.*)|*.*'
	if ($dlg.ShowDialog() -ne 'OK') { Write-Host 'Отменено.'; exit 1 }
	$PubKey = $dlg.FileName
}
$tmpkey = $null
if ($PubKey -match '^\s*(ssh-ed25519|ssh-rsa|ecdsa-sha2-)') {
	$tmpkey = [IO.Path]::GetTempFileName()
	[IO.File]::WriteAllText($tmpkey, $PubKey.Trim() + "`n")
	$PubKey = $tmpkey
}
if (-not (Test-Path $PubKey)) { Write-Host "Нет файла ключа: $PubKey" -ForegroundColor Yellow; exit 1 }

# Адрес машины: параметр, ZT_VM (user@IP, как у tools/vm/pull_build.ps1) или origin клона проекта владельца
if (-not $VmHost -and $env:ZT_VM) { $VmHost = ($env:ZT_VM -split '@')[-1] }
if (-not $VmHost) {
	$url = & git -C 'C:\Users\Ser\source\repos\ZeroTolerance' config --get remote.origin.url 2>$null
	if ($url -match '@([^:]+):') { $VmHost = $Matches[1] }
}
if (-not $VmHost) { $VmHost = Read-Host 'Адрес ИИ-машины (IP)' }
if (-not $VmHost) { exit 1 }

$ssh = @('-i', $Key, '-o', 'BatchMode=yes')
$root = "root@$VmHost"
Write-Host "Машина ${VmHost}: кладу ключ дизайнера, add-designer.sh и хук…"
& ssh @ssh $root 'rm -rf /tmp/zt-add && mkdir -m 700 /tmp/zt-add'
if ($LASTEXITCODE -ne 0) { Write-Host 'Нет входа root по ключу zt_vm.' -ForegroundColor Yellow; exit 1 }
& scp @ssh -q $PubKey "${root}:/tmp/zt-add/key.pub"
$ok = $LASTEXITCODE -eq 0
& scp @ssh -q (Join-Path $machine 'add-designer.sh') (Join-Path $machine 'post-receive') "${root}:/tmp/zt-add/"
$ok = $ok -and $LASTEXITCODE -eq 0
if ($tmpkey) { Remove-Item $tmpkey }
if (-not $ok) { Write-Host 'Файлы не скопировались.' -ForegroundColor Yellow; exit 1 }

$out = & ssh @ssh $root "ZT_IP=$VmHost bash /tmp/zt-add/add-designer.sh /tmp/zt-add/key.pub $Base; rc=`$?; rm -rf /tmp/zt-add; exit `$rc" 2>&1
$rc = $LASTEXITCODE
$out | ForEach-Object { Write-Host $_ }
if ($rc -ne 0) { Write-Host "add-designer.sh завершился с ошибкой ($rc)." -ForegroundColor Yellow; exit $rc }

$code = $out | ForEach-Object { "$_" } | Where-Object { $_ -match '^ZT \S+@\S+ SHA256:\S+$' } | Select-Object -Last 1
if ($code) {
	try { Set-Clipboard $code } catch { }
	Write-Host ''
	Write-Host 'Отправь дизайнеру код подключения (он уже в буфере обмена):' -ForegroundColor Green
	Write-Host "  $code"
}
