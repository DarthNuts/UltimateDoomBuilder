#!/usr/bin/env bash
# ZT: сборка и проверки ветки на ИИ-машине (ZT/workbench-plan.md §2.2, п. 5). Файл пишет плагин ZTProject UDB в ~/.zt/ci.sh.
# Зовут: хук post-receive голого репозитория после push (в фоне, с проверками) и «Получить сборку» из UDB (без проверок).
# Работает в отдельной копии ~/ci/ZeroTolerance — рабочую копию, где работает Claude, не трогает. Тот же коммит повторно
# не собирается и не проверяется (на тех же движках).
#   ci.sh <ветка> <голый репозиторий> [check] [движки]
# Движки проверки ZScript (ZT/uzdoom-plan.md §3): gzdoom | uzdoom | gzdoom,uzdoom; без аргумента — выбор пользователя в UDB
# (~/.zt/engine: «uzdoom» или «uzdoom both»), иначе GZDoom. UZDoom ставится сам (~/.zt/uzdoom.sh install).
# Итог — в ~/ci/out/<ветка>/: ZeroTolerance.wad и .pk3, build.txt (собранный коммит), checked.txt (проверенный и движки),
# status («running|built|checking|ok|fail <коммит> <время> [движки]»), check.txt (ошибки), build.log, check.log.
# Вывод для плагина: «ZTBUILD <sha256> <размер> <путь>» по файлу, «ZTCOMMIT <коммит> <тема>», «ZTSTATUS <состояние>».
set -uo pipefail
B="$1"; BARE="$2"; MODE="${3:-}"; ENGINES="${4:-}"
if [ -z "$ENGINES" ] && [ -f "$HOME/.zt/engine" ]; then
  read -r E1 E2 < "$HOME/.zt/engine" || true
  case "${E1:-}" in gzdoom|uzdoom) ENGINES="$E1" ;; esac
  [ "${E2:-}" = both ] && ENGINES="gzdoom,uzdoom"
fi
case "$ENGINES" in gzdoom|uzdoom|gzdoom,uzdoom) ;; uzdoom,gzdoom) ENGINES="gzdoom,uzdoom" ;; *) ENGINES=gzdoom ;; esac
# Копия и вывод — свои у каждого голого репозитория (у проекта — ~/ci/ZeroTolerance и ~/ci/out/<ветка>)
NAME=$(basename "$BARE" .git)
C="$HOME/ci/$NAME"; OUT="$HOME/ci/out/$B"
[ "$NAME" = ZeroTolerance ] || OUT="$HOME/ci/out-$NAME/$B"
mkdir -p "$HOME/ci" "$OUT"
status() { echo "$1 $2 $(date +%s) ${3:-}" > "$OUT/status.tmp" && mv -f "$OUT/status.tmp" "$OUT/status"; }
exec 9>"$HOME/ci/.lock"; flock 9

set -e
[ -d "$C/.git" ] || git clone -q "$BARE" "$C"
cd "$C"
git fetch -q origin
git checkout -q -f --detach "origin/$B"
git clean -q -fdx -e zt_paths.local.json
COMMIT="$(git rev-parse HEAD)"
set +e

# Пути сборки: игра — папка вывода ветки (gzdoom_exe, acc и прочее — как у рабочей копии пользователя)
python3 - "$OUT" <<'PY'
import json, os, sys
src = os.path.expanduser('~/projects/ZeroTolerance/zt_paths.local.json')
d = json.load(open(src, encoding='utf-8')) if os.path.exists(src) else {'acc_dir': '/opt/zt/acc'}
d['gzdoom_dir'] = sys.argv[1]
json.dump(d, open('zt_paths.local.json', 'w', encoding='utf-8'), indent=2)
PY

if [ "$(head -1 "$OUT/build.txt" 2>/dev/null)" != "$COMMIT" ] || [ ! -f "$OUT/ZeroTolerance.wad" ] || [ ! -f "$OUT/ZeroTolerance.pk3" ]; then
  status running "$COMMIT"
  rm -f "$OUT/build.txt" "$OUT/checked.txt" "$OUT/check.txt"
  if ! { python3 build-wad.py && python3 build.py; } > "$OUT/build.log" 2>&1; then
    { echo "сборка не удалась:"; grep -iE "error|ошибк|traceback" "$OUT/build.log" | head -30; } > "$OUT/check.txt"
    [ "$(wc -l < "$OUT/check.txt")" -gt 1 ] || tail -30 "$OUT/build.log" >> "$OUT/check.txt"
    status fail "$COMMIT"
    cat "$OUT/check.txt" >&2
    echo "ZTSTATUS fail"
    exit 1
  fi
  echo "$COMMIT" > "$OUT/build.txt"
  status built "$COMMIT"
fi

if [ "$MODE" = check ] && [ "$(head -1 "$OUT/checked.txt" 2>/dev/null)" != "$COMMIT $ENGINES" ]; then
  status checking "$COMMIT"
  # Полный набор модов игры: сторонние файлы — ссылками из ~/gzdoom, наши WAD и pk3 — только что собранные (папка общая
  # для обоих движков: порядок модов один)
  for f in "$HOME"/gzdoom/*; do
    n=$(basename "$f")
    case "$n" in ZeroTolerance.wad|ZeroTolerance.pk3|*.log|*.ini) continue ;; esac
    [ -e "$OUT/$n" ] || ln -s "$f" "$OUT/$n"
  done
  (
    python3 tools/extra.py check || exit 1
    ok=0
    for E in ${ENGINES//,/ }; do
      echo "===== ZTENGINE $E ====="
      if [ "$E" = uzdoom ] && ! bash "$HOME/.zt/uzdoom.sh" install; then
        echo "UZDoom на машину не установлен (~/.zt/uzdoom.sh install) — проверка на нём не прошла"
        ok=1; continue
      fi
      # check-zscript.py старой ветки не знает движков — тогда проверка на GZDoom (строка ZTRAN — на чём проверено)
      python3 - "$E" "$ENGINES" <<'PY' || ok=1
import importlib.util, inspect, sys
spec = importlib.util.spec_from_file_location("check_zscript", "check-zscript.py")
m = importlib.util.module_from_spec(spec)
spec.loader.exec_module(m)
engine = sys.argv[1]
if "engine" in inspect.signature(m.run_native).parameters:
    print("ZTRAN " + engine, flush=True)
    sys.exit(m.run_native("doom2.wad", engine=engine))     # без повторной сборки pk3: он уже собран из этого коммита
if engine != "gzdoom":
    if "gzdoom" in sys.argv[2].split(","):
        print("check-zscript.py этой ветки не умеет " + engine + " — проверено только на GZDoom", flush=True)
        sys.exit(0)
    print("check-zscript.py этой ветки не умеет " + engine + " — проверка на GZDoom", flush=True)
print("ZTRAN gzdoom", flush=True)
sys.exit(m.run_native("doom2.wad"))
PY
    done
    exit $ok
  ) > "$OUT/check.log" 2>&1
  rc=$?
  CHECKED=$(grep -o '^ZTRAN [a-z]*' "$OUT/check.log" | cut -d' ' -f2 | sort -u | paste -sd, -)
  if [ $rc -eq 0 ]; then
    echo "$COMMIT $ENGINES" > "$OUT/checked.txt"
    rm -f "$OUT/check.txt"
    status ok "$COMMIT" "$CHECKED"
  else
    { echo "проверка не пройдена:"
      grep -vE '^(ZTUZDOOM|ZTRAN) ' "$OUT/check.log" |
        grep -iE -A3 "ztengine|script error|execution could not continue|fatal error|failed|error|не установлен" |
        sed -E 's/^===== ZTENGINE gzdoom =====$/[GZDoom]/; s/^===== ZTENGINE uzdoom =====$/[UZDoom]/' | head -40
    } > "$OUT/check.txt"
    status fail "$COMMIT" "$CHECKED"
  fi
fi

# Этот коммит уже собран и проверен раньше — тот же итог с новым временем: его ждёт плагин после push
if [ "$MODE" = check ]; then status "$(cut -d' ' -f1 "$OUT/status")" "$COMMIT" "$(cut -d' ' -f4 "$OUT/status")"; fi

for f in ZeroTolerance.wad ZeroTolerance.pk3; do
  echo "ZTBUILD $(sha256sum "$OUT/$f" | cut -d' ' -f1) $(stat -c %s "$OUT/$f") $OUT/$f"
done
echo "ZTCOMMIT $(git log -1 --format='%h %s')"
echo "ZTSTATUS $(cut -d' ' -f1 "$OUT/status")"
