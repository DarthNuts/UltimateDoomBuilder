#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using CodeImp.DoomBuilder.Config;
using CodeImp.DoomBuilder.Controls;
using CodeImp.DoomBuilder.Data;
using CodeImp.DoomBuilder.GZBuilder.Data;
using CodeImp.DoomBuilder.IO;

#endregion

namespace CodeImp.DoomBuilder.ZTProject
{
	// Первая настройка UDB у нового человека (ZT/design-setup.md): файл setup.json от скрипта ZT-Setup (папка проекта и папки
	// игры), игровая конфигурация движка («GZDoom: Doom 2 (UDMF)» или «UZDoom: Doom 2 (UDMF)») по папке игры и параметры карты
	// проекта без окна при первом открытии. У владельца всё уже настроено руками — тогда здесь ничего не меняется.
	public partial class BuilderPlug
	{
		#region ================== Constants and variables

		private const string TESTPARAMS = "-iwad \"%WP\" -skill \"%S\" -file \"%AP\" \"%F\" +map %L %NM";
		private Timer setuptimer;

		private static string SetupFile
		{
			get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZTWorkbench", "setup.json"); }
		}

		#endregion

		#region ================== Init

		private void InitSetup()
		{
			setupgamemenu = new ToolStripMenuItem("Настроить игру по папке GZDoom…", null, (s, e) => SetupGameAction());
			menu.DropDownItems.Add(setupgamemenu);
			// setup.json — после запуска UDB (окно и игровые конфигурации уже есть)
			setuptimer = new Timer { Interval = 1000 };
			setuptimer.Tick += (s, e) => { setuptimer.Stop(); ApplySetupFile(); };
			setuptimer.Start();
		}

		private void DisposeSetup()
		{
			if(setuptimer != null) { setuptimer.Stop(); setuptimer.Dispose(); setuptimer = null; }
		}

		#endregion

		#region ================== Setup file

		// setup.json (пишет ZT-Setup.ps1): {"projectdir": "...", "gzdoomdir": "...", "uzdoomdir": "...", "engine": "gzdoom"} —
		// любые ключи по желанию; применяется один раз, затем переименовывается в setup.applied.json; повторный запуск скрипта
		// применяет заново
		private void ApplySetupFile()
		{
			string path = SetupFile;
			if(!File.Exists(path)) return;
			List<string> done = new List<string>(), problems = new List<string>();
			try
			{
				Dictionary<string, object> d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
				object v;
				string pd = d.TryGetValue("projectdir", out v) ? v as string : null;
				string engine = d.TryGetValue("engine", out v) ? v as string : null;

				if(!string.IsNullOrEmpty(pd))
				{
					if(ProjectMap.IsProjectDir(pd))
					{
						ProjectDir = Path.GetFullPath(pd);
						UpdateBranchLabel();
						done.Add("папка проекта — " + ProjectDir + " (ветка " + ReadBranch(ProjectDir) + ")");
					}
					else problems.Add("в папке " + pd + " нет проекта (" + ProjectMap.MANIFEST + ")");
				}
				foreach(EngineProfile e in ENGINES)
				{
					string gz = d.TryGetValue(e.DirSetting, out v) ? v as string : null;
					if(string.IsNullOrEmpty(gz)) continue;
					if(File.Exists(Path.Combine(gz, e.Exe)))
					{
						General.Settings.WritePluginSetting(e.DirSetting, Path.GetFullPath(gz));
						done.Add("папка " + e.Title + " — " + Path.GetFullPath(gz));
						done.Add(EnsureGameConfig(e, gz, true) ?? "игровая конфигурация " + e.Title + " уже настроена");
					}
					else problems.Add("в папке " + gz + " нет " + e.Exe);
				}
				if(!string.IsNullOrEmpty(engine))
				{
					EngineProfile e = EngineById(engine);
					if(e != null) { General.Settings.WritePluginSetting("ztengine", e.Id); done.Add("движок — " + e.Title); }
					else problems.Add("неизвестный движок «" + engine + "»");
				}
				UpdateEngineUi();
				General.SaveSettings();

				string applied = Path.Combine(Path.GetDirectoryName(path), "setup.applied.json");
				if(File.Exists(applied)) File.Delete(applied);
				File.Move(path, applied);
			}
			catch(Exception ex)
			{
				problems.Add("setup.json не прочитан: " + ex.Message);
			}

			string text = "ZT: первая настройка UDB.\n\n" +
			              (done.Count > 0 ? "Сделано:\n- " + string.Join("\n- ", done) + "\n\n" : "") +
			              (problems.Count > 0 ? "Не получилось:\n- " + string.Join("\n- ", problems) + "\n\n" : "") +
			              "Дальше: ZT → «Получить сборку», затем ZT → «Открыть карту проекта…».";
			General.WriteLogLine(text);
			MessageBox.Show(General.MainWindow, text, "ZT", MessageBoxButtons.OK,
				problems.Count > 0 ? MessageBoxIcon.Warning : MessageBoxIcon.Information);
		}

		#endregion

		#region ================== Game configuration

		// ZT → «Настроить игру по папке <движок>…»: выбрать папку игры выбранного движка и заново собрать ресурсы и движок для
		// теста его игровой конфигурации
		private void SetupGameAction()
		{
			EngineProfile eng = CurrentEngine;
			FolderSelectDialog fd = new FolderSelectDialog { Title = "ZT: папка " + eng.Title + " (где " + eng.Exe + " и ZeroTolerance.bat)" };
			string old = General.Settings.ReadPluginSetting(eng.DirSetting, "");
			if(Directory.Exists(old)) fd.InitialDirectory = old;
			if(!fd.ShowDialog(General.Interface.Handle) || string.IsNullOrEmpty(fd.FileName)) return;
			string gz = fd.FileName;
			if(!File.Exists(Path.Combine(gz, eng.Exe)))
			{
				General.ShowWarningMessage("ZT: в папке " + gz + " нет " + eng.Exe + ".", MessageBoxButtons.OK);
				return;
			}
			General.Settings.WritePluginSetting(eng.DirSetting, gz);
			string r = EnsureGameConfig(eng, gz, true) ?? "игровая конфигурация уже такая";
			General.SaveSettings();
			UpdateEngineUi();
			if(General.Map != null && General.Editing.Mode != null && !General.Editing.Mode.Attributes.Volatile)
				General.Actions.InvokeAction("builder_reloadresources");
			MessageBox.Show(General.MainWindow, "ZT: " + r + ".", "ZT", MessageBoxButtons.OK, MessageBoxIcon.Information);
		}

		// Игровая конфигурация движка («GZDoom: Doom 2 (UDMF)» / «UZDoom: Doom 2 (UDMF)») по папке игры. Ресурсы: базовый pk3
		// движка (не для теста), IWAD (doom2.wad, иначе freedoom2.wad), сторонние файлы из ZeroTolerance.bat по порядку,
		// ZeroTolerance.pk3 последним (у карт проекта его заменяет src/); движок для теста — exe этой папки. full = false —
		// только дописать недостающее (ZeroTolerance.pk3 после «Получить сборку», движок, если не задан): настроенное человеком
		// не трогается. Итог — строкой; null — ничего не менялось.
		internal static string EnsureGameConfig(EngineProfile eng, string gz, bool full)
		{
			if(string.IsNullOrEmpty(gz) || !Directory.Exists(gz)) return null;
			if(!General.ConfigurationInfoExist(eng.GameConfig)) return "нет игровой конфигурации " + eng.GameConfig;
			ConfigurationInfo ci = General.GetConfigurationInfo(eng.GameConfig);
			List<string> changes = new List<string>();
			full = full || !GameConfigReady(eng);      // в конфигурации нет даже IWAD — её никто не настраивал: собрать целиком

			string pk3 = Path.Combine(gz, BUILD_PK3);
			if(full)
			{
				DataLocationList list = new DataLocationList();
				string gzpk3 = Path.Combine(gz, eng.BasePk3);
				if(File.Exists(gzpk3)) list.Add(new DataLocation(DataLocation.RESOURCE_PK3, gzpk3, false, false, true, new List<string> { eng.Id }));
				string iwad = new[] { "doom2.wad", "freedoom2.wad" }.Select(n => Path.Combine(gz, n)).FirstOrDefault(File.Exists);
				if(iwad != null) list.Add(Resource(iwad));
				foreach(string f in BatFiles(eng, gz)) list.Add(Resource(f));
				if(File.Exists(pk3)) list.Add(Resource(pk3));

				string before = string.Join("|", ci.Resources.Select(r => r.location + "*" + r.notfortesting));
				string after = string.Join("|", list.Select(r => r.location + "*" + r.notfortesting));
				if(before != after)
				{
					ci.Resources.Clear();
					ci.Resources.AddRange(list);
					changes.Add("ресурсы: " + string.Join(", ", list.Select(r => Path.GetFileName(r.location))) +
					            (iwad == null ? " (нет doom2.wad и freedoom2.wad!)" : "") +
					            (File.Exists(pk3) ? "" : " (" + BUILD_PK3 + " добавится после «Получить сборку»)"));
				}
			}
			else if(File.Exists(pk3) && !ci.Resources.Any(r => string.Equals(Path.GetFileName(r.location), BUILD_PK3, StringComparison.OrdinalIgnoreCase)))
			{
				ci.Resources.Add(Resource(pk3));
				changes.Add(BUILD_PK3 + " — в ресурсы");
			}

			string exe = Path.Combine(gz, eng.Exe);
			if(File.Exists(exe))
			{
				if(ci.TestEngines.Count == 0) { ci.TestEngines.Add(new EngineInfo()); ci.CurrentEngineIndex = 0; }
				EngineInfo e = ci.TestEngines[ci.CurrentEngineIndex];
				bool unset = string.IsNullOrEmpty(e.TestProgram) || !File.Exists(e.TestProgram);
				if(unset || full && !string.Equals(e.TestProgram, exe, StringComparison.OrdinalIgnoreCase))
				{
					e.TestProgram = exe;
					e.TestProgramName = eng.Id;
					if(string.IsNullOrEmpty(e.TestParameters) || full) e.TestParameters = TESTPARAMS;
					changes.Add("тест карты — " + exe);
				}
			}

			if(changes.Count == 0) return null;
			ci.Enabled = true;
			ci.Changed = true;
			ci.SaveSettings();
			string text = "игровая конфигурация «" + ci.Name + "»: " + string.Join("; ", changes);
			General.WriteLogLine("ZT: " + text);
			return text;
		}

		private static DataLocation Resource(string path)
		{
			int type = path.EndsWith(".wad", StringComparison.OrdinalIgnoreCase) ? DataLocation.RESOURCE_WAD : DataLocation.RESOURCE_PK3;
			return new DataLocation(type, path, false, false, false, new List<string>());
		}

		// Сторонние файлы из ZeroTolerance.bat (без ZeroTolerance.wad/.pk3) — те, что есть в папке игры
		private static List<string> BatFiles(EngineProfile eng, string gz)
		{
			List<string> list = new List<string>();
			try
			{
				foreach(string a in LaunchArgs(eng, gz, "?src"))
				{
					if(a.StartsWith("-") || a.StartsWith("+") || a == "?src") continue;
					string p = Path.IsPathRooted(a) ? a : Path.Combine(gz, a);
					if(File.Exists(p) && !Path.GetFileName(p).StartsWith("ZeroTolerance.", StringComparison.OrdinalIgnoreCase) && !list.Contains(p)) list.Add(p);
				}
			}
			catch(InvalidOperationException) { }     // нет ZeroTolerance.bat — только IWAD и мод
			return list;
		}

		// Конфигурация готова для карт проекта без окна параметров: есть IWAD и движок для теста
		internal static bool GameConfigReady(EngineProfile eng)
		{
			if(!General.ConfigurationInfoExist(eng.GameConfig)) return false;
			ConfigurationInfo ci = General.GetConfigurationInfo(eng.GameConfig);
			return ci.Resources.Any(r => r.location != null && Path.GetFileName(r.location).EndsWith("doom2.wad", StringComparison.OrdinalIgnoreCase));
		}

		// Первое открытие карты проекта: .dbs рядом с временным WAD — игровая конфигурация выбранного движка и компилятор
		// скриптов по умолчанию (как выбрало бы окно параметров). false — конфигурация не готова: будет окно параметров UDB
		internal static bool WriteDefaultDbs(ProjectMap pm)
		{
			string dbs = Path.ChangeExtension(pm.WadPath, ".dbs");
			if(File.Exists(dbs)) return true;
			EngineProfile eng = CurrentEngine;
			if(!GameConfigReady(eng)) return false;
			ConfigurationInfo ci = General.GetConfigurationInfo(eng.GameConfig);
			Configuration cfg = new Configuration(true);
			cfg.WriteSetting("type", "Doom Builder Map Settings Configuration");
			cfg.WriteSetting("gameconfig", eng.GameConfig);
			cfg.WriteSetting("strictpatches", 1);
			cfg.WriteSetting("maps." + pm.MapName + ".scriptcompiler", ci.DefaultScriptCompiler ?? "");
			return cfg.SaveConfiguration(dbs);
		}

		#endregion
	}
}
