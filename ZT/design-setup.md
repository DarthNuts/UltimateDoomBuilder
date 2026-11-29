# Развёртывание ZT Workbench у дизайнера (ветка `design`)

Ручная настройка этапа 5 [плана](workbench-plan.md): окна «Подключить проект» (§2.4) пока нет. Итог:
- у дизайнера на ПК — UDB форка с плагином ZT и клон проекта на ветке `design`;
- на ИИ-машине — свой пользователь `design`: рабочая копия, сборка и проверки после «Отправить», свой Claude под своей
  подпиской.

Обмен идёт через голый репозиторий машины по SSH-ключу дизайнера, аккаунт GitHub для этого не нужен.

**Обозначения:**
- `<IP>` — адрес ИИ-машины, его даёт владелец;
- `<имя>` — пользователь Windows дизайнера;
- `C:\ZT\` — папка для всего; можно другую, но без пробелов и кириллицы.

**Кто делает и в каком порядке:** **Д** — дизайнер, **В** — владелец. Шаги идут по порядку: 1 → 2 → 3 → 4.

## 1. Д: ключ SSH

```powershell
ssh-keygen -t ed25519 -C "zt-design" -f $env:USERPROFILE\.ssh\zt_design
```

- **Пароль ключа — пустой** (дважды Enter). Плагин запускает ssh без окна, и ввести пароль ему негде.
- Владельцу отправить только `zt_design.pub`. Закрытый `zt_design` не отдавать никому.

## 2. В: машина и сборка UDB

Административные шаги — под `root`:
```powershell
ssh -i $env:USERPROFILE\.ssh\zt_vm root@<IP>
```

### 2.1 Хук сборки после push (один раз)

На сервере стоит прежний `post-receive`, без сборки. Новый — в [machine/post-receive](machine/post-receive) форка. С ПК:
```powershell
scp -i $env:USERPROFILE\.ssh\zt_vm C:\Users\Ser\source\repos\UltimateDoomBuilder\ZT\machine\post-receive root@<IP>:/tmp/post-receive
ssh -i $env:USERPROFILE\.ssh\zt_vm root@<IP> "install -m 755 /tmp/post-receive /srv/git/ZeroTolerance.git/hooks/post-receive && rm /tmp/post-receive"
```
- **Проверка:** `grep -c ci.sh /srv/git/ZeroTolerance.git/hooks/post-receive` выводит не 0.
- **Без нового хука** после «Отправить» сборку всё равно запускает плагин. Но push, который Claude делает с машины, тогда
  не собирается.

### 2.2 Ветка `design`

Рекомендую создавать её от `main`, а `main` перед этим обновить слиянием `dev` → `main` (сказать своему Claude «слей dev
в main»). Тогда дизайнер начинает с проверенного. Под `dev`:
```bash
cd ~/projects/ZeroTolerance && git fetch origin && git push origin refs/remotes/origin/main:refs/heads/design
```
Ничего больше настраивать не нужно:
- `design` уже есть в `/etc/zt-mirror.conf`, зеркало само опубликует ветку на GitHub;
- права веток для пользователя `design` хук `pre-receive` уже проверяет.

### 2.3 Пользователь `design`

С ПК положить ключ дизайнера на машину:
```powershell
scp -i $env:USERPROFILE\.ssh\zt_vm <папка>\zt_design.pub root@<IP>:/tmp/zt_design.pub
```
Под `root`:
```bash
adduser --disabled-password --gecos "" design      # вход только по ключу, sudo нет
usermod -aG zt design                              # голый репозиторий и /srv/zt/shared
chmod 700 /home/design
install -d -m 700 -o design -g design /home/design/.ssh
install -m 600 -o design -g design /tmp/zt_design.pub /home/design/.ssh/authorized_keys && rm /tmp/zt_design.pub

# Папка игры для проверок на машине: IWAD и сторонние pk3 — ссылками на общие, порядок загрузки и настройки — копии владельца
install -d -m 700 -o design -g design /home/design/gzdoom
ln -s /srv/zt/shared/* /home/design/gzdoom/ && chown -h design:design /home/design/gzdoom/*
install -m 644 -o design -g design /home/dev/gzdoom/ZeroTolerance.bat /home/dev/gzdoom/GZDoom_portable.ini /home/design/gzdoom/
sed -i 's#/home/dev/#/home/design/#g' /home/design/gzdoom/GZDoom_portable.ini   # папка снимков

ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub   # отпечаток машины — передать дизайнеру для шага 3.2
```

### 2.4 Рабочая копия `design` на машине

Под `root` выполнить `su - design`, дальше от имени дизайнера:
```bash
git config --global user.name "<имя дизайнера на GitHub>"
git config --global user.email "<id>+<логин>@users.noreply.github.com"
mkdir -p ~/projects ~/out
git clone -q /srv/git/ZeroTolerance.git ~/projects/ZeroTolerance
cd ~/projects/ZeroTolerance && git switch design
cat > zt_paths.local.json <<'EOF'
{
  "gzdoom_dir": "/home/design/gzdoom",
  "acc_dir": "/opt/zt/acc",
  "gzdoom_exe": "/usr/games/gzdoom"
}
EOF
python3 tools/ztpaths.py && python3 check-acs.py && git status -sb
exit
```

- **Адрес автора** — noreply-адрес дизайнера с GitHub (Settings → Emails, «Keep my email addresses private»). Его же
  дизайнер ставит в клоне на ПК (шаг 3.4).
- **Проверка:**
  - `check-acs.py` — все скрипты компилируются;
  - `git status -sb` — `## design...origin/design`.
- **Не нужно дизайнеру:**
  - ROM и `hess_hd` — они нужны только для `tools/zmap` и HD-моделей;
  - Python-пакеты — сборке и проверкам хватает стандартной библиотеки.

### 2.5 Сборка UDB для дизайнера

Отдавать только сборку, которую владелец уже проверил на себе.
1. Закрыть UDB.
2. В корне форка запустить полную сборку с архивом (~5 мин):
   ```powershell
   .\zt-build.ps1
   ```
   Получится `GIT_Build\UltimateDoomBuilder-ZT-r<ревизия>-zt-workbench-x64.zip` (~16 МБ: UDB, плагины,
   `Tools\ZTMapMerge`).
3. Передать архив дизайнеру любым способом.

Если у дизайнера нет папки игры с файлами из `ZeroTolerance.bat`, собрать их в архив:
```powershell
$g = "C:\Users\Ser\source\repos\GZDoomZeroTolerance\gzdoom"
$f = "ZeroTolerance.bat", "ZeroTolerance Freedoom.bat", "laser-sight-v0.6.pk3", "ZFootSteps.pk3", "LastWeapon.pk3", "StatusReportBigFont.pk3", "DAMAGEFX.wad", "aim_assist_0.8.1.pk3"
Compress-Archive -Path ($f | ForEach-Object { Join-Path $g $_ }) -DestinationPath "$env:USERPROFILE\Desktop\zt-game-files.zip" -Force
```
IWAD не передавать: у дизайнера свой `doom2.wad` (или `freedoom2.wad` и `ZeroTolerance Freedoom.bat`).

## 3. Д: ПК

### 3.1 Программы

| Что | Зачем | Проверка (PowerShell) |
|---|---|---|
| Windows 10/11 x64, видеокарта с OpenGL 3.2 | UDB | — |
| .NET Framework 4.7.2 или новее | UDB | уже есть в Windows 10 (с 1803) и 11 |
| [Git for Windows](https://git-scm.com/download/win), `git` в PATH (по умолчанию так и ставится) | «Отправить» / «Получить» | `git --version` |
| [.NET 10 Runtime](https://dotnet.microsoft.com/download/dotnet/10.0) — пункт «.NET Runtime» | слияние карт (ZTMapMerge) | `dotnet --list-runtimes` — есть строка `Microsoft.NETCore.App 10.` |
| Клиент OpenSSH — встроен в Windows; если нет: Параметры → Система → Дополнительные компоненты → «Клиент OpenSSH» | git и чат | `ssh -V` |
| GZDoom g4.14.0, как у владельца ([релизы](https://github.com/ZDoom/gzdoom/releases)) | игра, тест карты, проверка скриптов | `gzdoom.exe` в папке игры |

Без .NET 10 «Получить» ломается, когда карту меняли с обеих сторон: git не находит `dotnet` для драйвера слияния.

### 3.2 Первый вход на машину

```powershell
ssh -i $env:USERPROFILE\.ssh\zt_design design@<IP>
```

- На вопрос о ключе машины сверить отпечаток с тем, что дал владелец (шаг 2.3), и ответить `yes`.
- Этот шаг обязателен: плагин и git работают с `BatchMode=yes` и к незнакомому серверу не подключатся.

### 3.3 Свой Claude на машине

В той же SSH-сессии:
```bash
curl -fsSL https://claude.ai/install.sh | bash
~/.local/bin/claude
```
1. Войти **своей** подпиской (Pro, Max или место в Team) по ссылке из терминала.
2. Выйти: `/exit`.

Чего не делать:
- не входить подпиской владельца;
- не задавать `ANTHROPIC_API_KEY` в профиле: в режиме `-p`, на котором работает чат, ключ перебивает подписку.

Эта установка Claude Code обновляется сама.

Правила своего Claude — файл `~/.claude/CLAUDE.md`. Рекомендация владельца (решение 11 плана, §15) — коммит и отправка
после каждого выполненного запроса, тогда дизайнеру хватает кнопки «Получить»:
```bash
cat > ~/.claude/CLAUDE.md <<'EOF'
# Правила
- Рабочая копия — ~/projects/ZeroTolerance, ветка design. В main и dev не писать (хук всё равно отклонит).
- Запрос выполнен и файлы проекта изменены — коммит с сообщением по-русски и сразу git push origin design:
  дизайнер заберёт правку кнопкой «Получить» в UDB.
- Историю не переписывать: без --force, без rebase отправленного, ветки не удалять.
- Файлы не для проекта (картинки, отчёты) — в ~/out.
EOF
exit
```

### 3.4 Клон проекта на ПК

```powershell
$key = "C:/Users/<имя>/.ssh/zt_design"
git clone -c core.autocrlf=false -c "core.sshCommand=ssh -i $key -o BatchMode=yes" design@<IP>:/srv/git/ZeroTolerance.git C:\ZT\ZeroTolerance
cd C:\ZT\ZeroTolerance
git switch design
git config user.name "<имя на GitHub>"
git config user.email "<id>+<логин>@users.noreply.github.com"
git status -sb
```

- **Путь к ключу — полный, с прямыми слешами.** Ту же команду ssh берёт чат, а переменные вроде `$HOME` в ней не
  раскрываются.
- **`core.autocrlf=false` обязателен.** Без него git переведёт `TEXTMAP` и скрипты в CRLF.
- **Объём:** около 650 МБ по сети.
- **Проверка:** `git status -sb` выводит `## design...origin/design`.

### 3.5 Папка игры

`C:\ZT\gzdoom` (или своя). В ней должны лежать:
- GZDoom g4.14.0;
- `ZeroTolerance.bat` и сторонние файлы из него: `laser-sight-v0.6.pk3`, `ZFootSteps.pk3`, `LastWeapon.pk3`,
  `StatusReportBigFont.pk3`, `DAMAGEFX.wad`, `aim_assist_0.8.1.pk3` (архив от владельца, шаг 2.5);
- свой `doom2.wad`.

`ZeroTolerance.wad` и `ZeroTolerance.pk3` придут через «Получить сборку» (шаг 3.8).

### 3.6 UDB

1. Разблокировать скачанный архив, иначе Windows может не дать загрузить плагины:
   ```powershell
   Unblock-File <папка>\UltimateDoomBuilder-ZT-r<ревизия>-zt-workbench-x64.zip
   ```
2. Распаковать в `C:\ZT\UDB`.
3. Запустить `Builder.exe`.

Если на ПК уже стоит обычный UDB, настройки у них общие — `%LOCALAPPDATA%\Doom Builder\UDBuilder.cfg`. Отдельные
настройки — запуск `Builder.exe -portable`: тогда `UDBuilder.cfg` лежит рядом с `Builder.exe`.

### 3.7 Игровая конфигурация

Tools → Game Configurations… → `GZDoom: Doom 2 (UDMF)`.

**Вкладка Resources.** Все файлы — из папки игры, по порядку, как у владельца:
1. `gzdoom.pk3` — с галочкой «Exclude this resource from testing parameters»;
2. `laser-sight-v0.6.pk3`;
3. `LastWeapon.pk3`;
4. `StatusReportBigFont.pk3`;
5. `DAMAGEFX.wad`;
6. `ZFootSteps.pk3`;
7. `doom2.wad`;
8. `ZeroTolerance.pk3` — добавить после шага 3.8, сейчас его ещё нет.

У карт проекта плагин сам ставит `src/` клона вместо `ZeroTolerance.pk3` (ZT → «Ресурсы из src/», включено по
умолчанию).

**Вкладка Testing:**
- Application — `gzdoom.exe` из папки игры;
- Parameters — `-iwad "%WP" -skill "%S" -file "%AP" "%F" +map %L %NM`.

### 3.8 Плагин ZT

1. **ZT → «Папка проекта…»** → `C:\ZT\ZeroTolerance`. В строке состояния появится ветка `design`.
2. **Порт чата.** Закрыть UDB. В `UDBuilder.cfg` (шаг 3.6), в блоке `ztproject { … }`, добавить строку
   `chatport = 47392;` и сохранить. Запустить UDB.
   Зачем: чат открывает обратный порт на `127.0.0.1` машины, а у владельца это 47391. С тем же портом чат дизайнера не
   запустится, пока открыт чат владельца («remote port forwarding failed»).
3. **ZT → «Получить сборку (WAD и pk3 с машины)»**, на вопрос о папке — указать папку игры.
   - Машина соберёт ветку `design`, в первый раз — несколько минут.
   - Плагин скачает в папку игры WAD (23 МБ) и pk3 (484 МБ, около 6 минут).
   - Затем добавить `ZeroTolerance.pk3` в ресурсы (шаг 3.7).
4. **ZT → «Открыть карту проекта…»** → MAP01. В первый раз откроется окно параметров карты: конфигурация
   `GZDoom: Doom 2 (UDMF)`, ресурсы — из конфигурации. Дальше карта открывается сразу.
5. **ZT → «Чат с Claude»** → «Новый чат».
   - Режим — «Принимать правки» (стоит по умолчанию).
   - «Без вопросов» не включать.

Дальше всё работает так же, как у владельца: «Отправить», «Получить», тест карты, проверки, чат — см.
[README.md](README.md).

## 4. Приёмка (критерий этапа 5)

| # | Кто | Что сделать | Ожидается |
|---|---|---|---|
| 1 | Д | `ssh -i $env:USERPROFILE\.ssh\zt_design design@<IP> "git -C ~/projects/ZeroTolerance status -sb"` | `## design...origin/design` |
| 2 | Д | открыть MAP01 в UDB | карта и текстуры мода видны, в строке состояния — `design` |
| 3 | Д | в клоне: `git push origin HEAD:refs/heads/zt-rights-test` | «Отклонено: пользователю design можно писать только в design и design-*» |
| 4 | Д | мелкая правка MAP01, Ctrl+S, «Отправить» | коммит ушёл; в чате — «проверки пройдены» (или ошибки с файлом и строкой) |
| 5 | В | на машине: `git log -1 --format="%an %s" origin/design` | имя дизайнера; ветка `design` есть и на GitHub |
| 6 | Д | в чате: «какая у тебя ветка и последний коммит?» | `design` и коммит из п. 4 |
| 7 | Д | в чате: попросить мелкую правку в MAP01, затем «Получить» | правка Claude пришла, карта перечитана на месте (Ctrl+Z возвращает) |
| 8 | Д | F9 или ZT → «Тест карты в игре» | игра стартует на MAP01 |
| 9 | В | влить в `design` правку из `main` (своему Claude: «влей main в design и отправь»); Д — «Получить» | правка пришла перемоткой |

Пункт 9 владелец пока делает сам: автоматической синхронизации `main` → `design` ещё нет (§6).

## 5. Обновление UDB у дизайнера

1. Владелец собирает новый архив (шаг 2.5) — только после проверки на себе.
2. Дизайнер закрывает UDB и распаковывает архив поверх `C:\ZT\UDB`.

Настройки (`UDBuilder.cfg`, папка проекта, порт чата) при этом остаются. Если UDB переехал в другую папку, плагин сам
перепишет путь драйвера слияния при следующем «Получить».

## 6. Чего пока нет

- **Окно «Подключить проект» (§2.4).** Поэтому эта инструкция — ручная.
- **Git в комплекте с UDB** (MinGit, §2.4). Пока Git for Windows ставится отдельно.
- **Порт чата у второго пользователя** выбирается вручную (`chatport`, шаг 3.8).
- **Синхронизация `main` → `design` хуком (§2.1).** Пока `main` в `design` вливает владелец.
- **«Без вопросов» не скрыт.** Этот режим виден и у дизайнера, после подтверждения окном. Решение плана — дизайнеру его
  не давать, а плагин пока не прячет.
- **Подсказка Claude в чате** называет собеседника «владельцем проекта».
- **Временные ветки `design-merge-*`** после «Попросить ИИ свести» дизайнер удалить не может: хук запрещает удаление
  веток. Их чистит владелец.
- **Проверки проекта §12 на машине после push.** Пока они идут только в UDB перед «Отправить».

## 7. Если не работает

| Признак | Причина и что делать |
|---|---|
| `Permission denied (publickey)` | Ключа нет в `/home/design/.ssh/authorized_keys` (шаг 2.3) или в `core.sshCommand` клона неверный путь к ключу |
| `Host key verification failed` | Не было первого входа вручную (шаг 3.2) |
| В чате «на машине не найден Claude Code» | Не выполнен шаг 3.3 (`~/.local/bin/claude`) |
| В чате «Not logged in» | Войти: `ssh … design@<IP>`, `~/.local/bin/claude`, `/login` |
| Чат не стартует: `remote port forwarding failed for listen port 47391` | Не задан `chatport` (шаг 3.8) |
| «Отклонено: пользователю design можно писать только в design и design-*» | Клон не на той ветке: `git -C C:\ZT\ZeroTolerance switch design` |
| «Получить»: ошибка драйвера слияния или `dotnet` не найден | Поставить .NET 10 Runtime (шаг 3.1); проверить `git -C C:\ZT\ZeroTolerance config --get merge.udmf.driver` |
| В UDB нет текстур и спрайтов мода | Ресурсы конфигурации (шаг 3.7) или выключено ZT → «Ресурсы из src/» |
| После «Отправить» в чате — «проверка не пройдена» | Подробности на машине: `~/ci/out/design/check.txt` и `check.log` |
