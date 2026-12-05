#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using CodeImp.DoomBuilder.Actions;
using CodeImp.DoomBuilder.Compilers;
using CodeImp.DoomBuilder.Windows;
using CodeImp.DoomBuilder.ZT;

#endregion

namespace CodeImp.DoomBuilder.ZTProject
{
	// Проверка скриптов мода в UDB (ZT/workbench-plan.md §6, «движок как компилятор»): движок из папки игры грузит мод в
	// порядке ZeroTolerance.bat, но вместо собранного pk3 — папку src/ рабочей копии, с -norun: без ошибок он выходит сам
	// (GZDoom ~7 с, UZDoom ~4 с), при ошибке ZScript/DECORATE пишет «Script error, "<ресурс>/:<путь>" line N:» и ждёт в окне
	// Fatal Error — плагин читает вывод, закрывает игру и показывает ошибки в редакторе скриптов (клик — строка в файле).
	// GZDoom пишет вывод в лог (+logfile), UZDoom — в stdout (ZT/uzdoom-plan.md §1.6). Движок — выбранный (ZT → Движок) или
	// оба по опции. Ini игры не трогается: движок получает временную копию.
	public partial class BuilderPlug
	{
		#region ================== Variables

		private const string LAUNCHER = "ZeroTolerance.bat";
		private static readonly Regex ScriptErrorRe = new Regex("^Script error, \"(?<full>[^\"]*)\" line (?<line>\\d+)");
		private volatile bool checking;

		#endregion

		#region ================== Action

		[BeginAction("ztcheckscripts")]
		private void CheckScriptsAction()
		{
			string msg = CheckScripts(null, null);
			if(msg != null) General.Interface.DisplayStatus(StatusType.Info, "ZT: " + msg);
		}

		internal sealed class CheckResult
		{
			public bool Ok;
			public string Summary;
			public List<CompilerError> Errors = new List<CompilerError>();
			public string Log = "";
			public List<string> Engines = new List<string>();
		}

		// Запустить проверку в фоне; engine — gzdoom / uzdoom / both (null — выбранный движок или оба по опции); done — по
		// завершении в потоке интерфейса (null — показать итог как обычно). Возвращает строку для строки состояния или null,
		// если проверка запущена.
		internal string CheckScripts(string engine, Action<CheckResult> done)
		{
			if(checking) return "проверка уже идёт";
			string dir = ProjectDir;
			if(!ProjectMap.IsProjectDir(dir)) return "папка проекта не выбрана";
			List<EngineProfile> engines;
			try { engines = EnginesFor(engine); }
			catch(ArgumentException ex) { return ex.Message; }
			string src = Path.Combine(dir, "src");
			var runs = new List<KeyValuePair<EngineProfile, KeyValuePair<string, List<string>>>>();
			foreach(EngineProfile e in engines)
			{
				string gz = EngineDir(e, true);
				if(gz == null || !File.Exists(Path.Combine(gz, e.Exe))) return "нет " + e.Exe + " в папке " + e.Title + " (ZT → Движок)";
				List<string> args;
				try { args = LaunchArgs(e, gz, src); }
				catch(Exception ex) { return ex.Message; }
				runs.Add(new KeyValuePair<EngineProfile, KeyValuePair<string, List<string>>>(e, new KeyValuePair<string, List<string>>(gz, args)));
			}

			checking = true;
			string names = string.Join(" и ", engines.Select(e => e.Title));
			General.Interface.DisplayStatus(StatusType.Busy, "ZT: проверка скриптов мода в " + names + "…");
			Task.Run(() =>
			{
				List<CheckResult> rs = runs.Select(r => RunCheck(r.Key, r.Value.Key, r.Value.Value, src)).ToList();
				return Merge(rs, engines);
			}).ContinueWith(t =>
			{
				General.MainWindow.BeginInvoke((MethodInvoker)delegate
				{
					checking = false;
					CheckResult r = t.IsFaulted ? new CheckResult { Summary = "проверка не удалась: " + t.Exception.InnerException.Message } : t.Result;
					if(done != null) done(r);
					else ShowCheck(r);
				});
			});
			return null;
		}

		// Итоги по движкам — в один: у двух движков ошибки помечены движком, сводка — по каждому
		private static CheckResult Merge(List<CheckResult> rs, List<EngineProfile> engines)
		{
			if(rs.Count == 1) return rs[0];
			CheckResult m = new CheckResult { Ok = rs.All(r => r.Ok), Engines = engines.Select(e => e.Id).ToList() };
			m.Summary = string.Join("; ", rs.Select((r, i) => engines[i].Title + " — " + r.Summary));
			for(int i = 0; i < rs.Count; i++)
			{
				foreach(CompilerError e in rs[i].Errors)
					m.Errors.Add(new CompilerError("[" + engines[i].Title + "] " + e.description, e.filename, e.linenumber));
				m.Log += "===== " + engines[i].Title + " =====\n" + rs[i].Log + "\n";
			}
			return m;
		}

		internal void ShowCheckPublic(CheckResult r) { ShowCheck(r); }

		private void ShowCheck(CheckResult r)
		{
			General.Interface.DisplayStatus(StatusType.Info, "ZT: " + r.Summary);
			if(r.Errors.Count == 0) { ZTMapTools.ShowScriptErrors(r.Errors); return; }
			if(General.Map != null)
			{
				foreach(string f in r.Errors.Select(e => e.filename).Where(File.Exists).Distinct().Take(5)) ZTMapTools.OpenScriptFile(f, true);
				ZTMapTools.ShowScriptErrors(r.Errors);
			}
			else
				Dialogs.ShowText(General.Interface, "ZT: ошибки в скриптах мода", string.Join("\r\n", r.Errors.Select(e => e.filename + ":" + (e.linenumber + 1) + ": " + e.description)));
		}

		#endregion

		#region ================== Engine run

		// Аргументы запуска мода из ZeroTolerance.bat папки движка: всё после exe (строка с exe этого движка, иначе — любого из
		// двух: порядок модов один), собранный pk3 — заменить папкой src/
		private static List<string> LaunchArgs(EngineProfile e, string gz, string src)
		{
			string bat = Path.Combine(gz, LAUNCHER);
			if(!File.Exists(bat)) throw new InvalidOperationException("нет " + LAUNCHER + " в папке " + e.Title + " — неизвестен порядок загрузки мода");
			string[] lines = File.ReadAllLines(bat);
			string exe = e.Exe;
			string line = lines.FirstOrDefault(l => l.IndexOf(exe, StringComparison.OrdinalIgnoreCase) >= 0);
			if(line == null)
				foreach(EngineProfile other in ENGINES)
				{
					line = lines.FirstOrDefault(l => l.IndexOf(other.Exe, StringComparison.OrdinalIgnoreCase) >= 0);
					if(line != null) { exe = other.Exe; break; }
				}
			if(line == null) throw new InvalidOperationException("в " + LAUNCHER + " нет строки запуска " + e.Exe);
			List<string> tokens = SplitCommand(line.Substring(line.IndexOf(exe, StringComparison.OrdinalIgnoreCase) + exe.Length));
			List<string> args = new List<string>();
			foreach(string tk in tokens)
			{
				if(tk.StartsWith("%")) continue;                                    // %* и прочие подстановки bat
				if(string.Equals(Path.GetFileName(tk), BUILD_PK3, StringComparison.OrdinalIgnoreCase)) args.Add(src);
				else args.Add(tk);
			}
			if(!args.Contains(src)) { args.Add("-file"); args.Add(src); }
			return args;
		}

		private CheckResult RunCheck(EngineProfile e, string gz, List<string> modargs, string src)
		{
			string tmp = Path.Combine(Path.GetTempPath(), "ZTWorkbench-check");
			Directory.CreateDirectory(tmp);
			string ini = Path.Combine(tmp, "check-" + e.Id + ".ini"), log = Path.Combine(tmp, "check-" + e.Id + ".log");
			string gameini = Path.Combine(gz, e.Ini);
			if(File.Exists(gameini)) File.Copy(gameini, ini, true);
			if(File.Exists(log)) File.Delete(log);

			List<string> args = new List<string> { "-config", ini };
			args.AddRange(modargs);
			args.AddRange(new[] { "-norun", "-nosound" });
			string exe = Path.Combine(gz, e.Exe);
			ProcessStartInfo psi;
			StringBuilder stdout = null;
			if(e.ConsoleToStdout)
			{
				// UZDoom: вывод — из stdout; без консоли у родителя он после -norun выходит сам (код 1337)
				stdout = new StringBuilder();
				psi = new ProcessStartInfo(exe, string.Join(" ", args.Select(QuoteArg)))
				{
					WorkingDirectory = gz, UseShellExecute = false, CreateNoWindow = true,
					RedirectStandardOutput = true, RedirectStandardError = true,
					StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
				};
			}
			else
			{
				// GZDoom — через скрытую консоль cmd: без консоли у родителя он открывает свою и после -norun ждёт «Press any key
				// to exit»; к консоли cmd он подключается и выходит сам. На экране ничего не появляется.
				args.AddRange(new[] { "+logfile", log });
				psi = new ProcessStartInfo("cmd.exe", "/c \"\"" + exe + "\" " + string.Join(" ", args.Select(QuoteArg)) + "\"")
				{
					WorkingDirectory = gz, UseShellExecute = false, CreateNoWindow = true
				};
			}
			Func<string> output = () =>
			{
				if(stdout == null) return ReadLog(log);
				lock(stdout) return stdout.ToString();
			};
			DateTime start = DateTime.Now;
			CheckResult r = new CheckResult { Engines = new List<string> { e.Id } };
			using(Process p = Process.Start(psi))
			{
				if(stdout != null)
				{
					DataReceivedEventHandler h = (s, a) => { if(a.Data != null) lock(stdout) stdout.Append(a.Data).Append('\n'); };
					p.OutputDataReceived += h;
					p.ErrorDataReceived += h;
					p.BeginOutputReadLine();
					p.BeginErrorReadLine();
				}
				bool failed = false;
				while(!p.WaitForExit(250))
				{
					if(output().Contains("Script error") || DateTime.Now - start > TimeSpan.FromSeconds(180))
					{
						failed = true;
						Thread.Sleep(700);          // дописать текст ошибки до конца
						KillTree(p.Id);       // cmd и движок под ним
						p.WaitForExit(5000);
						break;
					}
				}
				if(!failed) p.WaitForExit();      // дочитать stdout до конца
				r.Log = output();
				if(stdout != null) File.WriteAllText(log, r.Log, Encoding.UTF8);
				r.Errors = ParseErrors(r.Log, src);
				int seconds = (int)(DateTime.Now - start).TotalSeconds;
				if(r.Errors.Count > 0) r.Summary = "скрипты мода: ошибок " + r.Errors.Count + " (" + seconds + " с)";
				else if(failed) r.Summary = e.Title + " не закончил загрузку за 3 минуты — см. " + log;
				else if(p.ExitCode != 0 && p.ExitCode != 1337) r.Summary = e.Title + " вышел с кодом " + p.ExitCode + " — см. " + log;
				else { r.Ok = true; r.Summary = "скрипты мода: ошибок нет (" + seconds + " с)"; }
			}
			return r;
		}

		private static void KillTree(int pid)
		{
			try
			{
				using(Process k = Process.Start(new ProcessStartInfo("taskkill", "/T /F /PID " + pid) { UseShellExecute = false, CreateNoWindow = true }))
					k.WaitForExit(10000);
			}
			catch(Exception) { }
		}

		private static string ReadLog(string path)
		{
			try
			{
				using(FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
				using(StreamReader sr = new StreamReader(fs, Encoding.UTF8))
					return sr.ReadToEnd();
			}
			catch(IOException) { return ""; }
		}

		// «Script error, "<ресурс>/:<путь>" line N:» и текст до пустой строки. Файл из src/ — полным путём (для вкладки).
		internal static List<CompilerError> ParseErrors(string log, string src)
		{
			List<CompilerError> list = new List<CompilerError>();
			string[] lines = log.Replace("\r\n", "\n").Split('\n');
			string srcnorm = src.Replace('\\', '/').TrimEnd('/');
			for(int i = 0; i < lines.Length; i++)
			{
				Match m = ScriptErrorRe.Match(lines[i].Trim());
				if(!m.Success) continue;
				StringBuilder text = new StringBuilder();
				for(int j = i + 1; j < lines.Length && lines[j].Trim().Length > 0 && !lines[j].StartsWith("Script error"); j++)
					text.Append(text.Length > 0 ? " " : "").Append(lines[j].Trim());
				// «папка/:путь» у папки-ресурса, «архив.pk3:путь» у архива (двоеточие после буквы диска — не разделитель)
				string full = m.Groups["full"].Value.Replace('\\', '/');
				int sep = full.IndexOf("/:", StringComparison.Ordinal);
				if(sep < 0) sep = full.LastIndexOf(':') > 1 ? full.LastIndexOf(':') : -1;
				string res = sep >= 0 ? full.Substring(0, sep).TrimEnd('/') : "";
				string path = sep >= 0 ? full.Substring(sep + (full[sep] == '/' ? 2 : 1)) : full;
				string file = string.Equals(res, srcnorm, StringComparison.OrdinalIgnoreCase)
					? FindFile(src, path) : res + ":" + path;
				CompilerError e = new CompilerError(text.ToString(), file, int.Parse(m.Groups["line"].Value) - 1);
				if(!list.Any(x => x.filename == e.filename && x.linenumber == e.linenumber && x.description == e.description)) list.Add(e);
			}
			return list;
		}

		// Путь в папке без учёта регистра (GZDoom пишет имена лампов в нижнем регистре)
		private static string FindFile(string root, string rel)
		{
			string cur = root;
			foreach(string part in rel.Split('/').Where(s => s.Length > 0))
			{
				string next = Directory.Exists(cur) ? Directory.EnumerateFileSystemEntries(cur)
					.FirstOrDefault(e => string.Equals(Path.GetFileName(e), part, StringComparison.OrdinalIgnoreCase)) : null;
				cur = next ?? Path.Combine(cur, part);
			}
			return cur;
		}

		#endregion
	}
}
