#region ================== Namespaces

using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

#endregion

namespace CodeImp.DoomBuilder.ZTProject.Dap
{
	// Точка останова, как её задал агент или пользователь: строка файла проекта (src/...) с условием
	internal sealed class BreakpointSpec
	{
		public int Line;
		public string Condition, HitCondition, LogMessage;
	}

	// Точки сеанса UDB: живут между запусками игры (после dbg_start отправляются снова). Ключ — путь проекта «src/...».
	internal sealed class BreakpointStore
	{
		public readonly Dictionary<string, List<BreakpointSpec>> Lines = new Dictionary<string, List<BreakpointSpec>>(StringComparer.OrdinalIgnoreCase);
		public readonly List<string> Functions = new List<string>();
		public bool Exceptions = true;

		// Правят хранилище потоки MCP — под lock(this); сеанс получает копию
		public BreakpointStore Snapshot()
		{
			lock(this)
			{
				BreakpointStore c = new BreakpointStore { Exceptions = Exceptions };
				foreach(KeyValuePair<string, List<BreakpointSpec>> kv in Lines) c.Lines[kv.Key] = kv.Value.ToList();
				c.Functions.AddRange(Functions);
				return c;
			}
		}
	}

	// Сеанс отладки ZScript в UZDoom (ZT/uzdoom-plan.md §4): соединение DAP, игра (если запустили мы), вывод консоли,
	// состояние остановки, перевод путей «src/...» проекта <-> источник движка (папка ресурса src/ + путь внутри неё; в
	// ответах движок пишет путь в нижнем регистре — §1.6). Один сеанс на UDB.
	internal sealed class DebugSession : IDisposable
	{
		#region ================== Variables

		public readonly string Target;           // local — игра на этом ПК; remote — на ИИ-машине (туннель ssh)
		public readonly string Mode;             // launch / attach
		public readonly int Port;
		public readonly string SrcDir;           // папка src/ проекта, где идёт игра (remote — путь на машине)
		public readonly DateTime Started = DateTime.Now;
		public Process Game;                     // игра, запущенная нами (attach — null)
		public bool GameOutput;                  // в вывод сеанса идёт stdout игры (наш запуск; на машине — хвост лога)
		public string GameExe, GameArgs, MapName, TestWad, RunDir;
		public string Archive;                   // как движок называет ресурс src/ (path модуля)
		// remote: ssh и адрес машины, свой порт туннеля на ПК, процесс туннеля (он же несёт вывод игры), файлы src/ на машине
		public List<string> Ssh;
		public string Host;
		public int LocalPort;
		public Process Tunnel;
		public Func<List<string>> ListFiles;
		public DapClient Dap;
		public List<Dictionary<string, object>> ExceptionFilters = new List<Dictionary<string, object>>();
		public List<Dictionary<string, object>> Modules = new List<Dictionary<string, object>>();
		public Action Changed;                   // состояние поменялось (строка состояния UDB)

		// Удержание запуска (launch с картой): игра ждёт на заставке, пока ставятся точки, потом грузит карту. Пока карта
		// не началась, остановки на точках в коде заставки (gamestate == GS_TITLELEVEL) продолжаются сами — агенту их не видно
		public volatile bool Holding;
		public int TitleStopsSkipped;
		private const int GS_TITLELEVEL = 7;

		// Точки с условием, счётчиком или журналом («src/...:строка» -> точка): их проверяет плагин (BreakpointCondition)
		private readonly Dictionary<string, BreakpointSpec> special = new Dictionary<string, BreakpointSpec>(StringComparer.OrdinalIgnoreCase);
		private readonly Dictionary<string, int> hits = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
		public int ConditionStopsSkipped, LogPointsWritten;

		private readonly object statelock = new object();
		private bool stopped, ended, initialized;
		private int stopseq, threadid = -1;
		private Dictionary<string, object> stopbody;
		private string endreason = "";
		private readonly List<string> output = new List<string>();
		private int outbase;                     // сколько первых строк вывода уже выброшено (номера строк сквозные)
		private const int OUTMAX = 50000, OUTDROP = 10000;
		private string partial = "";
		private Dictionary<string, string> srcindex;     // путь внутри src/ в нижнем регистре -> настоящий
		private DateTime indexed;

		#endregion

		#region ================== Properties

		public bool Stopped { get { lock(statelock) return stopped && !ended; } }
		public bool Ended { get { lock(statelock) return ended; } }
		public string EndReason { get { lock(statelock) return endreason; } }
		public int StopSeq { get { lock(statelock) return stopseq; } }
		public Dictionary<string, object> StopBody { get { lock(statelock) return stopbody; } }
		public int OutputCount { get { lock(output) return outbase + output.Count; } }

		#endregion

		#region ================== Constructor

		public DebugSession(string target, string mode, int port, string srcdir)
		{
			Target = target;
			Mode = mode;
			Port = port;
			SrcDir = target == "remote" ? Norm(srcdir) : Path.GetFullPath(srcdir).TrimEnd('\\', '/');
		}

		public void Dispose()
		{
			if(Dap != null) Dap.Dispose();
		}

		#endregion

		#region ================== Output

		// Вывод игры: stdout запущенной нами, иначе события output отладчика
		public void AddOutput(string text)
		{
			if(text == null) return;
			lock(output)
			{
				string all = partial + text.Replace("\r\n", "\n").Replace('\r', '\n');
				string[] parts = all.Split('\n');
				for(int i = 0; i < parts.Length - 1; i++) output.Add(parts[i]);
				Trim();
				partial = parts[parts.Length - 1];
				Monitor.PulseAll(output);
			}
		}

		public void AddLine(string line)
		{
			if(line == null) return;
			lock(output) { output.Add(line); Trim(); Monitor.PulseAll(output); }
		}

		// Под lock(output)
		private void Trim()
		{
			if(output.Count <= OUTMAX) return;
			output.RemoveRange(0, OUTDROP);
			outbase += OUTDROP;
		}

		public List<string> OutputRange(int from, int count)
		{
			lock(output)
			{
				from = Math.Max(0, Math.Min(from - outbase, output.Count));
				return output.Skip(from).Take(Math.Max(0, count)).ToList();
			}
		}

		public List<KeyValuePair<int, string>> FindOutput(int from, string contains, int limit)
		{
			lock(output)
			{
				List<KeyValuePair<int, string>> r = new List<KeyValuePair<int, string>>();
				for(int i = Math.Max(0, from - outbase); i < output.Count && r.Count < limit; i++)
					if(output[i].IndexOf(contains, StringComparison.OrdinalIgnoreCase) >= 0) r.Add(new KeyValuePair<int, string>(outbase + i, output[i]));
				return r;
			}
		}

		#endregion

		#region ================== Events

		public void OnEvent(Dictionary<string, object> m)
		{
			string ev = Convert.ToString(Get(m, "event"));
			Dictionary<string, object> body = DapClient.Body(m) ?? new Dictionary<string, object>();
			switch(ev)
			{
				case "stopped":
					bool filter;
					lock(special) filter = special.Count > 0;
					if(IsBreakpointStop(body) && (Holding || filter))
					{
						// Запросы из потока чтения нельзя — проверка в пуле
						ThreadPool.QueueUserWorkItem(_ => FilterStop(body));
						return;
					}
					Publish(body);
					return;
				case "continued":
					lock(statelock) { stopped = false; Monitor.PulseAll(statelock); }
					break;
				case "terminated":
				case "exited":
					End("движок сообщил «" + ev + "»");
					break;
				case "initialized":
					lock(statelock) { initialized = true; Monitor.PulseAll(statelock); }
					break;
				case "output":
					if(Game == null) AddOutput(Convert.ToString(Get(body, "output")));
					break;
			}
			if(ev == "continued") Notify();
		}

		private void Publish(Dictionary<string, object> body)
		{
			lock(statelock)
			{
				stopped = true;
				stopbody = body;
				stopseq++;
				object t = Get(body, "threadId");
				if(t != null) threadid = Convert.ToInt32(t, CultureInfo.InvariantCulture);
				Monitor.PulseAll(statelock);
			}
			Notify();
		}

		private static bool IsBreakpointStop(Dictionary<string, object> body)
		{
			string r = Convert.ToString(Get(body, "reason")) ?? "";
			return r.IndexOf("breakpoint", StringComparison.OrdinalIgnoreCase) >= 0;
		}

		// Остановка на точке, которую плагин может пропустить молча: во время удержания — в коде заставки; точка с условием
		// (ложно), счётчиком (ещё не набрал) или журналом (записать и дальше). Иначе — остановка для агента.
		private void FilterStop(Dictionary<string, object> body)
		{
			int tid = -1;
			try
			{
				object t = Get(body, "threadId");
				tid = t != null ? Convert.ToInt32(t, CultureInfo.InvariantCulture) : ThreadId();
				Dictionary<string, object> st = DapClient.Body(Req("stackTrace", new Dictionary<string, object> { { "threadId", tid }, { "startFrame", 0 }, { "levels", 1 } }));
				Dictionary<string, object> top = Dicts(Get(st, "stackFrames")).FirstOrDefault();
				if(top == null) { Publish(body); return; }
				int frameid = Convert.ToInt32(Get(top, "id"), CultureInfo.InvariantCulture);
				Func<string, string> value = e => Convert.ToString(Get(Evaluate(e, frameid), "result"), CultureInfo.InvariantCulture);
				if(Holding)
				{
					if(value("gamestate") == GS_TITLELEVEL.ToString(CultureInfo.InvariantCulture))
					{
						Interlocked.Increment(ref TitleStopsSkipped);
						Skip(tid);
						return;
					}
					Holding = false;
				}
				string key = FromEngine(Get(top, "source") as Dictionary<string, object>) + ":" + Convert.ToString(Get(top, "line"), CultureInfo.InvariantCulture);
				BreakpointSpec spec;
				lock(special) special.TryGetValue(key, out spec);
				if(spec != null)
				{
					if(!string.IsNullOrEmpty(spec.Condition))
					{
						bool ok;
						try { ok = BreakpointCondition.Eval(spec.Condition, value); }
						catch(Exception ex)
						{
							// Не вычислилось — остановиться и сказать почему
							body = new Dictionary<string, object>(body) { { "condition_error", "условие «" + spec.Condition + "»: " + ex.Message } };
							Publish(body);
							return;
						}
						if(!ok) { Interlocked.Increment(ref ConditionStopsSkipped); Skip(tid); return; }
					}
					if(!string.IsNullOrEmpty(spec.HitCondition))
					{
						int n;
						lock(special) { hits.TryGetValue(key, out n); hits[key] = ++n; }
						if(!BreakpointCondition.HitOk(spec.HitCondition, n)) { Interlocked.Increment(ref ConditionStopsSkipped); Skip(tid); return; }
						body = new Dictionary<string, object>(body) { { "hit", n } };
					}
					if(!string.IsNullOrEmpty(spec.LogMessage))
					{
						AddLine("[точка " + key + "] " + BreakpointCondition.Interpolate(spec.LogMessage, value));
						Interlocked.Increment(ref LogPointsWritten);
						Skip(tid);
						return;
					}
				}
			}
			catch(Exception) { }
			Holding = false;
			Publish(body);
		}

		private void Skip(int tid)
		{
			Req("continue", new Dictionary<string, object> { { "threadId", tid } });
		}

		public void End(string reason)
		{
			lock(statelock)
			{
				if(ended) return;
				ended = true;
				endreason = reason;
				Monitor.PulseAll(statelock);
			}
			lock(output) Monitor.PulseAll(output);
			Notify();
		}

		private void Notify()
		{
			Action h = Changed;
			if(h != null) try { h(); } catch(Exception) { }
		}

		public bool WaitInitialized(int ms)
		{
			DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
			lock(statelock)
			{
				while(!initialized && !ended)
				{
					int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
					if(left <= 0) return false;
					Monitor.Wait(statelock, left);
				}
				return initialized;
			}
		}

		// Ждать остановки (новой — после seq), конца сеанса или строки вывода с подстрокой. Итог: stopped / ended / output /
		// timeout.
		public string Wait(int seq, string contains, int fromline, int ms, out int foundline)
		{
			foundline = -1;
			DateTime end = DateTime.UtcNow.AddMilliseconds(ms);
			while(true)
			{
				lock(statelock)
				{
					if(ended) return "ended";
					if(stopped && stopseq > seq) return "stopped";
				}
				if(!string.IsNullOrEmpty(contains))
				{
					int upto = OutputCount;
					List<KeyValuePair<int, string>> f = FindOutput(fromline, contains, 1);
					if(f.Count > 0) { foundline = f[0].Key; return "output"; }
					fromline = Math.Max(fromline, upto);
				}
				int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
				if(left <= 0) return "timeout";
				lock(statelock)
				{
					if(ended || (stopped && stopseq > seq)) continue;
					Monitor.Wait(statelock, Math.Min(left, 200));
				}
			}
		}

		// Перед continue/step: сбросить «остановлено», вернуть номер последней остановки
		public int Resumed()
		{
			lock(statelock) { stopped = false; return stopseq; }
		}

		// Запрос continue/step не прошёл — игра стоит, как стояла (новой остановки не было)
		public void ResumeFailed(int seq)
		{
			lock(statelock)
			{
				if(!ended && stopseq == seq && stopbody != null) { stopped = true; Monitor.PulseAll(statelock); }
			}
		}

		#endregion

		#region ================== Paths

		private void BuildIndex()
		{
			Dictionary<string, string> d = new Dictionary<string, string>();
			indexed = DateTime.UtcNow;
			if(ListFiles != null)
			{
				// remote: файлы рабочей копии на машине (ssh); ошибка — прежний список
				try { foreach(string rel in ListFiles()) d[rel.ToLowerInvariant()] = rel; }
				catch(Exception) { if(srcindex != null) return; }
				srcindex = d;
				return;
			}
			if(Directory.Exists(SrcDir))
				foreach(string f in Directory.EnumerateFiles(SrcDir, "*", SearchOption.AllDirectories))
				{
					string rel = f.Substring(SrcDir.Length + 1).Replace('\\', '/');
					d[rel.ToLowerInvariant()] = rel;
				}
			srcindex = d;
		}

		// Путь внутри src/ с настоящим регистром; null — нет такого файла
		private string Actual(string rel)
		{
			if(srcindex == null) BuildIndex();
			string key = rel.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
			string a;
			if(srcindex.TryGetValue(key, out a)) return a;
			// файл мог появиться после начала сеанса; на машине список — по ssh, не чаще раза в 3 с
			if(ListFiles != null && (DateTime.UtcNow - indexed).TotalSeconds < 3) return null;
			BuildIndex();
			return srcindex.TryGetValue(key, out a) ? a : null;
		}

		private static string Norm(string p) { return (p ?? "").Replace('\\', '/').TrimEnd('/'); }

		// «src/zscript/ZTDoors.zs», «zscript/ZTDoors.zs» или полный путь -> путь внутри src/ (для source.path)
		public string ToEngine(string file)
		{
			if(string.IsNullOrEmpty(file)) throw new ArgumentException("не задан файл");
			string f = file.Replace('\\', '/');
			string src = Norm(SrcDir);
			if(Path.IsPathRooted(file))
			{
				if(!f.StartsWith(src + "/", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("файл не в src/ проекта: " + file);
				f = f.Substring(src.Length + 1);
			}
			else if(f.StartsWith("src/", StringComparison.OrdinalIgnoreCase)) f = f.Substring(4);
			string a = Actual(f);
			if(a == null) throw new ArgumentException("нет файла src/" + f);
			return a;
		}

		public static string ProjectKey(string enginerel) { return "src/" + enginerel; }

		// Источник движка -> путь проекта «src/...» или «<архив>:<путь>» для ресурсов не из проекта
		public string FromEngine(Dictionary<string, object> source)
		{
			if(source == null) return null;
			string origin = Convert.ToString(Get(source, "origin")), path = Convert.ToString(Get(source, "path"));
			if(string.IsNullOrEmpty(path)) path = Convert.ToString(Get(source, "name"));
			string p = (path ?? "").Replace('\\', '/');
			string src = Norm(SrcDir);
			if(p.StartsWith(src + "/", StringComparison.OrdinalIgnoreCase))
				return "src/" + (Actual(p.Substring(src.Length + 1)) ?? p.Substring(src.Length + 1));
			bool ours = !string.IsNullOrEmpty(origin) && (string.Equals(Norm(origin), Norm(Archive), StringComparison.OrdinalIgnoreCase) ||
			                                              string.Equals(Norm(origin), src, StringComparison.OrdinalIgnoreCase));
			if(ours) return "src/" + (Actual(p) ?? p);
			string arch = string.IsNullOrEmpty(origin) ? "" : Path.GetFileName(Norm(origin));
			return (arch.Length > 0 ? arch + ":" : "") + p;
		}

		#endregion

		#region ================== Requests

		public Dictionary<string, object> Req(string cmd, Dictionary<string, object> args, int ms = 15000)
		{
			if(Dap == null) throw new InvalidOperationException("отладчик не подключён");
			return Dap.Request(cmd, args, ms);
		}

		// После подключения: initialize, модули (имя ресурса src/), attach с соответствием «папка проекта — ресурс»
		public void Handshake()
		{
			Dictionary<string, object> init = Req("initialize", new Dictionary<string, object>
			{
				{ "clientID", "zt-workbench" }, { "clientName", "ZT Workbench (UDB)" }, { "adapterID", "uzdoom" },
				{ "linesStartAt1", true }, { "columnsStartAt1", true }, { "pathFormat", "path" }, { "supportsVariableType", true }
			}, 30000);
			Dictionary<string, object> caps = DapClient.Body(init) ?? new Dictionary<string, object>();
			ExceptionFilters = Dicts(Get(caps, "exceptionBreakpointFilters"));
			Modules = Dicts(Get(DapClient.Body(Req("modules", new Dictionary<string, object>(), 30000)), "modules"));
			string src = Norm(SrcDir);
			Dictionary<string, object> mod = Modules.FirstOrDefault(x => string.Equals(Norm(Convert.ToString(Get(x, "path"))), src, StringComparison.OrdinalIgnoreCase));
			Archive = mod != null ? Convert.ToString(Get(mod, "path")) : src + "/";
			Req("attach", new Dictionary<string, object>
			{
				// Без name/type/request движок молча отбрасывает запрос (§1.6)
				{ "name", "zt-workbench" }, { "type", "uzdoom" }, { "request", "attach" },
				{ "projects", new List<object> { new Dictionary<string, object> { { "path", src }, { "archive", Archive } } } }
			}, 60000);
			WaitInitialized(5000);
			// remote: список файлов src/ на машине — сейчас (ssh), а не на первой остановке
			if(ListFiles != null && srcindex == null) BuildIndex();
		}

		public bool SrcLoaded { get { return Modules.Any(x => string.Equals(Norm(Convert.ToString(Get(x, "path"))), Norm(SrcDir), StringComparison.OrdinalIgnoreCase)); } }

		// Точки файла: заменить все точки этого файла в движке. Ответ — по точке: строка, подтверждена ли, сообщение.
		public List<object> SetFileBreakpoints(string enginerel, List<BreakpointSpec> bps)
		{
			List<object> list = bps.Select(b =>
			{
				Dictionary<string, object> d = new Dictionary<string, object> { { "line", b.Line } };
				if(!string.IsNullOrEmpty(b.Condition)) d["condition"] = b.Condition;
				if(!string.IsNullOrEmpty(b.HitCondition)) d["hitCondition"] = b.HitCondition;
				if(!string.IsNullOrEmpty(b.LogMessage)) d["logMessage"] = b.LogMessage;
				return (object)d;
			}).ToList();
			Dictionary<string, object> r = Req("setBreakpoints", new Dictionary<string, object>
			{
				{ "source", new Dictionary<string, object> { { "name", Path.GetFileName(enginerel) }, { "path", enginerel }, { "origin", Archive } } },
				{ "breakpoints", list }, { "lines", bps.Select(b => (object)b.Line).ToList() }
			});
			List<Dictionary<string, object>> got = Dicts(Get(DapClient.Body(r), "breakpoints"));
			List<object> result = new List<object>();
			string file = ProjectKey(enginerel);
			lock(special)
			{
				foreach(string k in special.Keys.Where(k => k.StartsWith(file + ":", StringComparison.OrdinalIgnoreCase)).ToList()) { special.Remove(k); hits.Remove(k); }
				for(int i = 0; i < bps.Count; i++)
				{
					BreakpointSpec b = bps[i];
					if(string.IsNullOrEmpty(b.Condition) && string.IsNullOrEmpty(b.HitCondition) && string.IsNullOrEmpty(b.LogMessage)) continue;
					special[file + ":" + b.Line] = b;
					object al = i < got.Count ? Get(got[i], "line") : null;
					if(al != null) special[file + ":" + Convert.ToInt32(al, CultureInfo.InvariantCulture)] = b;
				}
			}
			for(int i = 0; i < bps.Count; i++)
			{
				Dictionary<string, object> g = i < got.Count ? got[i] : new Dictionary<string, object>();
				Dictionary<string, object> o = new Dictionary<string, object>
				{
					{ "file", ProjectKey(enginerel) }, { "line", bps[i].Line }, { "verified", Get(g, "verified") ?? false }
				};
				object actual = Get(g, "line");
				if(actual != null && Convert.ToInt32(actual, CultureInfo.InvariantCulture) != bps[i].Line) o["actual_line"] = actual;
				if(Get(g, "message") != null) o["message"] = Get(g, "message");
				if(!string.IsNullOrEmpty(bps[i].Condition)) o["condition"] = bps[i].Condition;
				if(!string.IsNullOrEmpty(bps[i].HitCondition)) o["hit_condition"] = bps[i].HitCondition;
				if(!string.IsNullOrEmpty(bps[i].LogMessage)) o["log"] = bps[i].LogMessage;
				result.Add(o);
			}
			return result;
		}

		public List<object> SetFunctionBreakpoints(List<string> names)
		{
			Dictionary<string, object> r = Req("setFunctionBreakpoints", new Dictionary<string, object>
			{
				{ "breakpoints", names.Select(n => (object)new Dictionary<string, object> { { "name", n } }).ToList() }
			});
			List<Dictionary<string, object>> got = Dicts(Get(DapClient.Body(r), "breakpoints"));
			return names.Select((n, i) => (object)new Dictionary<string, object>
			{
				{ "function", n }, { "verified", i < got.Count ? Get(got[i], "verified") ?? false : false },
				{ "message", i < got.Count ? Get(got[i], "message") : null }
			}).ToList();
		}

		public void SetExceptions(bool on)
		{
			Req("setExceptionBreakpoints", new Dictionary<string, object>
			{
				{ "filters", on ? ExceptionFilters.Select(f => Get(f, "filter")).Where(f => f != null).ToList() : new List<object>() }
			});
		}

		// Все точки хранилища — в движок (после attach и после перезапуска)
		public List<object> ApplyStore(BreakpointStore store, List<string> notes)
		{
			List<object> all = new List<object>();
			foreach(KeyValuePair<string, List<BreakpointSpec>> kv in store.Lines.ToList())
			{
				try { all.AddRange(SetFileBreakpoints(ToEngine(kv.Key), kv.Value)); }
				catch(Exception ex) { notes.Add(kv.Key + ": " + ex.Message); }
			}
			if(store.Functions.Count > 0)
			{
				try { all.AddRange(SetFunctionBreakpoints(store.Functions)); }
				catch(Exception ex) { notes.Add("функции: " + ex.Message); }
			}
			try { SetExceptions(store.Exceptions); }
			catch(Exception ex) { notes.Add("исключения: " + ex.Message); }
			return all;
		}

		public int ThreadId()
		{
			lock(statelock) if(threadid >= 0) return threadid;
			List<Dictionary<string, object>> th = Dicts(Get(DapClient.Body(Req("threads", null)), "threads"));
			int id = th.Count > 0 ? Convert.ToInt32(Get(th[0], "id"), CultureInfo.InvariantCulture) : 0;
			lock(statelock) threadid = id;
			return id;
		}

		// Кадры стека: номер (0 — верхний), id, функция, файл проекта, строка
		public List<Dictionary<string, object>> Stack(int levels)
		{
			Dictionary<string, object> r = Req("stackTrace", new Dictionary<string, object>
			{
				{ "threadId", ThreadId() }, { "startFrame", 0 }, { "levels", levels }
			});
			List<Dictionary<string, object>> frames = Dicts(Get(DapClient.Body(r), "stackFrames"));
			return frames.Select((f, i) =>
			{
				Dictionary<string, object> d = new Dictionary<string, object>
				{
					{ "frame", i }, { "id", Get(f, "id") }, { "function", Get(f, "name") },
					{ "file", FromEngine(Get(f, "source") as Dictionary<string, object>) }, { "line", Get(f, "line") }
				};
				return d;
			}).ToList();
		}

		public int FrameId(int index)
		{
			List<Dictionary<string, object>> st = Stack(Math.Max(1, index + 1));
			if(index < 0 || index >= st.Count) throw new ArgumentException("нет кадра " + index + " (в стеке " + st.Count + ")");
			return Convert.ToInt32(st[index]["id"], CultureInfo.InvariantCulture);
		}

		public List<Dictionary<string, object>> Scopes(int frameid)
		{
			return Dicts(Get(DapClient.Body(Req("scopes", new Dictionary<string, object> { { "frameId", frameid } })), "scopes"));
		}

		// Переменные по ссылке: depth уровней вглубь, не больше limit штук всего
		public List<object> Variables(int reference, int depth, ref int limit)
		{
			List<object> list = new List<object>();
			if(limit <= 0) return list;
			List<Dictionary<string, object>> vars = Dicts(Get(DapClient.Body(Req("variables", new Dictionary<string, object> { { "variablesReference", reference } })), "variables"));
			foreach(Dictionary<string, object> v in vars)
			{
				if(limit-- <= 0) { list.Add(new Dictionary<string, object> { { "more", vars.Count - list.Count } }); break; }
				Dictionary<string, object> d = new Dictionary<string, object> { { "name", Get(v, "name") }, { "value", Get(v, "value") } };
				if(Get(v, "type") != null) d["type"] = Get(v, "type");
				int vr = Convert.ToInt32(Get(v, "variablesReference") ?? 0, CultureInfo.InvariantCulture);
				if(vr > 0)
				{
					d["ref"] = vr;
					if(Get(v, "indexedVariables") != null) d["indexed"] = Get(v, "indexedVariables");
					if(Get(v, "namedVariables") != null) d["named"] = Get(v, "namedVariables");
					if(depth > 1) d["children"] = Variables(vr, depth - 1, ref limit);
				}
				list.Add(d);
			}
			return list;
		}

		public Dictionary<string, object> Evaluate(string expr, int frameid)
		{
			Dictionary<string, object> b = DapClient.Body(Req("evaluate", new Dictionary<string, object>
			{
				{ "expression", expr }, { "frameId", frameid }, { "context", "watch" }
			})) ?? new Dictionary<string, object>();
			Dictionary<string, object> d = new Dictionary<string, object> { { "expression", expr }, { "result", Get(b, "result") } };
			if(Get(b, "type") != null) d["type"] = Get(b, "type");
			int vr = Convert.ToInt32(Get(b, "variablesReference") ?? 0, CultureInfo.InvariantCulture);
			if(vr > 0) d["ref"] = vr;
			if(Get(b, "indexedVariables") != null) d["indexed"] = Get(b, "indexedVariables");
			return d;
		}

		public void Disconnect(bool terminate)
		{
			if(Dap == null || Dap.Closed) return;
			try { Dap.Request("disconnect", new Dictionary<string, object> { { "terminateDebuggee", terminate } }, 3000); }
			catch(Exception) { }     // ответ на disconnect движок иногда не успевает послать (§1.6)
			Dap.Dispose();
		}

		#endregion

		#region ================== JSON helpers

		public static object Get(Dictionary<string, object> d, string key)
		{
			object v;
			return d != null && d.TryGetValue(key, out v) ? v : null;
		}

		public static List<Dictionary<string, object>> Dicts(object o)
		{
			IEnumerable e = o as IEnumerable;
			if(e == null || o is string) return new List<Dictionary<string, object>>();
			return e.OfType<Dictionary<string, object>>().ToList();
		}

		#endregion
	}
}
