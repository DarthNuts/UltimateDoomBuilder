#!/bin/bash
# Завести дизайнера на ИИ-машине (ZT/design-setup.md). Запускает владелец под root — проще всего с ПК скриптом
# ZT/setup/Add-Designer.ps1, он сам кладёт сюда этот файл, ключ дизайнера и хук.
#   bash add-designer.sh <ключ дизайнера .pub> [ветка-основа, по умолчанию main]
# Делает: новый хук post-receive (если лежит рядом), ветку design от основы, пользователя design (вход только по
# ключу, группа zt), его папку игры для проверок (~/gzdoom — и для GZDoom, и для UZDoom), рабочую копию
# ~/projects/ZeroTolerance на ветке design с путями машины. UZDoom ставит плагин UDB дизайнера сам, в его ~/.zt/uzdoom
# (ZT/uzdoom-plan.md §3). В конце печатает код подключения для ZT-Setup дизайнера: «ZT design@<IP> <отпечаток ключа машины>».
# Повторный запуск безопасен: сделанное пропускается, новый ключ дописывается.
set -euo pipefail
KEYFILE="${1:?нужен файл ключа дизайнера .pub}"
BASE="${2:-main}"
U=design
BARE=/srv/git/ZeroTolerance.git
HERE="$(cd "$(dirname "$0")" && pwd)"
H=/home/$U

[ "$(id -u)" = 0 ] || { echo "запускать под root"; exit 1; }
KEY=$(tr -d '\r' < "$KEYFILE" | grep -m1 -E '^(ssh-ed25519|ssh-rsa|ecdsa-sha2-[a-z0-9-]+) ' || true)
[ -n "$KEY" ] || { echo "в $KEYFILE нет публичного ключа SSH (строка «ssh-ed25519 …»)"; exit 1; }

# 1) хук сборки после push — новый, из форка UDB (ZT/machine/post-receive)
if [ -f "$HERE/post-receive" ] && ! cmp -s "$HERE/post-receive" "$BARE/hooks/post-receive"; then
  install -m 755 -o root -g root "$HERE/post-receive" "$BARE/hooks/post-receive"
  echo "+ хук post-receive обновлён (сборка и проверки после push)"
fi

# 2) ветка design — от основы; создаёт её dev (права на голый репозиторий — как у обычного push)
if ! git --git-dir="$BARE" rev-parse -q --verify "refs/heads/$U" > /dev/null; then
  runuser -u dev -- git --git-dir="$BARE" branch "$U" "$BASE"
  runuser -u dev -- sh -c "date +%s > '$BARE/zt-mirror-pending'"     # зеркало опубликует ветку на GitHub
  echo "+ ветка $U создана от $BASE ($(git --git-dir="$BARE" rev-parse --short "$BASE"))"
else
  echo "= ветка $U уже есть"
fi

# 3) пользователь: вход только по ключу, без sudo, группа zt (голый репозиторий и /srv/zt/shared)
if ! id "$U" > /dev/null 2>&1; then
  adduser --disabled-password --comment "ZT designer" "$U" > /dev/null
  echo "+ пользователь $U создан"
fi
usermod -aG zt "$U"
chmod 700 "$H"
install -d -m 700 -o "$U" -g "$U" "$H/.ssh"
AK="$H/.ssh/authorized_keys"
[ -f "$AK" ] || install -m 600 -o "$U" -g "$U" /dev/null "$AK"
if grep -qxF "$KEY" "$AK"; then echo "= ключ уже добавлен"; else echo "$KEY" >> "$AK"; echo "+ ключ добавлен"; fi
chown "$U:$U" "$AK"; chmod 600 "$AK"

# 4) папка игры для проверок на машине: IWAD и сторонние pk3 — ссылками на общие, порядок загрузки и настройки — копии
#    владельца (папка снимков — своя)
G="$H/gzdoom"
install -d -m 700 -o "$U" -g "$U" "$G"
for f in /srv/zt/shared/*; do [ -e "$G/$(basename "$f")" ] || ln -s "$f" "$G/"; done
for f in ZeroTolerance.bat GZDoom_portable.ini; do
  [ -f "$G/$f" ] || install -m 644 -o "$U" -g "$U" "/home/dev/gzdoom/$f" "$G/$f"
done
sed -i "s#/home/dev/#$H/#g" "$G/GZDoom_portable.ini"
chown -h "$U:$U" "$G"/*

# 4б) программы машины для проверок и отладки в UZDoom (экран Xvfb, клавиши, снимок) — общие, ставит root
miss=""
for c in Xvfb xdotool ffmpeg ss; do command -v "$c" > /dev/null || miss="$miss $c"; done
if [ -n "$miss" ]; then
  echo "! нет программ:$miss — проверки, снимки и отладка в UZDoom на машине без них не пойдут"
  echo "  поставить: apt-get install -y xvfb xdotool ffmpeg iproute2"
else
  echo "= Xvfb, xdotool, ffmpeg на месте (проверки и отладка в UZDoom)"
fi

# 5) рабочая копия дизайнера на ветке design (её же правит его Claude) и пути машины
runuser -l "$U" -c 'bash -s' <<'EOS'
set -e
mkdir -p ~/projects ~/out
W=~/projects/ZeroTolerance
if [ ! -d "$W/.git" ]; then
  echo "+ клонирую проект в $W…"
  git clone -q --no-hardlinks /srv/git/ZeroTolerance.git "$W"
fi
cd "$W"
git fetch -q origin
[ "$(git rev-parse --abbrev-ref HEAD)" = design ] || git switch -q design
[ -f zt_paths.local.json ] || cat > zt_paths.local.json <<'EOF'
{
  "gzdoom_dir": "/home/design/gzdoom",
  "acc_dir": "/opt/zt/acc",
  "gzdoom_exe": "/usr/games/gzdoom"
}
EOF
echo "= рабочая копия: $(git status -sb | head -1)"
if python3 check-acs.py > /tmp/zt-check-acs-$$.log 2>&1; then echo "= check-acs: скрипты карт компилируются"
else echo "! check-acs не прошёл:"; tail -20 /tmp/zt-check-acs-$$.log; fi
rm -f /tmp/zt-check-acs-$$.log
EOS

# 6) код подключения для ZT-Setup дизайнера
IP="${ZT_IP:-$(hostname -I | awk '{print $1}')}"
FP=$(ssh-keygen -lf /etc/ssh/ssh_host_ed25519_key.pub | awk '{print $2}')
echo
echo "Готово. Код подключения для дизайнера (вставить в ZT-Setup):"
echo "ZT $U@$IP $FP"
