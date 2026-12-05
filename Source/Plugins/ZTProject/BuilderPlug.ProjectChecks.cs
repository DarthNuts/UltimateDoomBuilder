#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Windows.Forms;
using CodeImp.DoomBuilder.Actions;
using CodeImp.DoomBuilder.Compilers;
using CodeImp.DoomBuilder.Windows;
using CodeImp.DoomBuilder.ZT;
using ZTMapMerge.Checks;

#endregion

namespace CodeImp.DoomBuilder.ZTProject
{
	// Проверки проекта (ZT/workbench-plan.md §12): быстрые, из реальных случаев — имена не из ASCII, мусор «* (1).*»,
	// окончания строк menudef.txt, ключи LANGUAGE, звуки SNDINFO, кадры спрайтов. Сами проверки — общий файл
	// Tools/ZTMapMerge/Checks/ProjectChecks.cs (его же запускает «ZTMapMerge check»). Перед «Отправить» показываются только
	// замечания в отправляемых файлах — это предупреждение, а не запрет; весь список — ZT → «Проверки проекта».
	public partial class BuilderPlug
	{
		#region ================== Interface

		private void InitProjectChecks()
		{
			ToolStripMenuItem item = new ToolStripMenuItem("Проверки проекта (имена, LANGUAGE, звуки, спрайты)", null, (s, e) => ProjectChecksAction());
			int i = 0;
			while(i < menu.DropDownItems.Count && menu.DropDownItems[i] != checkmenu) i++;
			menu.DropDownItems.Insert(Math.Min(i + 1, menu.DropDownItems.Count), item);
		}

		[BeginAction("ztprojectchecks")]
		private void ProjectChecksAction()
		{
			string dir = EnsureProjectDir();
			if(dir == null) return;
			Cursor.Current = Cursors.WaitCursor;
			List<CheckIssue> issues;
			try { issues = RunProjectChecks(dir); }
			finally { Cursor.Current = Cursors.Default; }
			ShowProjectChecks(dir, issues, "ZT: проверки проекта");
		}

		#endregion

		#region ================== Run

		// Архивы игры, ресурсы которых считаются определёнными: базовый pk3 выбранного движка (gzdoom.pk3 / uzdoom.pk3),
		// game_support.pk3, IWAD и сторонние файлы из ZeroTolerance.bat (сам мод — из рабочей копии). Папка движка не известна —
		// только проект.
		private List<string> GameArchives()
		{
			List<string> list = new List<string>();
			EngineProfile eng = CurrentEngine;
			string gz = General.Settings.ReadPluginSetting(eng.DirSetting, "");
			if(!Directory.Exists(gz)) return list;
			foreach(string n in new[] { eng.BasePk3, "game_support.pk3" })
				if(File.Exists(Path.Combine(gz, n))) list.Add(Path.Combine(gz, n));
			string iwad = new[] { "doom2.wad", "freedoom2.wad" }.Select(n => Path.Combine(gz, n)).FirstOrDefault(File.Exists);
			if(iwad != null) list.Add(iwad);
			try
			{
				foreach(string a in LaunchArgs(eng, gz, "?src"))
				{
					if(a.StartsWith("-") || a.StartsWith("+") || a == "?src") continue;
					string p = Path.IsPathRooted(a) ? a : Path.Combine(gz, a);
					if(File.Exists(p) && !Path.GetFileName(p).StartsWith("ZeroTolerance.", StringComparison.OrdinalIgnoreCase)) list.Add(p);
				}
			}
			catch(InvalidOperationException) { }     // нет ZeroTolerance.bat — без сторонних файлов
			return list;
		}

		internal List<CheckIssue> ChangedOnlyForMcp(string dir, List<CheckIssue> issues)
		{
			HashSet<string> changed = ChangedPaths(Git.Lines(Git.Run(dir, "status", "--porcelain")));
			return issues.Where(i => changed.Contains(i.File)).ToList();
		}

		internal List<CheckIssue> RunProjectChecks(string dir)
		{
			return ProjectChecks.Run(dir, GameArchives());
		}

		// Пути изменённых файлов рабочей копии (как в замечаниях: от корня, через «/»)
		private static HashSet<string> ChangedPaths(List<string> porcelain)
		{
			HashSet<string> set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach(string l in porcelain)
			{
				if(l.Length < 4) continue;
				string p = l.Substring(3);
				int arrow = p.IndexOf(" -> ", StringComparison.Ordinal);
				if(arrow >= 0) p = p.Substring(arrow + 4);
				set.Add(p.Trim().Trim('"'));
			}
			return set;
		}

		// Перед «Отправить»: замечания в отправляемых файлах. true — отправлять (замечаний нет или «Отправить всё равно»)
		private bool ChecksBeforeSend(string dir, List<string> changes)
		{
			List<CheckIssue> mine;
			try
			{
				HashSet<string> changed = ChangedPaths(changes);
				mine = RunProjectChecks(dir).Where(i => changed.Contains(i.File)).ToList();
			}
			catch(Exception ex)
			{
				General.WriteLogLine("ZT: проверки проекта не выполнены: " + ex.Message);
				return true;
			}
			if(mine.Count == 0) return true;
			Cursor.Current = Cursors.Default;
			DialogResult r = AskChecks(mine);
			if(r == DialogResult.Yes) return true;
			if(r == DialogResult.No) ShowProjectChecks(dir, mine, "ZT: замечания в отправляемых файлах");
			return false;
		}

		// Тихая отправка из чата: замечания — заметкой в чат, отправка не останавливается
		private string ChecksNote(string dir, List<string> changes)
		{
			try
			{
				HashSet<string> changed = ChangedPaths(changes);
				List<CheckIssue> mine = RunProjectChecks(dir).Where(i => changed.Contains(i.File)).ToList();
				if(mine.Count == 0) return null;
				return "проверки проекта: в отправленных файлах " + mine.Count + " замечаний — " +
				       string.Join("; ", mine.Take(3).Select(i => i.File + (i.Line > 0 ? ":" + i.Line : "") + " " + i.Message)) +
				       (mine.Count > 3 ? "; … (ZT → «Проверки проекта»)" : "");
			}
			catch(Exception) { return null; }
		}

		#endregion

		#region ================== Show

		private static bool IsTextFile(string path)
		{
			string ext = Path.GetExtension(path).ToLowerInvariant();
			return ext == "" || ext == ".dec" || ext == ".zs" || ext == ".zsc" || ext == ".txt" || ext == ".acs" || ext == ".csv" || ext == ".json";
		}

		// Список — панелью ошибок редактора скриптов (клик открывает файл на строке); без открытой карты — окно с текстом
		private void ShowProjectChecks(string dir, List<CheckIssue> issues, string title)
		{
			int errors = issues.Count(i => i.Severity == CheckSeverity.Error);
			string summary = issues.Count == 0 ? "проверки проекта: замечаний нет" : "проверки проекта: ошибок " + errors + ", предупреждений " + (issues.Count - errors);
			General.Interface.DisplayStatus(StatusType.Info, "ZT: " + summary);
			if(issues.Count == 0)
			{
				if(General.Map == null) General.ShowWarningMessage("ZT: " + summary + ".", MessageBoxButtons.OK);
				return;
			}
			if(General.Map != null)
			{
				List<CompilerError> list = issues.Select(i =>
				{
					string full = Path.Combine(dir, i.File.Replace('/', Path.DirectorySeparatorChar));
					bool text = IsTextFile(i.File) && File.Exists(full);
					string what = (i.Severity == CheckSeverity.Error ? "" : "внимание: ") + i.Message + (text ? "" : " — " + i.File);
					return new CompilerError(what, text ? full : "", i.Line > 0 ? i.Line - 1 : CompilerError.NO_LINE_NUMBER);
				}).ToList();
				ZTMapTools.ShowScriptErrors(list);
			}
			else
				Dialogs.ShowText(General.Interface, title, summary + "\r\n\r\n" + string.Join("\r\n", issues.Select(i => i.ToString())));
		}

		private static DialogResult AskChecks(List<CheckIssue> issues)
		{
			using(Form f = new Form
			{
				Text = "ZT: проверки перед отправкой",
				FormBorderStyle = FormBorderStyle.Sizable,
				StartPosition = FormStartPosition.CenterParent,
				ClientSize = new Size(760, 300),
				MinimizeBox = false,
				ShowInTaskbar = false
			})
			{
				int errors = issues.Count(i => i.Severity == CheckSeverity.Error);
				Label hint = new Label
				{
					Dock = DockStyle.Top, Height = 40, Padding = new Padding(8, 6, 8, 0),
					Text = "В отправляемых файлах проверки нашли: ошибок " + errors + ", предупреждений " + (issues.Count - errors) +
					       ". Это не запрет — можно отправить и поправить потом."
				};
				TextBox tb = new TextBox
				{
					Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
					Font = new Font(FontFamily.GenericMonospace, 9f), Text = string.Join("\r\n", issues.Select(i => i.ToString()))
				};
				FlowLayoutPanel p = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 42, Padding = new Padding(6) };
				Button cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Width = 90 };
				Button show = new Button { Text = "Показать в редакторе", DialogResult = DialogResult.No, Width = 150 };
				Button send = new Button { Text = "Отправить всё равно", DialogResult = DialogResult.Yes, Width = 150 };
				p.Controls.AddRange(new Control[] { cancel, show, send });
				f.CancelButton = cancel;
				f.Controls.Add(tb);
				f.Controls.Add(hint);
				f.Controls.Add(p);
				return f.ShowDialog(General.Interface);
			}
		}

		#endregion
	}
}
