#!/usr/bin/env bash
# ZT: UZDoom на ИИ-машине у своего пользователя (ZT/uzdoom-plan.md §3, решение 3). Файл пишет плагин ZTProject UDB в
# ~/.zt/uzdoom.sh (вместе с ~/.zt/ci.sh). Root не нужен: AppImage распаковывается (libfuse2 на машине нет).
#   uzdoom.sh install   — поставить UZDoom $VER в ~/.zt/uzdoom/$VER (скачать с GitHub-релиза, сверить sha256, распаковать),
#                         ссылка ~/.zt/uzdoom/current; уже стоит — ничего не делает
#   uzdoom.sh status    — что стоит
# Вывод для плагина: «ZTUZDOOM <версия> <AppRun>» или «ZTUZDOOM нет». Запуск движка — только через AppRun (иначе
# «Cannot find uzdoom.pk3»), на Xvfb — с +vid_preferbackend 0 (OpenGL на llvmpipe).
set -euo pipefail
VER=5.0.3
SHA=9c5166febc09cbf80c24612a78829037c953f38c4d986e36f8475ddd507e0228
SIZE=34560504
URL="https://github.com/UZDoom/UZDoom/releases/download/$VER/Linux-UZDoom-Release-x86_64.AppImage"
BASE="$HOME/.zt/uzdoom"
D="$BASE/$VER"
RUN="$D/squashfs-root/AppRun"

case "${1:-status}" in
  install)
    mkdir -p "$BASE"
    exec 8>"$BASE/.lock"; flock 8      # установка из «Отправить» и из меню одновременно — по очереди
    if [ ! -x "$RUN" ]; then
      rm -rf "$D.tmp"; mkdir -p "$D.tmp"
      curl -fsSL --retry 3 -m 600 -o "$D.tmp/uzdoom.AppImage" "$URL"
      [ "$(stat -c %s "$D.tmp/uzdoom.AppImage")" = "$SIZE" ] || { echo "UZDoom: размер AppImage не совпал" >&2; exit 1; }
      echo "$SHA  $D.tmp/uzdoom.AppImage" | sha256sum -c --quiet - || { echo "UZDoom: sha256 AppImage не совпал" >&2; exit 1; }
      chmod +x "$D.tmp/uzdoom.AppImage"
      (cd "$D.tmp" && ./uzdoom.AppImage --appimage-extract > /dev/null)
      rm -f "$D.tmp/uzdoom.AppImage"
      [ -x "$D.tmp/squashfs-root/AppRun" ] || { echo "UZDoom: в AppImage нет AppRun" >&2; exit 1; }
      rm -rf "$D"; mv "$D.tmp" "$D"
    fi
    ln -sfn "$VER" "$BASE/current"
    echo "ZTUZDOOM $VER $BASE/current/squashfs-root/AppRun"
    ;;
  status)
    if [ -x "$BASE/current/squashfs-root/AppRun" ]; then
      echo "ZTUZDOOM $(basename "$(readlink -f "$BASE/current")") $BASE/current/squashfs-root/AppRun"
    else
      echo "ZTUZDOOM нет"
    fi
    ;;
  *) echo "uzdoom.sh install | status" >&2; exit 2 ;;
esac
