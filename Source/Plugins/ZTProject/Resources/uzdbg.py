#!/usr/bin/env python3
"""ZT: UZDoom под отладчиком на ИИ-машине (ZT/uzdoom-plan.md §4, этап 4). Файл пишет плагин ZTProject UDB в
~/.zt/uzdbg.py (вместе с ci.sh и uzdoom.sh); зовёт его по ssh, порт отладчика забирает туннелем. Сеанс у пользователя
один, состояние — ~/.zt/dbg/state.json; экран Xvfb — с паролем (Xauthority в папке запуска). Порядок модов, папку игры и IWAD берёт из tools/ рабочей копии (ztpaths,
run_shot) — как снимки run_shot.py; экраны Xvfb — свои номера 300–999.

  uzdbg.py start [--work DIR] [--map MAP] [--size WxH] [--wad auto|yes|no] [--iwad doom2.wad] [--full-gfx]
                 [--wait S] [-- аргументы игры]
      UZDoom с модом в порядке ZeroTolerance.bat папки игры, src/ рабочей копии вместо ZeroTolerance.pk3, WAD карт
      рабочей копии (build-wad.py; auto — если wad-src новее WAD), -debug <порт> (19020 + uid − 1000; занят чужим —
      +100), на своём экране Xvfb. С --map игра ждёт на заставке (hold.cfg), пока плагин ставит точки, и грузит карту
      после «go». Прежний сеанс закрывается. Ждёт, пока порт отладчика откроется.
  uzdbg.py go --map MAP [--skill N]   отпустить удержание: загрузить карту
  uzdbg.py info [--work DIR]          src рабочей копии, порт по умолчанию, идущий сеанс
  uzdbg.py files [--work DIR]         файлы src/ (пути внутри src/)
  uzdbg.py shot                       снимок экрана игры (PNG в base64)
  uzdbg.py keys [--gap MS]            клавиши со stdin: «{DOWN}{ENTER}», «{W 800}» — держать W 800 мс, «{F1}», символы
  uzdbg.py console [--keep-open]      команда со stdin в консоль игры (~, набрать, Enter, ~)
  uzdbg.py stop                       закрыть игру и экран (вывод — в ~/.zt/dbg/last.log)
  uzdbg.py tail                       вывод игры с начала, пока сеанс жив (stdout туннеля плагина)

Ответ для плагина — строка «ZTDBG <json>» (ok, error, …); у shot — «ZTPNG <base64>», у files — «ZTFILE <путь>».
"""
import argparse
import base64
import json
import os
import re
import shutil
import signal
import struct
import subprocess
import sys
import time

HOME = os.path.expanduser("~")
DBG = os.path.join(HOME, ".zt", "dbg")
STATE = os.path.join(DBG, "state.json")
DEFAULT_WORK = os.environ.get("ZT_CHAT_DIR") or os.path.join(HOME, "projects", "ZeroTolerance")
MAP_RE = re.compile(r"^[A-Za-z0-9_]{1,8}$")

# Имена клавиш — как у плагина на ПК (Dap/GameWindow.cs) -> имена xdotool
KEYS = {"UP": "Up", "DOWN": "Down", "LEFT": "Left", "RIGHT": "Right", "ENTER": "Return", "RETURN": "Return",
        "ESC": "Escape", "ESCAPE": "Escape", "TAB": "Tab", "BACKSPACE": "BackSpace", "BS": "BackSpace",
        "SPACE": "space", "HOME": "Home", "END": "End", "PGUP": "Prior", "PGDN": "Next", "DEL": "Delete",
        "INS": "Insert", "SHIFT": "Shift_L", "CTRL": "Control_L", "ALT": "Alt_L", "GRAVE": "grave", "TILDE": "grave",
        "CONSOLE": "grave", "PAUSE": "Pause", "MINUS": "minus", "PLUS": "equal", "EQUALS": "equal",
        **{f"F{i}": f"F{i}" for i in range(1, 13)}}
CHARS = {" ": "space", "`": "grave", "~": "grave", "-": "minus", "=": "equal", "+": "equal", "[": "bracketleft",
         "]": "bracketright", ";": "semicolon", "'": "apostrophe", ",": "comma", ".": "period", "/": "slash",
         "\\": "backslash"}


def say(obj):
    print("ZTDBG " + json.dumps(obj, ensure_ascii=False), flush=True)


def fail(msg, **kw):
    say(dict(ok=False, error=msg, **kw))
    sys.exit(1)


def mod_tools(work):
    tools = os.path.join(work, "tools")
    if not os.path.isfile(os.path.join(tools, "run_shot.py")):
        fail(f"в рабочей копии {work} нет tools/run_shot.py")
    sys.path.insert(0, tools)
    import run_shot  # noqa: E402  (порядок модов, IWAD, свободный экран X)
    import ztpaths   # noqa: E402
    if not hasattr(ztpaths, "engine_paths"):
        fail("tools/ztpaths.py рабочей копии не знает UZDoom (ветка старше 0e46321) — обновите ветку")
    return ztpaths, run_shot


def read_state():
    try:
        with open(STATE, encoding="utf-8") as f:
            return json.load(f)
    except (OSError, ValueError):
        return None


def proc_start(pid):
    # время старта процесса (поле 22 /proc/<pid>/stat) — отличить наш процесс от чужого с тем же pid
    try:
        with open(f"/proc/{pid}/stat") as f:
            return f.read().rsplit(")", 1)[1].split()[19]
    except (OSError, IndexError):
        return None


def group_exists(pg):
    try:
        os.killpg(pg, 0)
        return True
    except (ProcessLookupError, PermissionError):
        return False


def session_alive(st):
    # Группа надзора ещё наша: лидер — тот же процесс (pid не переиспользован) или лидера нет, а участники группы живы
    # (pid, пока он — номер живой группы, ядро не выдаёт)
    pg = (st or {}).get("sup") or 0
    if pg <= 1:
        return False
    start = proc_start(pg)
    if start is not None:
        return start == st.get("sup_start")
    return group_exists(pg)


def listener(port):
    # Кто слушает порт: None — никто, "ours" — процесс этого пользователя (ss -p видит только свои), "other" — чужой
    r = subprocess.run(["ss", "-ltnpH"], capture_output=True, text=True)
    for line in r.stdout.splitlines():
        parts = line.split()
        if len(parts) >= 4 and parts[3].rsplit(":", 1)[-1] == str(port):
            return "ours" if "users:(" in line else "other"
    return None


def default_port():
    return 19020 + os.getuid() - 1000


def tail_of(path, n=25):
    try:
        with open(path, encoding="utf-8", errors="replace") as f:
            return f.read().splitlines()[-n:]
    except OSError:
        return []


def stop_session(child=None):
    # child — Popen надзора, если он наш потомок (start): иначе мёртвый надзор зомби держит группу живой
    st = read_state()
    if not st:
        return False
    if session_alive(st):
        pg = st["sup"]
        try:
            os.killpg(pg, signal.SIGTERM)
        except (ProcessLookupError, PermissionError):
            pass
        for _ in range(60):
            if child is not None:
                child.poll()
            if not group_exists(pg):
                break
            time.sleep(0.1)
        else:
            try:
                os.killpg(pg, signal.SIGKILL)
            except (ProcessLookupError, PermissionError):
                pass
            if child is not None:
                try:
                    child.wait(3)
                except subprocess.TimeoutExpired:
                    pass
            if st.get("display"):
                stale_display(st["display"])        # Xvfb убит без уборки — его lock и сокет
    run = st.get("run")
    if run and os.path.isdir(run):
        log = os.path.join(run, "out.log")
        if os.path.isfile(log):
            shutil.move(log, os.path.join(DBG, "last.log"))
        shutil.rmtree(run, ignore_errors=True)
    try:
        os.unlink(STATE)
    except OSError:
        pass
    return True


def need_session():
    st = read_state()
    if not st or not session_alive(st):
        fail("игры под отладчиком на машине нет — dbg_start target remote")
    if not st.get("display"):
        fail("экран игры ещё не готов")
    return st


def write_state(st):
    tmp = STATE + ".tmp"
    with open(tmp, "w", encoding="utf-8") as f:
        json.dump(st, f, ensure_ascii=False)
    os.replace(tmp, STATE)


def lock_pid(n):
    try:
        with open(f"/tmp/.X{n}-lock") as f:
            return int(f.read().strip())
    except (OSError, ValueError):
        return 0


def stale_display(n):
    # Мёртвый свой экран (Xvfb убит без уборки: lock с несуществующим pid или сокет без lock) — убрать; True — свободен
    sock, lock = f"/tmp/.X11-unix/X{n}", f"/tmp/.X{n}-lock"
    if not os.path.lexists(sock) and not os.path.lexists(lock):
        return True
    pid = lock_pid(n)
    if pid:
        try:
            os.kill(pid, 0)
            return False                              # экран живой
        except ProcessLookupError:
            pass
        except PermissionError:
            return False
    elif os.path.lexists(lock):
        return False                                  # lock пишется прямо сейчас
    paths = [x for x in (sock, lock) if os.path.lexists(x)]
    if any(os.lstat(x).st_uid != os.getuid() for x in paths):
        return False                                  # чужой (/tmp с липким битом не даст удалить)
    for x in paths:
        try:
            os.unlink(x)
        except OSError:
            return False
    return True


def displays():
    # Свой диапазон (снимки run_shot.py и проверки берут 90–199); номер подтверждает сам Xvfb (lock с его pid)
    for n in range(300, 1000):
        if stale_display(n):
            yield n


def write_xauth(path, disp, cookie):
    # Файл Xauthority с одним ключом MIT-MAGIC-COOKIE-1 (FamilyWild): к экрану игры — только с ним, не другим пользователям
    def field(b):
        return struct.pack(">H", len(b)) + b
    data = struct.pack(">H", 0xFFFF) + field(b"") + field(str(disp).encode()) + field(b"MIT-MAGIC-COOKIE-1") + field(cookie)
    fd = os.open(path, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, "wb") as f:
        f.write(data)


def newest(path):
    m = 0
    for root, _, files in os.walk(path):
        for f in files:
            try:
                m = max(m, os.path.getmtime(os.path.join(root, f)))
            except OSError:
                pass
    return m


def cmd_start(a):
    parent = os.getppid()       # сеанс ssh; плагин снял запуск (отмена, тайм-аут) — родитель сменится
    work = os.path.abspath(os.path.expanduser(a.work))
    src = os.path.join(work, "src")
    if not os.path.isdir(src):
        fail(f"нет папки {src}")
    if a.map and not MAP_RE.match(a.map):
        fail("карта — до 8 букв, цифр и _")
    ztpaths, run_shot = mod_tools(work)
    gz, exe, env = ztpaths.engine_paths("uzdoom")
    if not os.path.isfile(exe):
        fail(f"UZDoom не установлен ({exe}) — ZT → Движок → «Установить UZDoom на машину»")
    stopped = stop_session()

    # WAD карт рабочей копии
    wad = os.path.join(ztpaths.GZDOOM_DIR, "ZeroTolerance.wad")
    build = a.wad == "yes" or (a.wad == "auto" and (not os.path.isfile(wad) or
                                                    newest(os.path.join(work, "wad-src")) > os.path.getmtime(wad)))
    built = None
    if build:
        r = subprocess.run([sys.executable, "build-wad.py"], cwd=work, capture_output=True, text=True)
        if r.returncode != 0:
            fail("build-wad.py рабочей копии не собрал WAD", output=(r.stdout + r.stderr).splitlines()[-25:])
        built = wad

    port = a.port or default_port()
    for _ in range(10):
        if listener(port) is None:
            break
        port += 100                                  # занят чужим сеансом (свой закрыт выше)
    else:
        fail("нет свободного порта отладчика")

    m = re.match(r"^(\d{3,4})x(\d{3,4})$", a.size.lower())
    if not m:
        fail("size — ШxВ, например 1280x720")
    w, h = int(m.group(1)), int(m.group(2))
    os.makedirs(DBG, mode=0o700, exist_ok=True)
    run = os.path.join(DBG, "run-" + time.strftime("%Y%m%d-%H%M%S"))
    os.makedirs(run, exist_ok=True)
    try:
        sup, st = launch(a, run, src, work, gz, exe, env, wad, port, w, h, run_shot)
    except BaseException:
        shutil.rmtree(run, ignore_errors=True)       # до state.json: иначе папку никто не уберёт
        raise
    log = st["log"]

    deadline, other = time.time() + a.wait, None
    while True:
        who = listener(port)
        if who == "ours":
            break
        if who == "other":
            other = other or time.time()
            if time.time() - other > 3:
                out = tail_of(log)
                stop_session(sup)
                fail(f"порт отладчика {port} занял чужой сеанс — повторите dbg_start", output=out)
        if sup.poll() is not None:
            out = tail_of(log)
            stop_session(sup)
            fail(f"игра закрылась до открытия порта отладчика (код {sup.returncode})", output=out)
        if os.getppid() != parent:
            stop_session(sup)
            fail("запуск отменён (ssh закрыт)")
        if time.time() > deadline:
            out = tail_of(log)
            stop_session(sup)
            fail(f"порт отладчика {port} не открылся за {a.wait:.0f} с", output=out)
        time.sleep(0.5)
    try:
        with open(os.path.join(run, "display")) as f:
            st["display"] = int(f.read().strip())
    except (OSError, ValueError):
        pass
    write_state(st)
    say(dict(ok=True, port=port, pid=sup.pid, display=st.get("display"), src=src, work=work, log=log, run=run,
             map=a.map, wad_built=built, previous_closed=stopped, seconds=round(time.time() - st["started"], 1)))


def launch(a, run, src, work, gz, exe, env, wad, port, w, h, run_shot):
    log = os.path.join(run, "out.log")
    ini = os.path.join(run, "debug.ini")
    base_ini = os.path.join(gz, "uzdoom_portable.ini")
    if not os.path.isfile(base_ini):
        base_ini = os.path.join(gz, "GZDoom_portable.ini")
    if os.path.isfile(base_ini):
        shutil.copyfile(base_ini, ini)               # копия: игра пишет настройки при выходе, основа не меняется

    files = []
    for f in run_shot.load_order(gz):
        if f.lower() == "zerotolerance.pk3":
            files.append(src)                         # src/ папкой: пути точек — файлы рабочей копии
        elif f.lower() == "zerotolerance.wad":
            files.append(wad)
        else:
            files.append(f)
    if src not in files:
        files.append(src)
    args = [exe, "-noautoload", "-config", ini, "-iwad", run_shot.find_iwad(gz, a.iwad)]
    for f in files:
        args += ["-file", f]
    args += ["-debug", str(port), "+i_pauseinbackground", "0", "+vid_preferbackend", "0",   # на Xvfb — OpenGL
             "+vid_fullscreen", "0", "+win_w", str(w), "+win_h", str(h), "+win_x", "0", "+win_y", "0"]
    if not a.full_gfx:
        # без видеокарты (llvmpipe) настройки владельца (xBRZ x4, SSAO, MSAA) грузят карту десятки секунд
        args += ["+gl_texture_hqresizemode", "0", "+gl_ssao", "0", "+gl_multisample", "1", "+gl_fxaa", "0"]
    go = None
    if a.map:
        # Удержание (как на ПК, §6.2 плана): +map грузит карту до запуска отладчика движка; игра идёт на заставку и каждый
        # тик исполняет go.cfg и алиас zt_dbg_go, пока «go» не переопределит его на «map MAPxx»
        go = os.path.join(run, "go.cfg")
        hold = os.path.join(run, "hold.cfg")
        with open(hold, "w") as f:
            f.write(f'alias zt_dbg_go zt_dbg_hold\nalias zt_dbg_hold "wait 1; exec {go}; zt_dbg_go"\nwait 1; zt_dbg_hold\n')
        with open(go, "w") as f:
            f.write("alias zt_dbg_go zt_dbg_hold\n")  # пустой файл движок не исполняет (Could not exec)
        args += ["+exec", hold]
    args += a.extra[1:] if a.extra[:1] == ["--"] else a.extra

    xauth = os.path.join(run, "Xauthority")
    spec = {"args": args, "cwd": gz, "env": dict(env or os.environ), "size": [w, h], "log": log, "xauth": xauth,
            "display_file": os.path.join(run, "display")}
    spec["env"].pop("WAYLAND_DISPLAY", None)
    with open(os.path.join(run, "spec.json"), "w", encoding="utf-8") as f:
        json.dump(spec, f, ensure_ascii=False)
    with open(log, "ab") as lf:
        sup = subprocess.Popen([sys.executable, os.path.abspath(__file__), "_run", os.path.join(run, "spec.json")],
                               stdin=subprocess.DEVNULL, stdout=lf, stderr=subprocess.STDOUT, start_new_session=True)
    st = {"sup": sup.pid, "sup_start": proc_start(sup.pid), "port": port, "display": None, "xauth": xauth,
          "size": [w, h], "src": src, "work": work, "run": run, "log": log, "go": go, "map": a.map, "started": time.time()}
    write_state(st)
    return sup, st


def cmd_run(a):
    # Надзор (отдельная группа процессов): экран Xvfb + игра; после игры экран убрать
    # Номер экрана занимает сам Xvfb (lock-файл с его pid): выбор и запуск разнесены во времени — другой пользователь мог
    # успеть занять номер, тогда следующий
    with open(a.spec, encoding="utf-8") as f:
        spec = json.load(f)
    w, h = spec["size"]
    cookie = os.urandom(16)
    xvfb, disp = None, None
    for tries, n in enumerate(displays()):
        if tries >= 30:
            break
        write_xauth(spec["xauth"], n, cookie)
        p = subprocess.Popen(["Xvfb", f":{n}", "-screen", "0", f"{w}x{h}x24", "-nolisten", "tcp", "-auth", spec["xauth"]],
                             stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(100):
            if p.poll() is not None:
                break
            if lock_pid(n) == p.pid and os.path.exists(f"/tmp/.X11-unix/X{n}"):
                xvfb, disp = p, n
                break
            time.sleep(0.1)
        if xvfb:
            break
        if p.poll() is None:
            p.kill()
            p.wait()
    if not xvfb:
        print("[uzdbg] не удалось занять экран Xvfb (300–999)", flush=True)
        sys.exit(1)
    with open(spec["display_file"] + ".tmp", "w") as f:
        f.write(str(disp))
    os.replace(spec["display_file"] + ".tmp", spec["display_file"])
    env = dict(spec["env"], DISPLAY=f":{disp}", XAUTHORITY=spec["xauth"])
    sys.stdout.flush()
    game = subprocess.Popen(["stdbuf", "-oL", "-eL", *spec["args"]], cwd=spec["cwd"], env=env,
                            stdin=subprocess.DEVNULL, stdout=sys.stdout, stderr=subprocess.STDOUT)
    rc = game.wait()
    print(f"[uzdbg] игра закрылась (код {rc})", flush=True)
    xvfb.terminate()
    try:
        xvfb.wait(5)
    except subprocess.TimeoutExpired:
        xvfb.kill()


def cmd_go(a):
    if not MAP_RE.match(a.map or ""):
        fail("карта — до 8 букв, цифр и _")
    st = need_session()
    if not st.get("go"):
        fail("игра запущена без удержания")
    text = (f"skill {a.skill - 1}\n" if a.skill > 0 else "") + f'alias zt_dbg_go "map {a.map.upper()}"\n'
    tmp = st["go"] + ".new"
    with open(tmp, "w") as f:
        f.write(text)
    os.replace(tmp, st["go"])                         # игра читает go.cfg каждый тик — замена целиком
    say(dict(ok=True, map=a.map.upper()))


def cmd_info(a):
    # attach: порт — заданный, иначе идущей игры uzdbg, иначе 19020 + uid − 1000; tail — это игра uzdbg (её вывод есть)
    work = os.path.abspath(os.path.expanduser(a.work))
    st = read_state()
    alive = session_alive(st) if st else False
    if st:
        st["alive"] = alive
    port = a.port or (st["port"] if alive else default_port())
    say(dict(ok=True, work=work, src=os.path.join(work, "src"), port=port, default_port=default_port(),
             port_listening=listener(port) is not None, tail=bool(alive and st["port"] == port), session=st))


def cmd_files(a):
    src = os.path.join(os.path.abspath(os.path.expanduser(a.work)), "src")
    if not os.path.isdir(src):
        fail(f"нет папки {src}")
    for root, _, files in os.walk(src):
        for f in files:
            print("ZTFILE " + os.path.relpath(os.path.join(root, f), src).replace(os.sep, "/"))
    say(dict(ok=True))


def env_of(st):
    env = dict(os.environ, DISPLAY=f":{st['display']}")
    if st.get("xauth"):
        env["XAUTHORITY"] = st["xauth"]
    return env


def window(st):
    env = env_of(st)
    for _ in range(20):
        r = subprocess.run(["xdotool", "search", "--onlyvisible", "--class", "uzdoom"], env=env, capture_output=True, text=True)
        if r.returncode == 0 and r.stdout.split():
            return r.stdout.split()[0]
        r = subprocess.run(["xdotool", "search", "--onlyvisible", "--name", "."], env=env, capture_output=True, text=True)
        if r.returncode == 0 and r.stdout.split():
            return r.stdout.split()[0]
        time.sleep(0.25)
    fail("окна игры на экране нет (ещё грузится?)")


def xdo(st, *args):
    return subprocess.run(["xdotool", *args], env=env_of(st), capture_output=True, text=True)


def cmd_shot(a):
    st = need_session()
    w, h = st["size"]
    r = subprocess.run(["ffmpeg", "-loglevel", "error", "-f", "x11grab", "-video_size", f"{w}x{h}", "-i", f":{st['display']}",
                        "-frames:v", "1", "-f", "image2pipe", "-vcodec", "png", "-"], capture_output=True, env=env_of(st))
    if r.returncode != 0 or not r.stdout:
        fail("снимок не удался: " + r.stderr.decode("utf-8", "replace").strip())
    print("ZTPNG " + base64.b64encode(r.stdout).decode("ascii"), flush=True)
    say(dict(ok=True, size=[w, h]))


def parse_keys(spec):
    out = []
    for m in re.finditer(r"\{([^}\s]+)(?:\s+(\d+))?\}|(.)", spec, re.S):
        name = m.group(1)
        hold = min(int(m.group(2)), 10000) if m.group(2) else 0
        if name:
            if name.upper() in KEYS:
                out.append((KEYS[name.upper()], hold))
                continue
            ch = name if len(name) == 1 else None
            if ch is None:
                fail("неизвестная клавиша {" + name + "}")
        else:
            ch = m.group(3)
        if ch.isalnum() and ch.isascii():
            out.append((ch.lower(), hold))
        elif ch in CHARS:
            out.append((CHARS[ch], hold))
        else:
            fail(f"символ «{ch}» — не клавиша; текст в консоль — dbg_game_console")
    return out


def cmd_keys(a):
    st = need_session()
    keys = parse_keys(sys.stdin.read().strip("\r\n"))
    if not keys:
        fail("нет клавиш")
    total = sum(max(30, hold) + max(20, a.gap) for _, hold in keys)
    if total > 90000:
        fail(f"клавиши заняли бы {total / 1000:.0f} с — не больше 90 с за вызов")
    wid = window(st)
    xdo(st, "windowfocus", "--sync", wid)
    for k, hold in keys:
        xdo(st, "keydown", k)
        time.sleep(max(30, hold) / 1000)
        xdo(st, "keyup", k)
        time.sleep(max(20, a.gap) / 1000)
    if st.get("console_open") and any(k == "Escape" for k, _ in keys):
        st["console_open"] = False                   # Esc закрывает консоль, оставленную keep_open
        write_state(st)
    say(dict(ok=True, result=f"нажато клавиш: {len(keys)}"))


def cmd_console(a):
    st = need_session()
    text = sys.stdin.read().strip("\r\n")
    if not text:
        fail("пустая команда")
    wid = window(st)
    xdo(st, "windowfocus", "--sync", wid)
    if not st.get("console_open"):                    # оставлена открытой (keep_open) — ~ закрыл бы её
        xdo(st, "key", "grave")
        time.sleep(0.35)
    xdo(st, "type", "--delay", "15", "--", text)
    time.sleep(0.05)
    xdo(st, "key", "Return")
    if not a.keep_open:
        time.sleep(0.3)
        xdo(st, "key", "grave")
    st["console_open"] = bool(a.keep_open)
    write_state(st)
    say(dict(ok=True, result="команда отправлена в консоль"))


def cmd_stop(a):
    say(dict(ok=True, stopped=stop_session()))


def cmd_tail(a):
    st = read_state()
    if not st or not session_alive(st):
        fail("сеанса нет")
    os.execvp("tail", ["tail", f"--pid={st['sup']}", "-n", "+1", "-F", st["log"]])


def main():
    ap = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    sub = ap.add_subparsers(dest="cmd", required=True)
    p = sub.add_parser("start")
    p.add_argument("--work", default=DEFAULT_WORK)
    p.add_argument("--map", default="")
    p.add_argument("--size", default="1280x720")
    p.add_argument("--wad", choices=("auto", "yes", "no"), default="auto")
    p.add_argument("--iwad", default="doom2.wad")
    p.add_argument("--port", type=int, default=0)
    p.add_argument("--full-gfx", action="store_true")
    p.add_argument("--wait", type=float, default=240)
    p.add_argument("extra", nargs=argparse.REMAINDER)
    p = sub.add_parser("_run")
    p.add_argument("spec")
    p = sub.add_parser("go")
    p.add_argument("--map", required=True)
    p.add_argument("--skill", type=int, default=-1)
    for name in ("info", "files"):
        p = sub.add_parser(name)
        p.add_argument("--work", default=DEFAULT_WORK)
        if name == "info":
            p.add_argument("--port", type=int, default=0)
    sub.add_parser("shot")
    p = sub.add_parser("keys")
    p.add_argument("--gap", type=int, default=120)
    p = sub.add_parser("console")
    p.add_argument("--keep-open", action="store_true")
    sub.add_parser("stop")
    sub.add_parser("tail")
    a = ap.parse_args()
    {"start": cmd_start, "_run": cmd_run, "go": cmd_go, "info": cmd_info, "files": cmd_files, "shot": cmd_shot,
     "keys": cmd_keys, "console": cmd_console, "stop": cmd_stop, "tail": cmd_tail}[a.cmd](a)


if __name__ == "__main__":
    main()
