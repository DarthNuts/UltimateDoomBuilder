#region ================== Namespaces

using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using CodeImp.DoomBuilder.ZTProject.Dap;

#endregion

namespace CodeImp.DoomBuilder.ZTProject.Mcp
{
	// Инструменты отладки ZScript в UZDoom (ZT/uzdoom-plan.md §4.2). Все — в своём потоке: запросы к движку не держат
	// интерфейс UDB. Пути — проекта (src/zscript/ZTDoors.zs), строки — с 1.
	internal sealed partial class McpTools
	{
		private void Dbg(string name, bool writes, string description, Dictionary<string, object> schema, Func<Dictionary<string, object>, ToolResult> run)
		{
			tools.Add(new Tool { Name = name, Description = description, Schema = schema, Writes = writes, OwnThread = true, Run = run });
		}

		private void RegisterDebug()
		{
			Dbg("dbg_start", true,
			    "Отладка ZScript в UZDoom. target local (по умолчанию) — на этом ПК: UZDoom с модом в порядке ZeroTolerance.bat, src/ " +
			    "клона проекта на ПК вместо pk3, открытая в UDB карта проекта (со скомпилированными скриптами) или map, -debug, окно " +
			    "игры на экране пользователя. target remote — на ИИ-машине: src/ и WAD карт рабочей копии пользователя машины " +
			    "(~/projects/ZeroTolerance — то, что правит Claude там, с незакоммиченными правками; WAD — build-wad.py, если wad-src " +
			    "новее), свой экран Xvfb, порт — туннелем ssh; запуск ~15–60 с, UZDoom ставится сам при первом запуске. " +
			    "attach: подключиться к уже идущей игре (local — vm_debug или -debug, порт 19021; remote — к игре прежнего dbg_start " +
			    "или -debug на машине). Прежний сеанс закрывается. Точки (breakpoints, functions) лучше задать здесь: игра ждёт на " +
			    "заставке, пока они ставятся, и только потом грузит карту — срабатывают и точки в WorldLoaded/старте карты (остановки " +
			    "в коде заставки пропускаются сами). Точки сохраняются между запусками. Игра не встаёт на паузу без фокуса. " +
			    "Движок без JIT: ZScript медленнее. Дальше: dbg_wait → dbg_stack / dbg_vars / dbg_eval → dbg_step / dbg_continue.",
			    Schema("mode", "string", "launch | attach",
			           "map", "string", "карта (по умолчанию — открытая в UDB карта проекта)",
			           "skill", "integer", "сложность, с 1 (как -skill)",
			           "breakpoints", "object[]", "точки: [{\"file\": \"src/zscript/ZTLifts.zs\", \"lines\": [162], \"condition\": \"i == 0\"}] (заменяют точки этих файлов)",
			           "functions", "string[]", "точки на функциях: [\"ZTDoorSectors.Tick\"] (заменяют прежние)",
			           "exceptions", "boolean", "останавливаться на ошибках VM (по умолчанию да)",
			           "clear_breakpoints", "boolean", "сначала убрать все сохранённые точки",
			           "args", "string[]", "доп. аргументы игры, например [\"+give\", \"all\"]",
			           "port", "integer", "attach: порт отладчика",
			           "fullscreen", "boolean", "launch: полный экран (по умолчанию окно)",
			           "backend", "string", "local launch: opengl (по умолчанию — окно снимается и под другими окнами) | vulkan | ini",
			           "target", "string", "local (этот ПК; по умолчанию) | remote (ИИ-машина; по умолчанию из чата UDB — там local только с «Разрешить» человека в UDB)",
			           "wad", "string", "remote launch: WAD карт рабочей копии — auto (собрать, если wad-src новее; по умолчанию) | yes | no",
			           "full_gfx", "boolean", "remote launch: графика из ini владельца (по умолчанию облегчённая — без видеокарты карта грузится быстрее)"),
			    a =>
			    {
				    bool chat = McpTools.FromChat;
				    string target = (Str(a, "target") ?? (chat ? "remote" : "local")).ToLowerInvariant();
				    if(target != "local" && target != "remote") return ToolResult.Error("target — local или remote");
				    string map = Str(a, "map");
				    if(map != null && !System.Text.RegularExpressions.Regex.IsMatch(map, "^[A-Za-z0-9_]{1,8}$")) return ToolResult.Error("map — до 8 букв, цифр и _");
				    BuilderPlug.DebugStartOptions o = new BuilderPlug.DebugStartOptions
				    {
					    Mode = (Str(a, "mode") ?? "launch").ToLowerInvariant(), Map = Str(a, "map"), Skill = Int(a, "skill", -1),
					    Port = Int(a, "port", 0), Fullscreen = Bool(a, "fullscreen", false),
					    Backend = (Str(a, "backend") ?? "opengl").ToLowerInvariant(), Args = Strs(a, "args") ?? new List<string>(),
					    Target = target, Wad = (Str(a, "wad") ?? "auto").ToLowerInvariant(), FullGfx = Bool(a, "full_gfx", false)
				    };
				    if(target == "remote") o.WaitMs = 240000;
				    if(o.Wad != "auto" && o.Wad != "yes" && o.Wad != "no") return ToolResult.Error("wad — auto, yes или no");
				    if(o.Args.Any(x => x.Any(char.IsControl))) return ToolResult.Error("args: управляющие символы нельзя");
				    if(o.Mode != "launch" && o.Mode != "attach") return ToolResult.Error("mode — launch или attach");
				    if(o.Backend != "opengl" && o.Backend != "vulkan" && o.Backend != "ini") return ToolResult.Error("backend — opengl, vulkan или ini");
				    if(chat && target == "local")
				    {
					    // Claude из чата живёт на машине; игра на ПК человека — только с его согласия (план uzdoom §5)
					    string what = o.Mode == "attach" ? "подключиться отладчиком к идущей игре UZDoom"
					                                     : "запустить UZDoom под отладчиком, карта " + (o.Map ?? "— открытая в UDB");
					    if(o.Args.Count > 0) what += "\nаргументы игры: " + string.Join(" ", o.Args);
					    string denied = plug.AskHuman("ZT: игра под отладчиком", "ИИ из чата хочет на этом ПК:", what,
					                                  "Обычно отладка из чата идёт на ИИ-машине (target remote).");
					    if(denied != null) return ToolResult.Error(denied + " — игра на этом ПК не запущена; отладка на машине — target remote");
				    }
				    return ToolResult.Json(plug.WithDebugLock(() =>
				    {
					    BreakpointStore store = plug.Breakpoints;
					    lock(store)
					    {
						    if(Bool(a, "clear_breakpoints", false)) { store.Lines.Clear(); store.Functions.Clear(); }
						    StoreBreakpoints(a, store, target == "remote");
					    }
					    return plug.DebugStart(o);
				    }));
			    });

			Dbg("dbg_breakpoints", true,
			    "Точки останова отладки: file + lines (или breakpoints с условиями) — заменить точки файла (пустой список — убрать); " +
			    "functions — точки на функциях; exceptions — на ошибках VM; clear_all — убрать все. Без аргументов — список. Точки " +
			    "хранятся в UDB между запусками; в идущем сеансе применяются сразу (verified — движок нашёл код на строке).",
			    Schema("file", "string", "файл проекта: src/zscript/ZTDoors.zs",
			           "lines", "integer[]", "строки",
			           "breakpoints", "object[]", "[{\"line\": 120, \"condition\": \"mo.health < 10 && i == 0\", \"hit_condition\": \">=3\", \"log\": \"hp={mo.health}\"}] — условия, счётчик и журнал считает плагин: операнды — имя/цепочка полей или литерал, == != ~== < <= > >=, !, &&, ||; hit — N/>=N/>N/==N/%N; log — строка в dbg_output с {выражение}, без остановки",
			           "functions", "string[]", "функции: [\"ZTDoorSectors.Tick\"]",
			           "exceptions", "boolean", "останавливаться на ошибках VM",
			           "clear_all", "boolean", "убрать все точки"),
			    a => plug.WithDebugLock(() =>
			    {
				    BreakpointStore store = plug.Breakpoints;
				    DebugSession s = plug.CurrentDebug;
				    if(s != null && s.Ended) s = null;
				    List<object> applied = new List<object>();
				    if(Bool(a, "clear_all", false))
				    {
					    List<string> files = store.Lines.Keys.ToList();
					    store.Lines.Clear();
					    store.Functions.Clear();
					    if(s != null)
					    {
						    foreach(string f in files) s.SetFileBreakpoints(s.ToEngine(f), new List<BreakpointSpec>());
						    s.SetFunctionBreakpoints(new List<string>());
					    }
				    }
				    string file = Str(a, "file");
				    if(file != null)
				    {
					    string key = DebugSession.ProjectKey(Validator(s).ToEngine(file));
					    List<BreakpointSpec> bps = Specs(a);
					    if(bps.Count > 0) store.Lines[key] = bps;
					    else store.Lines.Remove(key);
					    if(s != null) applied.AddRange(s.SetFileBreakpoints(s.ToEngine(key), bps));
				    }
				    List<string> funcs = Strs(a, "functions");
				    if(funcs != null)
				    {
					    store.Functions.Clear();
					    store.Functions.AddRange(funcs);
					    if(s != null) applied.AddRange(s.SetFunctionBreakpoints(funcs));
				    }
				    if(Arg(a, "exceptions") != null)
				    {
					    store.Exceptions = Bool(a, "exceptions", true);
					    if(s != null) s.SetExceptions(store.Exceptions);
				    }
				    Dictionary<string, object> r = StoreJson(store);
				    r["session"] = s != null ? "точки применены в идущем сеансе" : "сеанса нет — точки отправятся при dbg_start";
				    if(applied.Count > 0) r["applied"] = applied;
				    return ToolResult.Json(r);
			    }));

			Dbg("dbg_status", false,
			    "Состояние отладки: сеанс (launch/attach, порт, игра), остановлено ли и где, точки, строк вывода, опция клавиш.",
			    Schema(), a =>
			    {
				    DebugSession s = plug.CurrentDebug;
				    Dictionary<string, object> r = new Dictionary<string, object>
				    {
					    { "game_keys", BuilderPlug.GameKeysMode }, { "breakpoints", StoreJson(plug.Breakpoints) }
				    };
				    if(s == null) { r["session"] = null; return ToolResult.Json(r); }
				    r["session"] = SessionJson(s);
				    if(s.Stopped) r["stopped"] = Location(s, 5);
				    return ToolResult.Json(r);
			    });

			Dbg("dbg_wait", false,
			    "Ждать остановки игры на точке (или на ошибке VM, pause), конца сеанса или строки вывода с output_contains. Уже " +
			    "остановлена — ответ сразу. В ответе — причина, верх стека в путях проекта, новый вывод игры.",
			    Schema("timeout_ms", "integer", "сколько ждать, по умолчанию 30000 (до 600000)",
			           "output_contains", "string", "ещё ждать строки вывода с этой подстрокой"),
			    a =>
			    {
				    DebugSession s = plug.NeedDebug();
				    int from = s.OutputCount, found;
				    string result = s.Wait(-1, Str(a, "output_contains"), from, Math.Min(600000, Math.Max(0, Int(a, "timeout_ms", 30000))), out found);
				    Dictionary<string, object> r = new Dictionary<string, object> { { "result", result } };
				    if(result == "stopped") r["stopped"] = Location(s, 5);
				    if(result == "ended") r["ended"] = s.EndReason;
				    if(found >= 0) r["found"] = new Dictionary<string, object> { { "n", found }, { "text", s.OutputRange(found, 1).FirstOrDefault() } };
				    r["output"] = s.OutputRange(Math.Max(from, s.OutputCount - 20), 20);
				    r["output_lines"] = s.OutputCount;
				    return ToolResult.Json(r);
			    });

			Dbg("dbg_continue", true, "Продолжить игру после остановки.", Schema(), a =>
			{
				DebugSession s = plug.NeedDebug();
				int tid = s.ThreadId();
				int seq = s.Resumed();
				try { s.Req("continue", new Dictionary<string, object> { { "threadId", tid } }); }
				catch(Exception) { s.ResumeFailed(seq); throw; }
				return ToolResult.Text("продолжено; следующая остановка — dbg_wait");
			});

			Dbg("dbg_pause", true, "Остановить игру там, где она сейчас (следующая инструкция ZScript).",
			    Schema("timeout_ms", "integer", "сколько ждать остановки, по умолчанию 5000"), a =>
			{
				DebugSession s = plug.NeedDebug();
				int seq = s.StopSeq, found;
				s.Req("pause", new Dictionary<string, object> { { "threadId", s.ThreadId() } });
				string result = s.Wait(seq, null, 0, Int(a, "timeout_ms", 5000), out found);
				if(result != "stopped") return ToolResult.Json(new Dictionary<string, object> { { "result", result }, { "note", "пауза запрошена; ZScript сейчас, видимо, не выполняется — dbg_wait" } });
				return ToolResult.Json(new Dictionary<string, object> { { "result", result }, { "stopped", Location(s, 5) } });
			});

			Dbg("dbg_step", true, "Шаг после остановки: over (следующая строка), in (внутрь вызова), out (из функции). Ответ — новое место.",
			    Schema("kind", "string", "over | in | out (по умолчанию over)",
			           "timeout_ms", "integer", "сколько ждать остановки, по умолчанию 15000"), a =>
			{
				DebugSession s = plug.NeedDebug();
				if(!s.Stopped) return ToolResult.Error("игра не остановлена — dbg_wait или dbg_pause");
				string kind = (Str(a, "kind") ?? "over").ToLowerInvariant();
				string cmd = kind == "in" ? "stepIn" : kind == "out" ? "stepOut" : kind == "over" ? "next" : null;
				if(cmd == null) return ToolResult.Error("kind — over, in или out");
				int tid = s.ThreadId();
				int seq = s.Resumed(), found;
				try { s.Req(cmd, new Dictionary<string, object> { { "threadId", tid } }); }
				catch(Exception) { s.ResumeFailed(seq); throw; }
				string result = s.Wait(seq, null, 0, Int(a, "timeout_ms", 15000), out found);
				Dictionary<string, object> r = new Dictionary<string, object> { { "result", result } };
				if(result == "stopped") r["stopped"] = Location(s, 3);
				else if(result == "timeout") r["note"] = "шаг не остановился — игра идёт (выход из ZScript в движок); dbg_wait или dbg_pause";
				return ToolResult.Json(r);
			});

			Dbg("dbg_stack", false, "Стек остановленной игры: кадры (frame 0 — верхний), функция, файл проекта, строка.",
			    Schema("levels", "integer", "сколько кадров, по умолчанию 20"), a =>
			{
				DebugSession s = NeedStopped();
				return ToolResult.Json(new Dictionary<string, object> { { "frames", s.Stack(Math.Max(1, Int(a, "levels", 20))) } });
			});

			Dbg("dbg_vars", false,
			    "Переменные кадра остановленной игры: scope (Local — по умолчанию, Global, CVars, Registers), depth — сколько уровней " +
			    "раскрыть (поля объектов, элементы массивов), ref — раскрыть значение по ссылке из прошлого ответа.",
			    Schema("frame", "integer", "кадр (0 — верхний)",
			           "scope", "string", "область: Local | Global | CVars | Registers",
			           "ref", "integer", "ссылка (ref) из прошлого ответа",
			           "depth", "integer", "глубина, по умолчанию 1 (до 4)",
			           "limit", "integer", "сколько значений всего, по умолчанию 200"), a =>
			{
				DebugSession s = NeedStopped();
				int depth = Math.Max(1, Math.Min(4, Int(a, "depth", 1))), limit = Math.Max(1, Math.Min(5000, Int(a, "limit", 200)));
				int reference = Int(a, "ref", 0);
				if(reference > 0) return ToolResult.Json(new Dictionary<string, object> { { "ref", reference }, { "variables", s.Variables(reference, depth, ref limit) } });
				int frameid = s.FrameId(Int(a, "frame", 0));
				List<Dictionary<string, object>> scopes = s.Scopes(frameid);
				string want = Str(a, "scope") ?? "Local";
				Dictionary<string, object> sc = scopes.FirstOrDefault(x => Convert.ToString(DebugSession.Get(x, "name")).StartsWith(want, StringComparison.OrdinalIgnoreCase));
				if(sc == null) return ToolResult.Error("нет области «" + want + "»; есть: " + string.Join(", ", scopes.Select(x => DebugSession.Get(x, "name"))));
				int vr = Convert.ToInt32(DebugSession.Get(sc, "variablesReference"), CultureInfo.InvariantCulture);
				return ToolResult.Json(new Dictionary<string, object>
				{
					{ "scope", DebugSession.Get(sc, "name") }, { "scopes", scopes.Select(x => DebugSession.Get(x, "name")).ToList() },
					{ "variables", s.Variables(vr, depth, ref limit) }
				});
			});

			Dbg("dbg_eval", false,
			    "Значение выражения в кадре остановленной игры: имя или цепочка полей (mo.health, self.armLift, mo.player.ReadyWeapon). " +
			    "Индексы (a[i]) движок не вычисляет — массив через dbg_vars (ref).",
			    Schema("expression!", "string", "выражение", "frame", "integer", "кадр (0 — верхний)"), a =>
			{
				DebugSession s = NeedStopped();
				string expr = Str(a, "expression");
				try { return ToolResult.Json(s.Evaluate(expr, s.FrameId(Int(a, "frame", 0)))); }
				catch(DapException ex)
				{
					return ToolResult.Error(ex.Message + (expr.Contains("[") ? " — индексы не вычисляются: возьмите массив (dbg_eval без индекса → ref) и dbg_vars с ref" : ""));
				}
			});

			Dbg("dbg_output", false,
			    "Вывод консоли игры (stdout запущенной нами игры или события отладчика при attach): с номера since, хвост tail или " +
			    "строки с подстрокой contains.",
			    Schema("since", "integer", "с какой строки", "tail", "integer", "последние N строк (по умолчанию 50)",
			           "contains", "string", "только строки с подстрокой", "limit", "integer", "не больше строк, по умолчанию 200"), a =>
			{
				DebugSession s = plug.NeedDebug();
				int total = s.OutputCount, limit = Math.Max(1, Math.Min(2000, Int(a, "limit", 200)));
				int from = Arg(a, "since") != null ? Int(a, "since", 0) : Math.Max(0, total - Int(a, "tail", 50));
				string contains = Str(a, "contains");
				List<object> lines = string.IsNullOrEmpty(contains)
					? s.OutputRange(from, limit).Select((t, i) => (object)new Dictionary<string, object> { { "n", from + i }, { "text", t } }).ToList()
					: s.FindOutput(from, contains, limit).Select(kv => (object)new Dictionary<string, object> { { "n", kv.Key }, { "text", kv.Value } }).ToList();
				return ToolResult.Json(new Dictionary<string, object> { { "lines", lines }, { "total", total } });
			});

			Dbg("dbg_sources", false,
			    "Загруженные движком ресурсы (модули) и исходники ZScript/DECORATE в путях проекта — проверить, что src/ проекта " +
			    "загружен и пути переводятся.",
			    Schema("filter", "string", "подстрока пути", "limit", "integer", "сколько исходников, по умолчанию 100"), a =>
			{
				DebugSession s = plug.NeedDebug();
				string filter = Str(a, "filter");
				int limit = Math.Max(1, Int(a, "limit", 100));
				List<string> src = DebugSession.Dicts(DebugSession.Get(DapClient.Body(s.Req("loadedSources", null, 30000)), "sources"))
					.Select(x => s.FromEngine(x)).Where(p => p != null && (string.IsNullOrEmpty(filter) || p.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0))
					.ToList();
				return ToolResult.Json(new Dictionary<string, object>
				{
					{ "src_module", s.Archive }, { "src_loaded", s.SrcLoaded },
					{ "modules", s.Modules.Select(m => (object)new Dictionary<string, object> { { "name", DebugSession.Get(m, "name") }, { "path", DebugSession.Get(m, "path") } }).ToList() },
					{ "sources_total", src.Count }, { "sources", src.Take(limit).Cast<object>().ToList() }
				});
			});

			Dbg("dbg_stop", true, "Закончить отладку: отключиться; запущенную нами игру закрыть (keep_game — оставить).",
			    Schema("keep_game", "boolean", "оставить игру открытой"), a => ToolResult.Text(plug.DebugStop(Bool(a, "keep_game", false))));

			Dbg("dbg_game_screenshot", false,
			    "Снимок игры UZDoom (PNG). На этом ПК — окно игры: PrintWindow (OpenGL — и под другими окнами; Vulkan — только если " +
			    "окно игры впереди и не перекрыто: тогда копия его места на экране; чужие окна пользователя не снимаются). На машине " +
			    "(target remote) — экран Xvfb игры; на точке — последний кадр.",
			    Schema("save_to", "string", "сохранить PNG (временная папка или ZTWorkbench)"), a =>
			{
				string how;
				DebugSession rs = plug.CurrentDebug;
				byte[] png;
				if(rs != null && !rs.Ended && rs.Target == "remote") { png = BuilderPlug.RemoteShot(rs); how = "экран Xvfb игры на машине"; }
				else png = GameWindow.Capture(plug.GameWindowHandle(), out how);
				ToolResult r = new ToolResult();
				string path = Str(a, "save_to");
				if(!string.IsNullOrEmpty(path)) { File.WriteAllBytes(SafeOut(path), png); r.Content.Add(ToolResult.TextItem("сохранено: " + path)); }
				r.Content.Add(ToolResult.TextItem("снято: " + how));
				r.Content.Add(new Dictionary<string, object> { { "type", "image" }, { "mimeType", "image/png" }, { "data", Convert.ToBase64String(png) } });
				return r;
			});

			Dbg("dbg_game_keys", true,
			    "Нажать клавиши в игре UZDoom: «{DOWN}{ENTER}», «{W 800}» — держать W 800 мс, «{F1}», простые символы — клавишами. " +
			    "На этом ПК окно игры выходит вперёд, по опции пользователя «Клавиши в игре на этом ПК» (по умолчанию — спросить " +
			    "окном в UDB). На машине (target remote) — в экран Xvfb игры, без вопросов. Пока игра стоит на точке — отказ.",
			    Schema("keys!", "string", "клавиши", "gap_ms", "integer", "пауза между клавишами, по умолчанию 120"), a =>
			{
				string keys = Plain(Str(a, "keys"), 500, "keys");
				NotStopped();
				DebugSession rs = plug.CurrentDebug;
				if(rs != null && !rs.Ended && rs.Target == "remote") return ToolResult.Text(BuilderPlug.RemoteKeys(rs, keys, Int(a, "gap_ms", 120)));
				plug.GameWindowHandle();
				string denied = plug.AskGameKeys("нажать клавиши: " + keys);
				if(denied != null) return ToolResult.Error(denied);
				NotStopped();
				return ToolResult.Text(GameWindow.Press(plug.GameWindowHandle(), keys, Int(a, "gap_ms", 120)));
			});

			Dbg("dbg_game_console", true,
			    "Команда в консоль UZDoom (открыть консоль ~, набрать, Enter, закрыть): на этом ПК — по той же опции, что " +
			    "dbg_game_keys; на машине (target remote) — без вопросов. Открытое меню (PDA, главное) консоль не пускает — сначала " +
			    "dbg_game_keys «{ESC}»; заставка в начале карты (брифинг, пока оружие не в руках) тоже забирает ввод. В ответе — " +
			    "новый вывод игры и echoed: дошла ли команда (эхо «]команда» в выводе); echoed false — консоль не открылась, " +
			    "буквы могли уйти в игру как клавиши.",
			    Schema("command!", "string", "команда, например «give all» или «map MAP02»",
			           "keep_open", "boolean", "не закрывать консоль"), a =>
			{
				string cmd = Plain(Str(a, "command"), 300, "command");
				NotStopped();
				DebugSession rs = plug.CurrentDebug;
				if(rs != null && !rs.Ended && rs.Target == "remote")
				{
					int rfrom = rs.OutputCount;
					string rr = BuilderPlug.RemoteConsole(rs, cmd, !Bool(a, "keep_open", false));
					return ToolResult.Json(ConsoleResult(rs, rfrom, cmd, rr));
				}
				plug.GameWindowHandle();
				string denied = plug.AskGameKeys("ввести в консоль: " + cmd);
				if(denied != null) return ToolResult.Error(denied);
				NotStopped();
				DebugSession s = plug.CurrentDebug;
				int from = s != null ? s.OutputCount : 0;
				string r = GameWindow.Console(plug.GameWindowHandle(), cmd, !Bool(a, "keep_open", false));
				if(s == null) return ToolResult.Json(new Dictionary<string, object> { { "result", r } });
				return ToolResult.Json(ConsoleResult(s, from, cmd, r));
			});
		}

		#region ================== Helpers

		// Ответ dbg_game_console: консоль печатает введённую команду строкой «]команда» — по ней видно, дошла ли она.
		// Ввод может забрать игра (меню, PDA, заставка в начале карты): тогда первая ~ теряется, буквы уходят в игру,
		// а последняя ~ консоль открывает — снаружи «отправлено», а команды не было
		private static Dictionary<string, object> ConsoleResult(DebugSession s, int from, string cmd, string result)
		{
			Dictionary<string, object> d = new Dictionary<string, object> { { "result", result } };
			if(!s.GameOutput)
			{
				Thread.Sleep(800);
				d["output"] = s.OutputRange(from, 40);
				return d;
			}
			string echo = "]" + cmd.Trim();
			DateTime end = DateTime.UtcNow.AddMilliseconds(3000);
			bool echoed = false;
			while(true)
			{
				echoed = s.OutputRange(from, 400).Any(l => l.TrimEnd().EndsWith(echo, StringComparison.Ordinal));
				if(echoed || DateTime.UtcNow > end) break;
				Thread.Sleep(100);
			}
			if(echoed) Thread.Sleep(500);        // вывод самой команды идёт следом за эхом
			d["output"] = s.OutputRange(from, 40);
			d["echoed"] = echoed;
			if(!echoed)
				d["warning"] = "эха команды в выводе игры нет — консоль, похоже, не открылась (ввод забрала игра: меню, PDA, " +
				               "заставка), набранные буквы могли уйти в игру как клавиши, а консоль теперь может быть открыта. " +
				               "dbg_game_screenshot; открыта — dbg_game_keys «{ESC}», затем повторить";
			return d;
		}

		// Текст для клавиш и консоли: без управляющих символов (человек видит в окне вопроса ровно то, что уйдёт в игру)
		private static string Plain(string s, int max, string name)
		{
			if(string.IsNullOrEmpty(s)) throw new ArgumentException(name + " пусто");
			if(s.Length > max) throw new ArgumentException(name + " — не длиннее " + max + " символов");
			if(s.Any(char.IsControl)) throw new ArgumentException(name + ": управляющие символы (перевод строки и т. п.) нельзя");
			return s;
		}

		// Игра стоит на точке — нажатия теряются (движок разбирает сообщения окна, но не ввод): сначала dbg_continue
		private void NotStopped()
		{
			DebugSession s = plug.CurrentDebug;
			if(s != null && !s.Ended && s.Stopped) throw new InvalidOperationException("игра стоит на точке — клавиши не дойдут; сначала dbg_continue");
		}

		private DebugSession NeedStopped()
		{
			DebugSession s = plug.NeedDebug();
			if(s.Ended) throw new InvalidOperationException("сеанс закончен: " + s.EndReason);
			if(!s.Stopped) throw new InvalidOperationException("игра не остановлена — dbg_wait (точка) или dbg_pause");
			return s;
		}

		// Для проверки путей без сеанса — папка src/ проекта
		private DebugSession Validator(DebugSession s)
		{
			if(s != null) return s;
			string dir = plug.ProjectDirForMcp;
			if(!ProjectMap.IsProjectDir(dir)) throw new InvalidOperationException("папка проекта не выбрана");
			return new DebugSession("local", "none", 0, Path.Combine(dir, "src"));
		}

		private static List<BreakpointSpec> Specs(Dictionary<string, object> a)
		{
			List<BreakpointSpec> list = new List<BreakpointSpec>();
			IEnumerable objs = Arg(a, "breakpoints") as IEnumerable;
			if(objs != null && !(objs is string))
				foreach(Dictionary<string, object> b in objs.OfType<Dictionary<string, object>>())
					list.Add(new BreakpointSpec
					{
						Line = Int(b, "line", 0), Condition = Str(b, "condition"), HitCondition = Str(b, "hit_condition"), LogMessage = Str(b, "log")
					});
			string cond = Str(a, "condition");
			foreach(int l in Ints(a, "lines")) list.Add(new BreakpointSpec { Line = l, Condition = cond });
			if(list.Any(b => b.Line <= 0)) throw new ArgumentException("строки точек — с 1");
			return list;
		}

		// breakpoints у dbg_start: [{file, lines | line, condition}] — в хранилище. lenient (remote): файла нет в клоне на ПК —
		// путь как есть (он может быть только в рабочей копии на машине; не найдётся и там — замечание в ответе dbg_start)
		private void StoreBreakpoints(Dictionary<string, object> a, BreakpointStore store, bool lenient)
		{
			IEnumerable objs = Arg(a, "breakpoints") as IEnumerable;
			if(objs != null && !(objs is string))
			{
				DebugSession v = Validator(null);
				// несколько записей одного файла — вместе (заменяют прежние точки этого файла)
				Dictionary<string, List<BreakpointSpec>> files = new Dictionary<string, List<BreakpointSpec>>(StringComparer.OrdinalIgnoreCase);
				foreach(Dictionary<string, object> b in objs.OfType<Dictionary<string, object>>())
				{
					string key = KeyOf(v, Str(b, "file"), lenient);
					List<int> lines = Ints(b, "lines");
					if(Arg(b, "line") != null) lines.Add(Int(b, "line", 0));
					List<BreakpointSpec> specs = lines.Select(l => new BreakpointSpec { Line = l, Condition = Str(b, "condition"), HitCondition = Str(b, "hit_condition"), LogMessage = Str(b, "log") }).ToList();
					if(specs.Any(x => x.Line <= 0)) throw new ArgumentException("строки точек — с 1");
					List<BreakpointSpec> all;
					if(!files.TryGetValue(key, out all)) files[key] = all = new List<BreakpointSpec>();
					all.RemoveAll(x => specs.Any(y => y.Line == x.Line));
					all.AddRange(specs);
				}
				foreach(KeyValuePair<string, List<BreakpointSpec>> kv in files)
					if(kv.Value.Count > 0) store.Lines[kv.Key] = kv.Value.OrderBy(x => x.Line).ToList(); else store.Lines.Remove(kv.Key);
			}
			List<string> funcs = Strs(a, "functions");
			if(funcs != null) { store.Functions.Clear(); store.Functions.AddRange(funcs); }
			if(Arg(a, "exceptions") != null) store.Exceptions = Bool(a, "exceptions", true);
		}

		private static string KeyOf(DebugSession v, string file, bool lenient)
		{
			try { return DebugSession.ProjectKey(v.ToEngine(file)); }
			catch(ArgumentException)
			{
				if(!lenient || string.IsNullOrEmpty(file)) throw;
				string f = file.Replace('\\', '/').TrimStart('/');
				if(f.StartsWith("src/", StringComparison.OrdinalIgnoreCase)) f = f.Substring(4);
				if(Path.IsPathRooted(file) || f.Split('/').Contains("..") || f.Length == 0) throw;
				return DebugSession.ProjectKey(f);
			}
		}

		private static Dictionary<string, object> StoreJson(BreakpointStore store)
		{
			lock(store) return new Dictionary<string, object>
			{
				{ "lines", store.Lines.Select(kv => (object)new Dictionary<string, object>
					{
						{ "file", kv.Key }, { "lines", kv.Value.Select(b => (object)b.Line).ToList() },
						{ "conditions", kv.Value.Where(b => !string.IsNullOrEmpty(b.Condition)).Select(b => (object)(b.Line + ": " + b.Condition)).ToList() },
						{ "hit_conditions", kv.Value.Where(b => !string.IsNullOrEmpty(b.HitCondition)).Select(b => (object)(b.Line + ": " + b.HitCondition)).ToList() },
						{ "logs", kv.Value.Where(b => !string.IsNullOrEmpty(b.LogMessage)).Select(b => (object)(b.Line + ": " + b.LogMessage)).ToList() }
					}).ToList() },
				{ "functions", store.Functions.Cast<object>().ToList() }, { "exceptions", store.Exceptions }
			};
		}

		private static Dictionary<string, object> SessionJson(DebugSession s)
		{
			Dictionary<string, object> d = new Dictionary<string, object>
			{
				{ "target", s.Target }, { "mode", s.Mode }, { "port", s.Port }, { "src_module", s.Archive },
				{ "started", s.Started.ToString("HH:mm:ss", CultureInfo.InvariantCulture) },
				{ "state", s.Ended ? "ended" : s.Stopped ? "stopped" : "running" }, { "output_lines", s.OutputCount }
			};
			if(s.Ended) d["ended"] = s.EndReason;
			if(s.TitleStopsSkipped > 0) d["title_stops_skipped"] = s.TitleStopsSkipped;
			if(s.ConditionStopsSkipped > 0) d["condition_stops_skipped"] = s.ConditionStopsSkipped;
			if(s.LogPointsWritten > 0) d["log_points_written"] = s.LogPointsWritten;
			if(s.Game != null)
			{
				d["map"] = s.MapName;
				try { d["pid"] = s.Game.Id; d["game_running"] = !s.Game.HasExited; } catch(Exception) { }
			}
			if(s.Target == "remote")
			{
				if(s.MapName != null) d["map"] = s.MapName;
				d["tunnel"] = "127.0.0.1:" + s.LocalPort;
				try { d["tunnel_alive"] = s.Tunnel != null && !s.Tunnel.HasExited; } catch(Exception) { }
			}
			return d;
		}

		// Где остановились: причина и верх стека
		private static Dictionary<string, object> Location(DebugSession s, int levels)
		{
			Dictionary<string, object> body = s.StopBody ?? new Dictionary<string, object>();
			Dictionary<string, object> d = new Dictionary<string, object> { { "reason", DebugSession.Get(body, "reason") } };
			foreach(string k in new[] { "description", "text", "condition_error", "hit" })
				if(DebugSession.Get(body, k) != null) d[k] = DebugSession.Get(body, k);
			try
			{
				List<Dictionary<string, object>> frames = s.Stack(levels);
				d["frames"] = frames;
				if(frames.Count > 0)
					try { d["map"] = Convert.ToString(s.Evaluate("level.MapName", Convert.ToInt32(frames[0]["id"], CultureInfo.InvariantCulture))["result"]).Trim('"'); }
					catch(Exception) { }
			}
			catch(Exception ex) { d["frames_error"] = ex.Message; }
			return d;
		}

		#endregion
	}
}
