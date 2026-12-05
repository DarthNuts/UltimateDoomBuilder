#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Windows.Forms;
using CodeImp.DoomBuilder.Controls;
using CodeImp.DoomBuilder.Data;
using CodeImp.DoomBuilder.Editing;
using CodeImp.DoomBuilder.Geometry;
using CodeImp.DoomBuilder.Map;
using CodeImp.DoomBuilder.Windows;
using CodeImp.DoomBuilder.ZT;

#endregion

namespace CodeImp.DoomBuilder.ZTProject
{
	// Движок игры: GZDoom или UZDoom (ZT/uzdoom-plan.md §2). Мод один — src/ и WAD общие; от движка зависят папка игры
	// (exe, базовый pk3, ini, ZeroTolerance.bat), игровая конфигурация UDB для карт проекта, проверка скриптов, тест карты,
	// «Получить сборку» и проверки после «Отправить» на машине (там выбор — в ~/.zt/engine).
	internal sealed class EngineProfile
	{
		public string Id;               // gzdoom / uzdoom — в настройках, MCP и на машине
		public string Title;
		public string Exe;
		public string BasePk3;          // архив движка: ресурсы игры, не для теста
		public string Ini;              // ini игры — проверка и тест получают его временную копию
		public string GameConfig;       // игровая конфигурация UDB для карт проекта
		public string DirSetting;       // папка игры в настройках плагина
		public bool ConsoleToStdout;    // UZDoom: вывод консоли — в stdout; +logfile пишет только «log-<имя>.txt» в рабочую папку
	}

	public partial class BuilderPlug
	{
		#region ================== Profiles

		internal static readonly EngineProfile GZDOOM = new EngineProfile
		{
			Id = "gzdoom", Title = "GZDoom", Exe = "gzdoom.exe", BasePk3 = "gzdoom.pk3", Ini = "GZDoom_portable.ini",
			GameConfig = "GZDoom_DoomUDMF.cfg", DirSetting = "gzdoomdir"
		};

		internal static readonly EngineProfile UZDOOM = new EngineProfile
		{
			Id = "uzdoom", Title = "UZDoom", Exe = "uzdoom.exe", BasePk3 = "uzdoom.pk3", Ini = "uzdoom_portable.ini",
			GameConfig = "UZDoom_DoomUDMF.cfg", DirSetting = "uzdoomdir", ConsoleToStdout = true
		};

		internal static readonly EngineProfile[] ENGINES = { GZDOOM, UZDOOM };

		internal static EngineProfile EngineById(string id)
		{
			return ENGINES.FirstOrDefault(e => string.Equals(e.Id, (id ?? "").Trim(), StringComparison.OrdinalIgnoreCase));
		}

		// Выбранный движок (ZT → Движок)
		internal static EngineProfile CurrentEngine
		{
			get { return EngineById(General.Settings.ReadPluginSetting("ztengine", GZDOOM.Id)) ?? GZDOOM; }
		}

		// Проверки — на обоих движках (решение 4 плана: по умолчанию только на выбранном)
		internal static bool CheckBoth
		{
			get { return General.Settings.ReadPluginSetting("ztcheckboth", false); }
			set { General.Settings.WritePluginSetting("ztcheckboth", value); }
		}

		// Движки проверки: null — выбранный (или оба по опции), "both" — оба, иначе — названный
		internal static List<EngineProfile> EnginesFor(string which)
		{
			if(string.IsNullOrEmpty(which)) return CheckBoth ? ENGINES.ToList() : new List<EngineProfile> { CurrentEngine };
			if(string.Equals(which, "both", StringComparison.OrdinalIgnoreCase)) return ENGINES.ToList();
			EngineProfile e = EngineById(which);
			if(e == null) throw new ArgumentException("неизвестный движок «" + which + "» (gzdoom, uzdoom, both)");
			return new List<EngineProfile> { e };
		}

		internal static EngineProfile EngineFor(string which)
		{
			if(string.IsNullOrEmpty(which)) return CurrentEngine;
			EngineProfile e = EngineById(which);
			if(e == null) throw new ArgumentException("неизвестный движок «" + which + "» (gzdoom, uzdoom)");
			return e;
		}

		// Строка выбора для машины (~/.zt/engine и ci.sh): «uzdoom» или «uzdoom both»
		private static string RemoteEngineLine { get { return CurrentEngine.Id + (CheckBoth ? " both" : ""); } }

		#endregion

		#region ================== Variables

		private ToolStripMenuItem enginemenu;
		private ToolStripMenuItem checkbothmenu;
		private ToolStripMenuItem setupgamemenu;
		private ToolStripMenuItem checkmenu;      // «Проверить скрипты мода (…)» — создаёт InitSrc
		private ToolStripMenuItem testmenu;       // «Тест карты в игре (…)»
		private ToolStripStatusLabel enginelabel;
		private ToolStripSeparator engineseparator;
		private volatile bool uzinstalling;

		#endregion

		#region ================== Interface

		private void InitEngine()
		{
			enginemenu = new ToolStripMenuItem("Движок");
			foreach(EngineProfile e in ENGINES)
			{
				EngineProfile engine = e;
				enginemenu.DropDownItems.Add(new ToolStripMenuItem(e.Title, null, (s, a) => SwitchEngineAction(engine)) { Tag = e });
			}
			enginemenu.DropDownItems.Add(new ToolStripSeparator());
			checkbothmenu = new ToolStripMenuItem("Проверять на обоих движках", null, (s, a) =>
			{
				CheckBoth = !CheckBoth;
				General.SaveSettings();
				UpdateEngineUi();
				WriteRemoteEngine();
			}) { ToolTipText = "Проверка скриптов в UDB и проверки на машине после «Отправить» — на GZDoom и UZDoom" };
			enginemenu.DropDownItems.Add(checkbothmenu);
			enginemenu.DropDownItems.Add(new ToolStripSeparator());
			enginemenu.DropDownItems.Add(new ToolStripMenuItem("Установить UZDoom на машину", null, (s, a) =>
			{
				string r = InstallRemoteUzdoom(null);
				if(r != null) General.Interface.DisplayStatus(StatusType.Info, "ZT: " + r);
			}) { ToolTipText = "UZDoom 5.0.3 в ~/.zt/uzdoom своего пользователя на машине (проверки после «Отправить» ставят его и сами)" });
			// После «Папка проекта…»
			int i = 0;
			while(i < menu.DropDownItems.Count && menu.DropDownItems[i].Text != "Папка проекта…") i++;
			menu.DropDownItems.Insert(Math.Min(i + 1, menu.DropDownItems.Count), enginemenu);

			// «Движок: UZDoom» — в строке состояния перед веткой: конфигурация | Движок: UZDoom | Ветка: dev | …
			enginelabel = new ToolStripStatusLabel { Margin = new Padding(4, 3, 4, 2) };
			engineseparator = new ToolStripSeparator();
			General.MainWindow.AddStatusItem(enginelabel);
			General.MainWindow.AddStatusItem(engineseparator);
			UpdateEngineUi();
		}

		private void DisposeEngine()
		{
			if(enginelabel != null) General.MainWindow.RemoveStatusItem(enginelabel);
			if(engineseparator != null) General.MainWindow.RemoveStatusItem(engineseparator);
		}

		private void UpdateEngineUi()
		{
			EngineProfile cur = CurrentEngine;
			bool both = CheckBoth;
			if(enginemenu != null)
			{
				enginemenu.Text = "Движок: " + cur.Title;
				foreach(ToolStripItem it in enginemenu.DropDownItems)
				{
					ToolStripMenuItem mi = it as ToolStripMenuItem;
					if(mi != null && mi.Tag is EngineProfile) mi.Checked = mi.Tag == cur;
				}
			}
			if(checkbothmenu != null) checkbothmenu.Checked = both;
			if(checkmenu != null) checkmenu.Text = "Проверить скрипты мода (" + (both ? "GZDoom и UZDoom" : cur.Title) + ")";
			if(testmenu != null) testmenu.Text = "Тест карты в игре (" + cur.Title + ", порядок мода, src/)";
			if(setupgamemenu != null) setupgamemenu.Text = "Настроить игру по папке " + cur.Title + "…";
			if(enginelabel != null)
			{
				enginelabel.Text = "Движок: " + cur.Title;
				string dir = General.Settings.ReadPluginSetting(cur.DirSetting, "");
				enginelabel.ToolTipText = "ZT: игра — " + (dir.Length > 0 ? dir : "папка не выбрана") +
				                          (both ? "\nпроверки — на GZDoom и UZDoom" : "\nпроверки — на " + cur.Title) +
				                          "\nсменить — ZT → Движок";
			}
		}

		private void SwitchEngineAction(EngineProfile e)
		{
			string r = SwitchEngine(e, true);
			if(r != null) General.Interface.DisplayStatus(StatusType.Info, "ZT: " + r);
		}

		#endregion

		#region ================== Switch

		// Выбрать движок. interactive — можно спросить папку игры окном (из MCP — нельзя). Открытая карта проекта
		// перечитывается с игровой конфигурацией нового движка (несохранённые правки сначала сохраняются, как при «Получить»).
		// Итог — строкой; исключение — не вышло.
		internal string SwitchEngine(EngineProfile e, bool interactive)
		{
			string dir = EngineDir(e, interactive);
			if(dir == null) throw new InvalidOperationException("папка " + e.Title + " не выбрана" +
				(interactive ? "" : " — ZT → Движок → " + e.Title + " в UDB (или zt_engine с dir)"));
			if(!File.Exists(Path.Combine(dir, e.Exe))) throw new InvalidOperationException("в папке " + dir + " нет " + e.Exe);
			if(!SaveProjectMap()) throw new InvalidOperationException("карта не сохранена — движок не переключён");

			bool changed = CurrentEngine != e;
			General.Settings.WritePluginSetting("ztengine", e.Id);
			List<string> notes = new List<string>();
			string cfgnote = EnsureGameConfig(e, dir, false);
			if(cfgnote != null) notes.Add(cfgnote);
			General.SaveSettings();
			UpdateEngineUi();
			if(changed) WriteRemoteEngine();

			string reopen = ReopenWithEngine(e);
			if(reopen != null) notes.Add(reopen);
			return "движок — " + e.Title + " (" + dir + ")" + (notes.Count > 0 ? "; " + string.Join("; ", notes) : "");
		}

		// Открытая карта проекта — с игровой конфигурацией движка: на месте не выйдет (у конфигурации свои ресурсы), поэтому
		// карта открывается заново с теми же параметрами (src/ в ресурсах, компилятор скриптов) и тем же видом.
		private string ReopenWithEngine(EngineProfile e)
		{
			if(current == null || General.Map == null || General.Map.Options == null) return null;
			MapOptions options = General.Map.Options;
			if(string.Equals(options.ConfigFile, e.GameConfig, StringComparison.OrdinalIgnoreCase)) return null;
			if(!GameConfigReady(e)) return "карта " + current.MapName + " осталась с прежней конфигурацией: «" + e.GameConfig + "» не настроена (ZT → «Настроить игру по папке " + e.Title + "…»)";
			ProjectMap pm = current;
			float ox = General.Map.Renderer2D.OffsetX, oy = General.Map.Renderer2D.OffsetY, scale = General.Map.Renderer2D.Scale;
			bool classic = General.Editing.Mode is ClassicMode;
			ZTMapTools.MarkSaved();      // правки уже сохранены выше; иначе UDB спросил бы о сохранении при закрытии
			options.ConfigFile = e.GameConfig;
			Cursor.Current = Cursors.WaitCursor;
			try
			{
				General.OpenMapFileWithOptions(pm.WadPath, options);
			}
			finally
			{
				Cursor.Current = Cursors.Default;
			}
			ClassicMode mode = General.Editing.Mode as ClassicMode;
			if(classic && mode != null) mode.CenterOnCoordinates(new Vector2D(ox, oy), scale);
			return "карта " + pm.MapName + " открыта заново с конфигурацией " + e.Title + " (история отмены начата заново)";
		}

		// Папка игры движка: из настроек, иначе — папка ZeroTolerance.pk3 или базового pk3 из ресурсов его игровой
		// конфигурации, иначе (ask) — выбор окном. null — не выбрана.
		internal string EngineDir(EngineProfile e, bool ask)
		{
			string dir = General.Settings.ReadPluginSetting(e.DirSetting, "");
			if(Directory.Exists(dir)) return dir;      // exe проверяют те, кому он нужен (сборку можно класть и в папку без игры)

			IEnumerable<DataLocation> res = General.ConfigurationInfoExist(e.GameConfig)
				? General.GetConfigurationInfo(e.GameConfig).Resources : Enumerable.Empty<DataLocation>();
			string found = res.Where(d => d.location != null)
				.Select(d => Path.GetDirectoryName(d.location))
				.FirstOrDefault(d => d != null && File.Exists(Path.Combine(d, e.Exe)));
			if(found == null && e == GZDOOM)
			{
				// Прежнее поведение: папка ZeroTolerance.pk3 из ресурсов любой конфигурации
				IEnumerable<DataLocation> all = General.Map != null && General.Map.ConfigSettings != null
					? General.Map.ConfigSettings.Resources : General.Configs.SelectMany(c => c.Resources);
				DataLocation pk3 = all.FirstOrDefault(d => d.location != null &&
					string.Equals(Path.GetFileName(d.location), BUILD_PK3, StringComparison.OrdinalIgnoreCase));
				if(pk3.location != null && File.Exists(Path.Combine(Path.GetDirectoryName(pk3.location), e.Exe)))
					found = Path.GetDirectoryName(pk3.location);
			}
			if(found == null)
			{
				if(!ask) return null;
				FolderSelectDialog fd = new FolderSelectDialog { Title = "ZT: папка " + e.Title + " (где " + e.Exe + " и ZeroTolerance.bat; сюда же кладётся сборка)" };
				if(Directory.Exists(dir)) fd.InitialDirectory = dir;
				if(!fd.ShowDialog(General.Interface.Handle) || string.IsNullOrEmpty(fd.FileName)) return null;
				if(!File.Exists(Path.Combine(fd.FileName, e.Exe)))
				{
					General.ShowWarningMessage("ZT: в папке " + fd.FileName + " нет " + e.Exe + ".", MessageBoxButtons.OK);
					return null;
				}
				found = fd.FileName;
			}
			General.Settings.WritePluginSetting(e.DirSetting, found);
			return found;
		}

		// Папка движка из MCP: задать явно (dir) или взять из настроек
		internal string SetEngineDirForMcp(EngineProfile e, string dir)
		{
			if(!File.Exists(Path.Combine(dir, e.Exe))) throw new ArgumentException("в папке " + dir + " нет " + e.Exe);
			General.Settings.WritePluginSetting(e.DirSetting, Path.GetFullPath(dir));
			string note = EnsureGameConfig(e, Path.GetFullPath(dir), true);
			General.SaveSettings();
			UpdateEngineUi();
			return note;
		}

		#endregion

		#region ================== Machine

		// Выбор движка — на машину (~/.zt/engine): по нему ci.sh проверяет и push самого Claude (хук post-receive)
		private void WriteRemoteEngine()
		{
			string dir = ProjectDir;
			List<string> ssh;
			string host, bare;
			if(!ProjectMap.IsProjectDir(dir) || !RemoteOf(dir, out ssh, out host, out bare)) return;
			string line = RemoteEngineLine;
			new Thread(() =>
			{
				try { Exec(ssh[0], ssh.Skip(1).Concat(new[] { host, "bash -s" }), RemoteEngineScript(line), 60000); }
				catch(Exception ex) { General.WriteLogLine("ZT: выбор движка на машину не записан: " + ex.Message.Split('\n')[0]); }
			}) { IsBackground = true, Name = "ZT engine" }.Start();
		}

		private static string RemoteEngineScript(string line)
		{
			return "mkdir -p ~/.zt && chmod 700 ~/.zt && printf '%s\\n' '" + line + "' > ~/.zt/engine\n";
		}

		// «Установить UZDoom на машину»: ~/.zt/uzdoom.sh install в фоне. done — итог (в потоке интерфейса); null — показать
		// в строке состояния. Возвращает строку о запуске или причину отказа.
		internal string InstallRemoteUzdoom(Action<string> done)
		{
			if(uzinstalling) return "установка UZDoom уже идёт";
			string dir = ProjectDir;
			List<string> ssh;
			string host, bare;
			if(!ProjectMap.IsProjectDir(dir)) return "папка проекта не выбрана";
			if(!RemoteOf(dir, out ssh, out host, out bare)) return "сервер рабочей копии — не ИИ-машина по SSH";
			uzinstalling = true;
			SetBuildStatus("установка UZDoom на машину…", false);
			new Thread(() =>
			{
				string result;
				try
				{
					string o = Exec(ssh[0], ssh.Skip(1).Concat(new[] { host, "bash -s" }), CiInstall + "bash ~/.zt/uzdoom.sh install\n", 900000);
					Match m = Regex.Match(o, @"^ZTUZDOOM (\S+) (\S+)", RegexOptions.Multiline);
					result = m.Success ? "UZDoom " + m.Groups[1].Value + " на машине: " + m.Groups[2].Value : "UZDoom на машине: " + o.Trim();
				}
				catch(Exception ex)
				{
					result = "UZDoom на машину не установлен: " + ex.Message.Split('\n')[0];
				}
				uzinstalling = false;
				SetBuildStatus(result, true);
				General.WriteLogLine("ZT: " + result);
				if(done != null) Ui(() => done(result));
			}) { IsBackground = true, Name = "ZT UZDoom install" }.Start();
			return "установка UZDoom на машину запущена";
		}

		#endregion

		#region ================== For MCP

		internal Dictionary<string, object> EngineStatusForMcp()
		{
			return new Dictionary<string, object>
			{
				{ "engine", CurrentEngine.Id }, { "check_both", CheckBoth },
				{ "engines", ENGINES.Select(e => (object)new Dictionary<string, object>
					{
						{ "id", e.Id }, { "title", e.Title }, { "dir", General.Settings.ReadPluginSetting(e.DirSetting, "") },
						{ "exe", e.Exe }, { "game_config", e.GameConfig }, { "config_ready", GameConfigReady(e) }
					}).ToList() },
				{ "map_config", General.Map != null && General.Map.Options != null ? General.Map.Options.ConfigFile : null }
			};
		}

		internal void SetCheckBothForMcp(bool both)
		{
			if(CheckBoth == both) return;
			CheckBoth = both;
			General.SaveSettings();
			UpdateEngineUi();
			WriteRemoteEngine();
		}

		#endregion
	}
}
