#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using CodeImp.DoomBuilder.Windows;
using CodeImp.DoomBuilder.ZTProject.Dap;
using CodeImp.DoomBuilder.ZTProject.Mcp;

#endregion

namespace CodeImp.DoomBuilder.ZTProject
{
	// Отладка ZScript в UZDoom на этом ПК (ZT/uzdoom-plan.md §4, этап 3; на ИИ-машине — BuilderPlug.DebugRemote.cs, этап 4):
	// DAP-клиент плагина, инструменты MCP dbg_*.
	// launch — UZDoom с модом в порядке ZeroTolerance.bat, src/ рабочей копии вместо pk3, открытая карта проекта (как у
	// «Тест карты»), -debug <порт>; attach — к уже запущенной игре с отладчиком (vm_debug или -debug). Точки — в путях
	// проекта (src/...), живут между запусками. Клавиши и консоль в окне игры — по опции «Клавиши в игре на этом ПК»
	// (решение 8: Разрешено / Запрещено / Спрашивать, по умолчанию — спрашивать); снимок окна — всегда.
	public partial class BuilderPlug
	{
		#region ================== Variables

		internal const int DEBUG_PORT = 19021;
		private static readonly string[] KEYMODES = { "allow", "deny", "ask" };
		private static readonly string[] KEYTITLES = { "Разрешено", "Запрещено", "Спрашивать" };

		private readonly object dbglock = new object();
		private volatile DebugSession dbg;
		private readonly BreakpointStore bpstore = new BreakpointStore();
		private ToolStripMenuItem debugmenu, dbgstatemenu, dbgstopmenu;
		private readonly List<ToolStripMenuItem> keymenus = new List<ToolStripMenuItem>();
		private ToolStripStatusLabel dbglabel;
		private ToolStripSeparator dbgseparator;
		private volatile string dbgwhere = "";
		private volatile bool dbgcancel;                 // «Остановить» во время dbg_start: запуск бросить
		private volatile Process dbgstartproc;           // ssh запуска на машине — снять при отмене

		#endregion

		#region ================== Interface

		// «Клавиши в игре на этом ПК»: allow / deny / ask
		internal static string GameKeysMode
		{
			get
			{
				string m = General.Settings.ReadPluginSetting("ztgamekeys", "ask");
				return KEYMODES.Contains(m) ? m : "ask";
			}
			set { General.Settings.WritePluginSetting("ztgamekeys", value); }
		}

		private void InitDebug()
		{
			debugmenu = new ToolStripMenuItem("Отладка ZScript (UZDoom)");
			dbgstatemenu = new ToolStripMenuItem("Сеанса нет") { Enabled = false };
			// Не в потоке интерфейса: DebugStart держит dbglock и ждёт интерфейс (PlanLaunch), остановка ждёт игру до 8 с
			dbgstopmenu = new ToolStripMenuItem("Остановить отладку", null, (s, a) => Task.Run(() =>
			{
				string r = DebugStop(false);
				Ui(() => General.Interface.DisplayStatus(StatusType.Info, "ZT: " + r));
			}));
			debugmenu.DropDownItems.Add(dbgstatemenu);
			debugmenu.DropDownItems.Add(dbgstopmenu);
			debugmenu.DropDownItems.Add(new ToolStripSeparator());
			ToolStripMenuItem keys = new ToolStripMenuItem("Клавиши в игре на этом ПК")
			{
				ToolTipText = "Может ли ИИ (MCP dbg_game_keys, dbg_game_console) нажимать клавиши и вводить команды в окне UZDoom на этом ПК.\n" +
				              "Снимок окна игры разрешён всегда. Игра на машине — без ограничений."
			};
			for(int i = 0; i < KEYMODES.Length; i++)
			{
				string mode = KEYMODES[i];
				ToolStripMenuItem it = new ToolStripMenuItem(KEYTITLES[i], null, (s, a) => { GameKeysMode = mode; General.SaveSettings(); UpdateDebugUi(); }) { Tag = mode };
				keymenus.Add(it);
				keys.DropDownItems.Add(it);
			}
			debugmenu.DropDownItems.Add(keys);
			// После «Движок: X»
			int idx = enginemenu != null ? menu.DropDownItems.IndexOf(enginemenu) : -1;
			menu.DropDownItems.Insert(idx >= 0 ? idx + 1 : menu.DropDownItems.Count, debugmenu);

			dbglabel = new ToolStripStatusLabel { Margin = new Padding(4, 3, 4, 2), Visible = false };
			dbgseparator = new ToolStripSeparator { Visible = false };
			General.MainWindow.AddStatusItem(dbglabel);
			General.MainWindow.AddStatusItem(dbgseparator);
			UpdateDebugUi();
		}

		private void DisposeDebug()
		{
			DebugSession s = dbg;
			dbg = null;
			if(s != null)
			{
				bool remote = s.Target == "remote";
				try { s.Disconnect(s.Game != null || (remote && s.Mode == "launch")); } catch(Exception) { }
				KillGame(s);
				// игру на машине — закрыть (иначе она висела бы там до следующего запуска); UDB ждёт не дольше 8 с
				if(remote) Task.Run(() => RemoteCleanup(s, s.Mode == "launch")).Wait(8000);
			}
			if(dbglabel != null) General.MainWindow.RemoveStatusItem(dbglabel);
			if(dbgseparator != null) General.MainWindow.RemoveStatusItem(dbgseparator);
		}

		private void UpdateDebugUi()
		{
			DebugSession s = dbg;
			string state = DebugStateText(s);
			if(dbgstatemenu != null) dbgstatemenu.Text = s == null ? "Сеанса нет" : "Сеанс: " + state;
			if(dbgstopmenu != null) dbgstopmenu.Enabled = s != null;
			string km = GameKeysMode;
			foreach(ToolStripMenuItem it in keymenus) it.Checked = (string)it.Tag == km;
			if(dbglabel != null)
			{
				bool on = s != null && !s.Ended;
				dbglabel.Visible = on;
				dbgseparator.Visible = on;
				if(on)
				{
					bool remote = s.Target == "remote";
					dbglabel.Text = (remote ? "Отладка (машина): " : "Отладка: ") + state;
					dbglabel.ToolTipText = "ZT: отладка ZScript в UZDoom " + (remote ? "на ИИ-машине" : "на этом ПК") + " (" + s.Mode + ", порт " + s.Port +
					                       (remote ? ", туннель 127.0.0.1:" + s.LocalPort : "") + ")\nостановить — ZT → Отладка ZScript";
				}
			}
		}

		private string DebugStateText(DebugSession s)
		{
			if(s == null) return "нет";
			if(s.Ended) return "закончен (" + s.EndReason + ")";
			if(s.Stopped) return "остановлено" + (dbgwhere.Length > 0 ? " " + dbgwhere : "");
			return "идёт";
		}

		// Состояние сеанса поменялось (поток чтения DAP): место остановки — отдельным запросом, не в потоке чтения
		private int dbgchangeseq;

		private void DebugChanged(DebugSession s)
		{
			int my = Interlocked.Increment(ref dbgchangeseq);
			Task.Run(() =>
			{
				string where = "";
				if(s.Stopped)
				{
					try
					{
						Dictionary<string, object> top = s.Stack(1).FirstOrDefault();
						if(top != null) where = Path.GetFileName(Convert.ToString(top["file"])) + ":" + top["line"];
					}
					catch(Exception) { }
				}
				if(my != dbgchangeseq) return;
				dbgwhere = where;
				Ui(UpdateDebugUi);
			});
		}

		#endregion

		#region ================== Start / stop

		internal sealed class DebugStartOptions
		{
			public string Mode = "launch", Map;
			public int Skill = -1, Port, WaitMs = 90000;
			public List<string> Args = new List<string>();
			public bool Fullscreen;
			public string Backend = "opengl";       // opengl | vulkan | ini (как в ini игры)
			public string Target = "local";         // local | remote (ИИ-машина)
			public string Wad = "auto";             // remote: WAD карт рабочей копии — auto | yes | no
			public bool FullGfx;                    // remote: графика из ini владельца (по умолчанию облегчённая — без видеокарты)
		}

		private sealed class LaunchPlan
		{
			public string Exe, Dir, Src, Args, Wad, Map, Error;
			public string Go, GoText;      // удержание: cfg, который крутит игра на заставке, и что в него записать
			public string RunDir;          // временная папка запуска (WAD, ini, cfg) — удаляется после игры
			public int Port;
		}

		// Запустить игру с отладчиком (или подключиться) и настроить точки. Из потока MCP (не интерфейса).
		internal Dictionary<string, object> DebugStart(DebugStartOptions o)
		{
			lock(dbglock)
			{
				dbgcancel = false;
				string closed = dbg != null ? DebugStop(false) : null;
				string dir = ProjectDir;
				if(!ProjectMap.IsProjectDir(dir)) throw new InvalidOperationException("папка проекта не выбрана");
				string src = Path.Combine(dir, "src");
				DebugSession s;
				LaunchPlan lp = null;
				string remotehold = null;
				Dictionary<string, object> remoteinfo = null;
				if(o.Target == "remote") s = RemoteStart(o, out remotehold, out remoteinfo);
				else if(o.Mode == "attach")
				{
					int port = o.Port > 0 ? o.Port : DEBUG_PORT;
					s = new DebugSession("local", "attach", port, src);
					s.Dap = DapClient.TryConnect("127.0.0.1", port, 3000);
					if(s.Dap == null) throw new InvalidOperationException("на 127.0.0.1:" + port + " отладчика нет — игра запущена с -debug " + port + " (или vm_debug true)?");
				}
				else
				{
					bool timedout;
					McpServer.OnUi(() => { lp = PlanLaunch(o, src); return null; }, 60000, out timedout);
					if(timedout) throw new InvalidOperationException("UDB занят (модальное окно?) — ui_windows");
					if(lp.Error != null) throw new InvalidOperationException(lp.Error);
					s = new DebugSession("local", "launch", lp.Port, lp.Src) { GameExe = lp.Exe, GameArgs = lp.Args, MapName = lp.Map, TestWad = lp.Wad, RunDir = lp.RunDir };
					LaunchGame(s, lp);
					DateTime end = DateTime.UtcNow.AddMilliseconds(o.WaitMs);
					while(s.Dap == null)
					{
						if(dbgcancel) { KillGame(s); throw new OperationCanceledException("запуск отладки отменён"); }
						if(s.Game.HasExited) throw new InvalidOperationException("игра закрылась до подключения отладчика (код " + s.Game.ExitCode + ")" + Tail(s, 15));
						if(DateTime.UtcNow > end) { KillGame(s); throw new InvalidOperationException("порт отладчика " + lp.Port + " не открылся за " + o.WaitMs / 1000 + " с" + Tail(s, 15)); }
						s.Dap = DapClient.TryConnect("127.0.0.1", lp.Port, 1000);
						if(s.Dap == null) Thread.Sleep(300);
					}
				}

				DebugSession session = s;
				s.Changed = () => DebugChanged(session);
				s.Dap.OnEvent = s.OnEvent;
				// туннель несёт и вывод игры: дать дойти последним строкам (Fatal Error, код выхода), потом закрыть
				s.Dap.OnClosed = reason => { session.End(reason); Task.Delay(2000).ContinueWith(t => KillTunnel(session)); };
				s.Holding = (lp != null && lp.Go != null) || remotehold != null;
				s.Dap.Start();
				List<string> notes = new List<string>();
				List<object> bps;
				try
				{
					s.Handshake();
					if(!s.SrcLoaded) notes.Add("ресурса " + s.SrcDir + " среди загруженных нет — точки в src/ не сработают (игра запущена не с src/ этого проекта?)");
					bps = s.ApplyStore(bpstore.Snapshot(), notes);
					s.Req("configurationDone", null);
					if(lp != null && lp.Go != null) ReleaseHold(lp);
					if(remotehold != null) RemoteGo(s, remotehold, o.Skill);
				}
				catch(Exception)
				{
					bool ours = s.Game != null || (s.Target == "remote" && s.Mode == "launch");
					s.Disconnect(ours);
					KillGame(s);
					if(s.Target == "remote") RemoteCleanup(s, s.Mode == "launch");
					throw;
				}
				dbg = s;
				Ui(UpdateDebugUi);
				General.WriteLogLine("ZT: отладка " + s.Mode + (s.Target == "remote" ? " на машине " + s.Host + ", туннель 127.0.0.1:" + s.LocalPort + " -> " : ", ") +
				                     "порт " + s.Port + (s.Game != null ? ": " + s.GameExe + " " + s.GameArgs : ""));

				Dictionary<string, object> r = new Dictionary<string, object>
				{
					{ "state", DebugStateText(s) }, { "target", s.Target }, { "mode", s.Mode }, { "port", s.Port }, { "src_module", s.Archive },
					{ "breakpoints", bps }, { "exception_filters", s.ExceptionFilters.Select(f => DebugSession.Get(f, "filter")).ToList() },
					{ "exceptions", bpstore.Snapshot().Exceptions }
				};
				if(s.Game != null) { r["pid"] = s.Game.Id; r["map"] = s.MapName; }
				if(s.Target == "remote")
				{
					if(s.MapName != null) r["map"] = s.MapName;
					foreach(string k in new[] { "seconds", "wad_built", "work" })
						if(DebugSession.Get(remoteinfo, k) != null) r[k] = DebugSession.Get(remoteinfo, k);
					r["screen"] = "экран Xvfb на машине: dbg_game_screenshot, dbg_game_keys, dbg_game_console — без вопросов";
				}
				if((lp != null && lp.Go != null) || remotehold != null)
					r["hold"] = "игра ждала на заставке, пока ставились точки; карта " + s.MapName + " загружается — dbg_wait" +
					            (s.Target == "remote" ? " (на машине без видеокарты — до минуты)" : "");
				if(closed != null) notes.Insert(0, "прежний сеанс: " + closed);
				if(notes.Count > 0) r["notes"] = notes;
				r["output_tail"] = s.OutputRange(Math.Max(0, s.OutputCount - 15), 15);
				r["output_lines"] = s.OutputCount;
				return r;
			}
		}

		// В потоке интерфейса: exe, аргументы, карта (открытая карта проекта — во временный WAD), порт, временный ini
		private LaunchPlan PlanLaunch(DebugStartOptions o, string src)
		{
			LaunchPlan lp = new LaunchPlan { Src = src };
			EngineProfile e = UZDOOM;
			string gz = EngineDir(e, false);
			if(gz == null || !File.Exists(Path.Combine(gz, e.Exe))) { lp.Error = "нет папки UZDoom с uzdoom.exe (ZT → Движок → UZDoom или zt_engine dir)"; return lp; }
			List<string> args;
			try { args = LaunchArgs(e, gz, src); }
			catch(Exception ex) { lp.Error = ex.Message; return lp; }
			string root = Path.Combine(Path.GetTempPath(), "ZTWorkbench-debug");
			CleanRuns(root);
			string tmp = Path.Combine(root, "run-" + DateTime.Now.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture));
			Directory.CreateDirectory(tmp);
			lp.RunDir = tmp;
			string ini = Path.Combine(tmp, "debug.ini");
			string gameini = Path.Combine(gz, e.Ini);
			if(File.Exists(gameini)) File.Copy(gameini, ini, true);
			args.InsertRange(0, new[] { "-config", ini });

			string map = string.IsNullOrEmpty(o.Map) ? (current != null && General.Map != null ? current.MapName : null) : o.Map.ToUpperInvariant();
			if(map != null && !System.Text.RegularExpressions.Regex.IsMatch(map, "^[A-Z0-9_]{1,8}$")) { lp.Error = "карта — до 8 букв, цифр и _: " + map; return lp; }
			if(map != null && current != null && General.Map != null && string.Equals(map, current.MapName, StringComparison.OrdinalIgnoreCase))
			{
				string wad;
				string err = SaveTestWad(tmp, out wad);
				if(err != null) { lp.Error = err; return lp; }
				args.AddRange(new[] { "-file", wad });
				lp.Wad = wad;
			}
			lp.Port = FreePort(DEBUG_PORT);
			args.AddRange(new[] { "-debug", lp.Port.ToString(CultureInfo.InvariantCulture) });
			// без фокуса игра не встаёт на паузу: окно пользователя впереди, а точки должны срабатывать
			args.AddRange(new[] { "+i_pauseinbackground", "0" });
			// OpenGL по умолчанию: кадр Vulkan PrintWindow не снимает, а снимок окна должен работать и под чужими окнами
			if(o.Backend == "opengl") args.AddRange(new[] { "+vid_preferbackend", "0" });
			else if(o.Backend == "vulkan") args.AddRange(new[] { "+vid_preferbackend", "1" });
			if(!o.Fullscreen) args.AddRange(new[] { "+vid_fullscreen", "0" });
			if(map != null)
			{
				// Удержание: +map и -skill грузят карту ещё до запуска отладчика движка (сервер встаёт перед главным
				// циклом) — точки в WorldLoaded и коде старта карты не сработали бы. Игра идёт на заставку и каждый тик
				// перечитывает go.cfg и зовёт алиас zt_dbg_go; пока он — zt_dbg_hold, цикл идёт (пустой go.cfg в момент
				// подмены цикл не рвёт). После установки точек go.cfg переопределяет его на «map MAPxx» (ReleaseHold).
				// Первый вызов — через wait: при старте (GS_STARTUP) команды из +exec откладываются, кроме exec/set/bind, —
				// алиаса ещё нет.
				string hold = Path.Combine(tmp, "hold.cfg");
				lp.Go = Path.Combine(tmp, "go.cfg");
				string go = lp.Go.Replace('\\', '/');
				string exec = go.Contains(" ") ? "exec \\\"" + go + "\\\"" : "exec " + go;
				File.WriteAllText(hold, "alias zt_dbg_go zt_dbg_hold\nalias zt_dbg_hold \"wait 1; " + exec + "; zt_dbg_go\"\nwait 1; zt_dbg_hold\n");
				File.WriteAllText(lp.Go, "alias zt_dbg_go zt_dbg_hold\n");     // пустой файл движок не исполняет (Could not exec)
				lp.GoText = (o.Skill > 0 ? "skill " + (o.Skill - 1).ToString(CultureInfo.InvariantCulture) + "\n" : "") + "alias zt_dbg_go \"map " + map + "\"\n";
				args.AddRange(new[] { "+exec", hold.Replace('\\', '/') });
			}
			args.AddRange(o.Args);
			lp.Map = map;
			lp.Dir = gz;
			lp.Exe = Path.Combine(gz, e.Exe);
			lp.Args = string.Join(" ", args.Select(QuoteArg));
			return lp;
		}

		// Отпустить удержание: go.cfg — на «map MAPxx» (заменой файла: игра читает его каждый тик, пустым он быть не должен)
		private static void ReleaseHold(LaunchPlan lp)
		{
			string tmp = lp.Go + ".new";
			File.WriteAllText(tmp, lp.GoText);
			for(int i = 0; ; i++)
			{
				try { File.Copy(tmp, lp.Go, true); break; }
				catch(IOException) { if(i >= 40) throw; Thread.Sleep(50); }
			}
			try { File.Delete(tmp); } catch(Exception) { }
		}

		// Папки прежних запусков старше суток (игра могла не дать удалить свою)
		private static void CleanRuns(string root)
		{
			try
			{
				if(!Directory.Exists(root)) return;
				foreach(string d in Directory.GetDirectories(root, "run-*"))
					if(Directory.GetLastWriteTime(d) < DateTime.Now.AddDays(-1)) try { Directory.Delete(d, true); } catch(Exception) { }
			}
			catch(Exception) { }
		}

		private static int FreePort(int from)
		{
			for(int p = from; p < from + 100; p++)
			{
				TcpListener l = new TcpListener(IPAddress.Loopback, p);
				try { l.Start(); l.Stop(); return p; }
				catch(SocketException) { }
			}
			throw new InvalidOperationException("нет свободного порта " + from + "–" + (from + 99));
		}

		// Игра с выводом stdout в сеанс (у UZDoom на Windows консоль — в stdout, §1.6)
		private static void LaunchGame(DebugSession s, LaunchPlan lp)
		{
			ProcessStartInfo psi = new ProcessStartInfo(lp.Exe, lp.Args)
			{
				WorkingDirectory = lp.Dir, UseShellExecute = false,
				RedirectStandardOutput = true, RedirectStandardError = true,
				StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
			};
			Process p = new Process { StartInfo = psi, EnableRaisingEvents = true };
			s.GameOutput = true;
			p.OutputDataReceived += (o, a) => { if(a.Data != null) s.AddLine(a.Data); };
			p.ErrorDataReceived += (o, a) => { if(a.Data != null) s.AddLine(a.Data); };
			p.Exited += (o, a) =>
			{
				int code = 0;
				try { code = p.ExitCode; } catch(Exception) { }
				s.End("игра закрылась (код " + code + ")");
				if(s.RunDir != null) Task.Delay(1500).ContinueWith(t => { try { Directory.Delete(s.RunDir, true); } catch(Exception) { } });
			};
			p.Start();
			p.BeginOutputReadLine();
			p.BeginErrorReadLine();
			s.Game = p;
		}

		private static void KillGame(DebugSession s)
		{
			if(s.Game == null) return;
			try { if(!s.Game.HasExited) s.Game.Kill(); } catch(Exception) { }
		}

		private static string Tail(DebugSession s, int n)
		{
			List<string> t = s.OutputRange(Math.Max(0, s.OutputCount - n), n);
			return t.Count > 0 ? "\nвывод игры:\n" + string.Join("\n", t) : "";
		}

		// Закончить сеанс: отключиться; игру, запущенную нами, — закрыть (keepgame — оставить)
		internal string DebugStop(bool keepgame)
		{
			// Идёт dbg_start (замок занят): отменить его — снять ssh запуска на машине, не ждать порт игры
			bool cancelled = false;
			if(!Monitor.TryEnter(dbglock))
			{
				cancelled = true;
				dbgcancel = true;
				Process sp = dbgstartproc;
				if(sp != null) try { if(!sp.HasExited) sp.Kill(); } catch(Exception) { }
				Monitor.Enter(dbglock);
			}
			try { return DebugStopLocked(keepgame, cancelled); }
			finally { Monitor.Exit(dbglock); }
		}

		private string DebugStopLocked(bool keepgame, bool cancelled)
		{
			{
				DebugSession s = dbg;
				if(s == null) return cancelled ? "запуск отладки отменён" : "сеанса отладки нет";
				dbg = null;
				if(s.Target == "remote")
				{
					bool launched = s.Mode == "launch";
					s.Disconnect(launched && !keepgame);
					RemoteCleanup(s, launched && !keepgame);
					s.End("остановлен");
					Ui(UpdateDebugUi);
					return "отладка остановлена" + (launched ? (keepgame ? ", игра на машине оставлена" : ", игра на машине закрыта") : "");
				}
				bool ours = s.Game != null && !s.Game.HasExited;
				s.Disconnect(ours && !keepgame);
				if(ours && !keepgame)
				{
					try { if(!s.Game.WaitForExit(5000)) s.Game.Kill(); } catch(Exception) { }
				}
				s.End("остановлен");
				Ui(UpdateDebugUi);
				return "отладка остановлена" + (ours ? (keepgame ? ", игра оставлена" : ", игра закрыта") : "");
			}
		}

		internal DebugSession NeedDebug()
		{
			DebugSession s = dbg;
			if(s == null) throw new InvalidOperationException("сеанса отладки нет — dbg_start");
			return s;
		}

		internal DebugSession CurrentDebug { get { return dbg; } }

		// Под замком отладки: правка точек во время dbg_start дождётся его конца и уйдёт в новый сеанс
		internal T WithDebugLock<T>(Func<T> f) { lock(dbglock) return f(); }
		internal BreakpointStore Breakpoints { get { return bpstore; } }

		#endregion

		#region ================== Game window

		// Можно ли агенту нажимать клавиши в игре на этом ПК. null — можно; иначе — почему нет. Спрашивает человека окном
		// (кнопки окна ui_click не нажимает).
		internal string AskGameKeys(string what)
		{
			string mode = GameKeysMode;
			if(mode == "allow") return null;
			if(mode == "deny") return "клавиши в игре на этом ПК запрещены (ZT → Отладка ZScript → Клавиши в игре на этом ПК)";
			string r = AskHuman("ZT: клавиши в игре", "ИИ хочет в окне UZDoom на этом ПК:", what, "Окно игры выйдет вперёд, клавиши уйдут только в него.");
			return r == null ? null : r + " — клавиши не отправлены";
		}

		// Вопрос человеку окном в UDB (только для человека: ui_click его не нажимает); null — «Разрешить»
		internal string AskHuman(string title, string header, string what, string note)
		{
			ManualResetEvent answered = new ManualResetEvent(false);
			bool ok = false;
			AskForm form = null;
			Ui(() =>
			{
				form = new AskForm(title, header, what, note);
				form.FormClosed += (s, a) => { ok = form.Allowed; answered.Set(); };
				form.Show(General.MainWindow);
				form.Activate();
			});
			if(!answered.WaitOne(120000))
			{
				Ui(() => { if(form != null && !form.IsDisposed) form.Close(); });
				return "человек не ответил за 2 минуты";
			}
			return ok ? null : "человек отклонил";
		}

		internal IntPtr GameWindowHandle()
		{
			DebugSession s = dbg;
			string why;
			IntPtr h = GameWindow.Find(s != null ? s.Game : null, out why);
			if(h == IntPtr.Zero) throw new InvalidOperationException(why);
			return h;
		}

		#endregion
	}

	// Окно «ИИ хочет …» (клавиши в игре, игра под отладчиком) — только для человека: ui_click по нему не работает (IHumanOnly)
	internal sealed class AskForm : Form, IHumanOnly
	{
		public bool Allowed;

		public AskForm(string title, string header, string what, string note)
		{
			Text = title;
			FormBorderStyle = FormBorderStyle.FixedDialog;
			StartPosition = FormStartPosition.CenterParent;
			MinimizeBox = MaximizeBox = false;
			ShowInTaskbar = false;
			TopMost = true;
			Font = SystemFonts.MessageBoxFont;
			Label l = new Label
			{
				AutoSize = false, Left = 12, Top = 12, Width = 460, Height = 20,
				Text = header
			};
			TextBox t = new TextBox
			{
				Left = 12, Top = 34, Width = 460, Height = 90, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical,
				Text = what.Replace("\n", "\r\n"), TabStop = false
			};
			Label l2 = new Label { AutoSize = false, Left = 12, Top = 128, Width = 460, Height = 20, Text = note };
			Button yes = new Button { Text = "Разрешить", Left = 270, Top = 154, Width = 95, Enabled = false };
			Button no = new Button { Text = "Отклонить", Left = 377, Top = 154, Width = 95, Enabled = false };
			yes.Click += (s, a) => { Allowed = true; Close(); };
			no.Click += (s, a) => { Allowed = false; Close(); };
			Controls.AddRange(new Control[] { l, t, l2, yes, no });
			ClientSize = new Size(484, 192);
			CancelButton = no;
			// Случайный Enter/пробел, набранный в UDB в момент появления окна, ничего не разрешает
			System.Windows.Forms.Timer arm = new System.Windows.Forms.Timer { Interval = 600 };
			arm.Tick += (s, a) => { arm.Stop(); arm.Dispose(); yes.Enabled = no.Enabled = true; ActiveControl = no; };
			Shown += (s, a) => { ActiveControl = t; arm.Start(); };
			FormClosed += (s, a) => arm.Dispose();
		}
	}
}
