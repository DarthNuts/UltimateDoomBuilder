#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using CodeImp.DoomBuilder.ZTProject.Dap;

#endregion

namespace CodeImp.DoomBuilder.ZTProject
{
	// Отладка на ИИ-машине (ZT/uzdoom-plan.md §4, этап 4): игру запускает ~/.zt/uzdbg.py по ssh (рабочая копия
	// пользователя машины — то, что правит Claude, решение 6; экран Xvfb), порт отладчика — туннелем ssh -L на этот ПК,
	// тот же ssh несёт вывод игры. Снимок — ffmpeg x11grab, клавиши и консоль — xdotool, без ограничений (экран игры
	// никому не мешает). Пути точек — файлы src/ рабочей копии на машине.
	public partial class BuilderPlug
	{
		#region ================== Variables

		private const int REMOTE_LOCAL_PORT = 19121;    // свой порт на ПК для туннеля (19021 — у local)
		private static string uzdbgscript;
		private static readonly object RemoteInput = new object();     // клавиши и консоль разных вызовов не перемешивать

		internal static string UzdbgScript
		{
			get { return uzdbgscript ?? (uzdbgscript = ResourceText("uzdbg.py")); }
		}

		#endregion

		#region ================== Start

		// Запуск (launch) или подключение (attach) на машине. Заполняет сеанс: туннель, вывод, пути src/ машины.
		// hold — карта, которую загрузить после установки точек (RemoteGo), или null.
		private DebugSession RemoteStart(DebugStartOptions o, out string hold, out Dictionary<string, object> info)
		{
			hold = null;
			List<string> ssh;
			string host, bare;
			if(!RemoteOf(ProjectDir, out ssh, out host, out bare)) throw new InvalidOperationException("сервер рабочей копии — не ИИ-машина по SSH: отладка на машине недоступна");
			DebugSession s;
			bool tail;
			if(o.Mode == "attach")
			{
				info = RemoteScript(ssh, host, CiInstall + WriteScript("uzdbg.py", UzdbgScript) + "exec python3 ~/.zt/uzdbg.py info" +
				                               (o.Port > 0 ? " --port " + o.Port.ToString(CultureInfo.InvariantCulture) : "") + "\n", 60000);
				int port = Convert.ToInt32(DebugSession.Get(info, "port"), CultureInfo.InvariantCulture);
				// через туннель подключение к закрытому порту «удаётся» (ssh принимает его сам) — проверить на машине
				if(!Convert.ToBoolean(DebugSession.Get(info, "port_listening") ?? false))
					throw new InvalidOperationException("на машине порт " + port + " никто не слушает — игры с отладчиком нет (dbg_start target remote, mode launch)");
				tail = Convert.ToBoolean(DebugSession.Get(info, "tail") ?? false);
				s = new DebugSession("remote", "attach", port, Convert.ToString(DebugSession.Get(info, "src")));
			}
			else
			{
				string map = string.IsNullOrEmpty(o.Map) ? (current != null && General.Map != null ? current.MapName : null) : o.Map.ToUpperInvariant();
				if(map != null && !System.Text.RegularExpressions.Regex.IsMatch(map, "^[A-Z0-9_]{1,8}$")) throw new ArgumentException("карта — до 8 букв, цифр и _: " + map);
				StringBuilder cmd = new StringBuilder("exec python3 ~/.zt/uzdbg.py start --wad " + o.Wad);
				if(map != null) cmd.Append(" --map " + map);
				if(o.FullGfx) cmd.Append(" --full-gfx");
				cmd.Append(" --wait " + Math.Max(30, o.WaitMs / 1000).ToString(CultureInfo.InvariantCulture));
				if(o.Args.Count > 0) cmd.Append(" -- " + string.Join(" ", o.Args.Select(ShQuote)));
				// UZDoom у пользователя ставится при первом запуске (решение 3); дальше — ничего не делает
				try
				{
					info = ParseDbg(RemoteRaw(ssh, host, "bash -s", CiInstall + WriteScript("uzdbg.py", UzdbgScript) +
					                          "bash ~/.zt/uzdoom.sh install >&2 || exit 1\n" + cmd + "\n", 15 * 60000, p => dbgstartproc = p));
				}
				catch(Exception)
				{
					if(!dbgcancel) throw;
					try { RemoteDbg(ssh, host, null, 30000, "stop"); } catch(Exception) { }
					throw new OperationCanceledException("запуск отладки отменён");
				}
				finally { dbgstartproc = null; }
				if(dbgcancel) { try { RemoteDbg(ssh, host, null, 30000, "stop"); } catch(Exception) { } throw new OperationCanceledException("запуск отладки отменён"); }
				s = new DebugSession("remote", "launch", Convert.ToInt32(DebugSession.Get(info, "port"), CultureInfo.InvariantCulture),
				                     Convert.ToString(DebugSession.Get(info, "src"))) { MapName = map };
				tail = true;
				hold = map;
			}
			s.Ssh = ssh;
			s.Host = host;
			s.ListFiles = () => RemoteFiles(ssh, host);
			try
			{
				s.LocalPort = FreePort(REMOTE_LOCAL_PORT);
				s.Tunnel = StartTunnel(s, tail);
				s.GameOutput = tail;
				DateTime end = DateTime.UtcNow.AddSeconds(20);
				while(s.Dap == null)
				{
					if(dbgcancel) throw new OperationCanceledException("запуск отладки отменён");
					if(DateTime.UtcNow > end) throw new InvalidOperationException("подключиться к отладчику через туннель не удалось за 20 с");
					s.Dap = DapClient.TryConnect("127.0.0.1", s.LocalPort, 3000);
					if(s.Dap == null) Thread.Sleep(300);
				}
			}
			catch(Exception)
			{
				RemoteCleanup(s, o.Mode == "launch");
				throw;
			}
			return s;
		}

		// Туннель ssh -L 127.0.0.1:<свой>:127.0.0.1:<порт игры>; он же несёт вывод игры (uzdbg.py tail — до конца игры)
		private static Process StartTunnel(DebugSession s, bool tail)
		{
			List<string> args = s.Ssh.Skip(1).Concat(new[]
			{
				"-o", "BatchMode=yes", "-o", "ExitOnForwardFailure=yes", "-o", "ServerAliveInterval=15",
				"-L", "127.0.0.1:" + s.LocalPort.ToString(CultureInfo.InvariantCulture) + ":127.0.0.1:" + s.Port.ToString(CultureInfo.InvariantCulture)
			}).ToList();
			if(tail) args.AddRange(new[] { "-n", s.Host, "python3 ~/.zt/uzdbg.py tail" });
			else args.AddRange(new[] { "-N", s.Host });
			ProcessStartInfo psi = new ProcessStartInfo(s.Ssh[0], string.Join(" ", args.Select(QuoteArg)))
			{
				UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
				RedirectStandardInput = !tail, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
			};
			StringBuilder err = new StringBuilder();
			Process p = new Process { StartInfo = psi };
			p.OutputDataReceived += (o, a) => { if(a.Data != null) s.AddLine(a.Data); };
			p.ErrorDataReceived += (o, a) => { if(a.Data != null) lock(err) if(err.Length < 8000) err.AppendLine(a.Data); };
			p.Start();
			p.BeginOutputReadLine();
			p.BeginErrorReadLine();
			DateTime end = DateTime.UtcNow.AddSeconds(20);
			while(!Listening(s.LocalPort))
			{
				if(p.HasExited) { lock(err) throw new InvalidOperationException("туннель ssh не поднялся: " + err.ToString().Trim()); }
				if(DateTime.UtcNow > end) { try { p.Kill(); } catch(Exception) { } throw new InvalidOperationException("туннель ssh не поднялся за 20 с"); }
				Thread.Sleep(100);
			}
			return p;
		}

		// Слушает ли кто-то 127.0.0.1:port (без подключения: подключение через туннель занимает отладчик игры)
		private static bool Listening(int port)
		{
			return IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpListeners().Any(e => e.Port == port && IPAddress.IsLoopback(e.Address));
		}

		// Отпустить удержание: игра на машине грузит карту
		private static void RemoteGo(DebugSession s, string map, int skill)
		{
			RemoteDbg(s.Ssh, s.Host, null, 60000, "go --map " + map + (skill > 0 ? " --skill " + skill.ToString(CultureInfo.InvariantCulture) : ""));
		}

		// Конец сеанса: туннель закрыть; запущенную нами игру на машине — тоже (stop — уборка и при уже закрытой игре)
		private static void RemoteCleanup(DebugSession s, bool stopgame)
		{
			KillTunnel(s);
			if(stopgame && s.Ssh != null) try { RemoteDbg(s.Ssh, s.Host, null, 30000, "stop"); } catch(Exception) { }
		}

		private static void KillTunnel(DebugSession s)
		{
			Process t = s.Tunnel;
			if(t == null) return;
			try { if(!t.HasExited) t.Kill(); } catch(Exception) { }
		}

		#endregion

		#region ================== Game window

		internal static byte[] RemoteShot(DebugSession s)
		{
			string o = RemoteRaw(s.Ssh, s.Host, "python3 ~/.zt/uzdbg.py shot", null, 60000);
			string line = o.Split('\n').FirstOrDefault(l => l.StartsWith("ZTPNG ", StringComparison.Ordinal));
			if(line == null) { ParseDbg(o); throw new InvalidOperationException("снимок не пришёл"); }
			return Convert.FromBase64String(line.Substring(6).Trim());
		}

		internal static string RemoteKeys(DebugSession s, string keys, int gapms)
		{
			lock(RemoteInput)
			{
				Dictionary<string, object> r = RemoteDbg(s.Ssh, s.Host, keys, 150000, "keys --gap " + Math.Max(20, gapms).ToString(CultureInfo.InvariantCulture));
				return Convert.ToString(DebugSession.Get(r, "result"));
			}
		}

		internal static string RemoteConsole(DebugSession s, string command, bool close)
		{
			lock(RemoteInput)
			{
				Dictionary<string, object> r = RemoteDbg(s.Ssh, s.Host, command, 60000, "console" + (close ? "" : " --keep-open"));
				return Convert.ToString(DebugSession.Get(r, "result"));
			}
		}

		#endregion

		#region ================== ssh

		// Файлы src/ рабочей копии на машине (пути внутри src/) — для перевода путей точек и стека
		private static List<string> RemoteFiles(List<string> ssh, string host)
		{
			string o = RemoteRaw(ssh, host, "python3 ~/.zt/uzdbg.py files", null, 60000);
			List<string> files = o.Split('\n').Where(l => l.StartsWith("ZTFILE ", StringComparison.Ordinal)).Select(l => l.Substring(7).TrimEnd('\r')).ToList();
			if(files.Count == 0) ParseDbg(o);
			return files;
		}

		// uzdbg.py: команда (args — уже проверенные слова; stdin — текст для keys/console) или сценарий bash (RemoteScript).
		// Ответ — ZTDBG {json}; ok false — исключение с текстом ошибки.
		private static Dictionary<string, object> RemoteDbg(List<string> ssh, string host, string stdin, int ms, string args)
		{
			return ParseDbg(RemoteRaw(ssh, host, "python3 ~/.zt/uzdbg.py " + args, stdin, ms));
		}

		private static Dictionary<string, object> RemoteScript(List<string> ssh, string host, string script, int ms)
		{
			return ParseDbg(RemoteRaw(ssh, host, "bash -s", script, ms));
		}

		private static Dictionary<string, object> ParseDbg(string o)
		{
			string line = o.Split('\n').Select(l => l.TrimEnd('\r')).LastOrDefault(l => l.StartsWith("ZTDBG ", StringComparison.Ordinal));
			if(line == null) throw new InvalidOperationException("машина не ответила: " + Last(o, 15));
			Dictionary<string, object> d = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(line.Substring(6));
			if(!Convert.ToBoolean(DebugSession.Get(d, "ok") ?? false))
			{
				string text = Convert.ToString(DebugSession.Get(d, "error"));
				object outp = DebugSession.Get(d, "output");
				if(outp is System.Collections.IEnumerable && !(outp is string))
					text += "\nвывод:\n" + string.Join("\n", ((System.Collections.IEnumerable)outp).Cast<object>().Select(Convert.ToString));
				throw new InvalidOperationException(text);
			}
			return d;
		}

		private static string Last(string text, int n)
		{
			string[] lines = (text ?? "").Replace("\r\n", "\n").Trim().Split('\n');
			return string.Join("\n", lines.Skip(Math.Max(0, lines.Length - n)));
		}

		// ssh <host> <команда>: stdout вместе с stderr (ошибки ssh), без исключения по коду выхода — его разбирает ParseDbg
		private static string RemoteRaw(List<string> ssh, string host, string command, string stdin, int ms, Action<Process> started = null)
		{
			List<string> args = ssh.Skip(1).Concat(new[] { "-o", "BatchMode=yes" }).ToList();
			if(stdin == null) args.Add("-n");
			args.Add(host);
			args.Add(command);
			ProcessStartInfo psi = new ProcessStartInfo(ssh[0], string.Join(" ", args.Select(QuoteArg)))
			{
				UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
				RedirectStandardInput = stdin != null, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
			};
			using(Process p = Process.Start(psi))
			{
				if(started != null) started(p);
				Task<string> err = p.StandardError.ReadToEndAsync();
				Task<string> outp = p.StandardOutput.ReadToEndAsync();
				if(stdin != null)
				{
					// UTF-8 байтами: StandardInput .NET Framework пишет в кодовой странице консоли и портит кириллицу.
					// ssh упал сразу (ключ, адрес) — труба закрыта: причина — в его stderr, его и вернуть
					byte[] b = Encoding.UTF8.GetBytes(stdin.Replace("\r\n", "\n"));
					try { p.StandardInput.BaseStream.Write(b, 0, b.Length); p.StandardInput.Close(); }
					catch(IOException) { }
				}
				if(!p.WaitForExit(ms))
				{
					try { p.Kill(); } catch(Exception) { }
					throw new TimeoutException("машина не ответила за " + ms / 1000 + " с");
				}
				p.WaitForExit();
				return outp.Result + "\n" + err.Result;
			}
		}

		// Слово для bash в одинарных кавычках
		private static string ShQuote(string s)
		{
			return "'" + s.Replace("'", "'\\''") + "'";
		}

		#endregion
	}
}
