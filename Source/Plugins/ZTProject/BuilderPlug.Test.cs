#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows.Forms;
using CodeImp.DoomBuilder.Actions;
using CodeImp.DoomBuilder.Map;
using CodeImp.DoomBuilder.Windows;
using CodeImp.DoomBuilder.ZT;

#endregion

namespace CodeImp.DoomBuilder.ZTProject
{
	// Тест карты в игре по порядку загрузки мода (ZT/workbench-plan.md, этап 6): карта из UDB (со скомпилированными
	// скриптами) — во временный WAD, движок (выбранный в ZT → Движок) — с аргументами ZeroTolerance.bat, где собранный pk3
	// заменён папкой src/ рабочей копии, тестовый WAD — последним (перекрывает карту из ZeroTolerance.wad). Правки src/
	// проверяются в игре без сборки pk3. Встроенный Test Map UDB (F9) — с ресурсами игровой конфигурации движка.
	public partial class BuilderPlug
	{
		#region ================== Action

		[BeginAction("zttestmap")]
		private void TestMapAction()
		{
			string msg = TestMap();
			if(msg != null) General.Interface.DisplayStatus(StatusType.Warning, "ZT: " + msg);
		}

		// null — игра запущена; иначе — почему нет. log — куда движок пишет лог (для проверки агентом).
		internal string TestMap() { string log; return TestMap(null, out log); }

		internal string TestMap(string engine, out string log)
		{
			log = null;
			if(General.Map == null || current == null) return "открыта не карта проекта";
			EngineProfile e;
			try { e = EngineFor(engine); }
			catch(ArgumentException ex) { return ex.Message; }
			string gz = EngineDir(e, true);
			if(gz == null || !File.Exists(Path.Combine(gz, e.Exe))) return "нет " + e.Exe + " в папке " + e.Title + " (ZT → Движок)";
			List<string> modargs;
			try { modargs = LaunchArgs(e, gz, Path.Combine(current.ProjectDir, "src")); }
			catch(Exception ex) { return ex.Message; }

			string tmp = Path.Combine(Path.GetTempPath(), "ZTWorkbench-test");
			string wad;
			string err = SaveTestWad(tmp, out wad);
			if(err != null) return err;
			log = Path.Combine(tmp, "test.log");

			List<string> args = new List<string>(modargs) { "-file", wad, "+map", current.MapName };
			if(!e.ConsoleToStdout) args.AddRange(new[] { "+logfile", log });
			ProcessStartInfo psi = new ProcessStartInfo(Path.Combine(gz, e.Exe), string.Join(" ", args.Select(QuoteArg)))
			{
				WorkingDirectory = gz, UseShellExecute = !e.ConsoleToStdout
			};
			StreamWriter writer = null;
			if(e.ConsoleToStdout)
			{
				// UZDoom: лог — его stdout в файл (+logfile UZDoom пишет только в рабочую папку, то есть в папку игры)
				psi.RedirectStandardOutput = true;
				psi.RedirectStandardError = true;
				psi.StandardOutputEncoding = Encoding.UTF8;
				psi.StandardErrorEncoding = Encoding.UTF8;
				writer = new StreamWriter(new FileStream(log, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete), new UTF8Encoding(false)) { AutoFlush = true };
			}
			Process p = Process.Start(psi);
			if(writer != null)
			{
				DataReceivedEventHandler h = (s, a) => { if(a.Data != null) lock(writer) writer.WriteLine(a.Data); };
				p.OutputDataReceived += h;
				p.ErrorDataReceived += h;
				p.BeginOutputReadLine();
				p.BeginErrorReadLine();
			}
			General.WriteLogLine("ZT: тест карты " + current.MapName + ": " + e.Exe + " " + psi.Arguments);
			General.Interface.DisplayStatus(StatusType.Info, "ZT: тест карты " + current.MapName + " в " + e.Title + " — порядок мода, src/ вместо pk3");
			Task.Run(() =>
			{
				try { p.WaitForExit(); } catch(Exception) { }
				if(writer != null) lock(writer) writer.Dispose();
				try { File.Delete(wad); } catch(Exception) { }
			});
			return null;
		}

		// Открытая карта проекта — во временный WAD в папке dir, как у Test Map UDB (скрипты компилируются; ошибки — в
		// редакторе скриптов). null — сохранена; иначе — почему нет. Только в потоке интерфейса.
		internal string SaveTestWad(string dir, out string wad)
		{
			wad = null;
			if(General.Map == null || current == null) return "открыта не карта проекта";
			Directory.CreateDirectory(dir);
			string path = Path.Combine(dir, current.MapName + ".wad");
			try { if(File.Exists(path)) File.Delete(path); }
			catch(IOException) { return "временный WAD занят — закрыта ли прошлая игра?"; }
			Cursor.Current = Cursors.WaitCursor;
			General.Plugins.OnMapSaveBegin(SavePurpose.Testing);
			bool saved = General.Map.SaveMap(path, SavePurpose.Testing);
			General.Plugins.OnMapSaveEnd(SavePurpose.Testing);
			Cursor.Current = Cursors.Default;
			if(!saved) return "карта не сохранилась для теста";
			if(General.Map.Errors.Count > 0)
			{
				ZTMapTools.ShowScriptErrors(General.Map.Errors.ToList());
				return "ошибки в скриптах карты — игра не запущена";
			}
			wad = path;
			return null;
		}

		#endregion
	}
}
