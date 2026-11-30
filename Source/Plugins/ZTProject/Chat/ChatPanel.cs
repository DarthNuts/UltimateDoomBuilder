#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Text;
using System.Windows.Forms;

#endregion

namespace CodeImp.DoomBuilder.ZTProject.Chat
{
	// Панель чата с Claude (докер UDB, ZT/workbench-plan.md §4.2): ответ потоком, шаги ИИ строкой, запросы разрешений —
	// кнопками, «Стоп» прерывает ход. Всё обновление — в потоке интерфейса.
	internal sealed class ChatPanel : UserControl
	{
		#region ================== Variables

		private readonly RichTextBox log;
		private readonly PasteTextBox input;
		private readonly Button send, stop, newchat, resume, attach, getbtn, mapimage, screenshot, projectfile;
		private readonly CheckBox sendfirst;
		private readonly FlowLayoutPanel atts;                               // ожидающие отправки картинки (клик — убрать)
		private readonly List<KeyValuePair<string, byte[]>> images = new List<KeyValuePair<string, byte[]>>();
		private readonly FlowLayoutPanel files;                              // файлы от Claude из ~/out (клик — скачать и открыть)
		private readonly Button clearfiles;                                  // первая кнопка полосы files — убрать карточки
		private readonly ToolTip cardtips = new ToolTip();                   // полное имя файла на карточке
		private const int MAXSTRIP = 108;                                    // полоса карточек или вложений — не выше ~3 рядов
		private const int MAXCARDS = 40;                                     // карточек ~/out — не больше (старые убираются)
		private const int MINLOG = 80;                                       // ленте чата — не меньше
		private readonly Label status;
		private readonly Panel permbar;
		private readonly Label permtext;
		private string permid;
		private Dictionary<string, object> perminput;
		private readonly Panel askbar;                                       // вопросы Claude (AskUserQuestion): варианты кнопками
		private readonly FlowLayoutPanel askbody;
		private string askid;
		private Dictionary<string, object> askinput;
		private readonly List<Func<KeyValuePair<string, object>?>> askcollect = new List<Func<KeyValuePair<string, object>?>>();
		private readonly StringBuilder transcript = new StringBuilder();     // для MCP chat_log
		private readonly ComboBox modebox;                                   // режим разрешений Claude Code
		private readonly ToolTip modetip = new ToolTip();
		private string mode = "acceptEdits";
		private bool modequiet;                                              // смена режима из кода — без события
		private readonly ComboBox modelbox, effortbox;                       // модель и уровень размышлений Claude Code
		private readonly ToolTip modeltip = new ToolTip();
		private List<string[]> models = DefaultModels.ToList();              // значение, название, пояснение
		private string model = "", effort = "", reportedmodel;
		private bool optquiet;                                               // выбор модели/размышлений из кода — без события
		private readonly Panel planbar;                                      // готовый план (ExitPlanMode): выполнять или доработать
		private readonly TextBox plantext;
		private string planid;
		private Dictionary<string, object> planinput;

		// Режимы разрешений Claude Code (--permission-mode, на ходу — set_permission_mode): имя, название, пояснение
		internal static readonly string[][] Modes =
		{
			new[] { "auto", "Авто", "Claude сам решает, что безопасно сделать без вопроса" },
			new[] { "manual", "Спрашивать", "Спрашивать перед каждой правкой и командой" },
			new[] { "acceptEdits", "Принимать правки", "Правки файлов рабочей копии — без вопросов, команды — с вопросом" },
			new[] { "plan", "План", "Сначала план без правок; выполнение — после «Выполнять…» под планом" },
			new[] { "bypassPermissions", "Без вопросов", "Всё без вопросов: правки, команды, git — осторожно" }
		};

		// Модели (--model, на ходу — set_model): значение, название, пояснение. «» — по умолчанию подписки. Список заменяется
		// моделями подписки из ответа Claude Code на initialize (SetModels)
		internal static readonly string[][] DefaultModels =
		{
			new[] { "", "по умолчанию", "Модель подписки по умолчанию" },
			new[] { "opus", "Opus 5.5", "Для сложной работы и повседневных задач" },
			new[] { "fable", "Fable 5.2", "Для самых трудных задач" },
			new[] { "sonnet", "Sonnet 5.5", "Экономнее, для простых задач" },
			new[] { "haiku", "Haiku 5.5", "Быстрее всех, для коротких ответов" }
		};

		// Уровни размышлений (--effort при запуске сеанса): значение, название, пояснение
		internal static readonly string[][] Efforts =
		{
			new[] { "", "по умолчанию", "Уровень модели по умолчанию" },
			new[] { "low", "Low", "Быстрее и экономнее, для простого" },
			new[] { "medium", "Medium", "Обычный" },
			new[] { "high", "High", "Тщательнее" },
			new[] { "xhigh", "Extra", "Ещё тщательнее, расходует лимит быстрее" },
			new[] { "max", "Max", "Самый тщательный, в разы больше расхода лимита" }
		};

		public static string EffortTitle(string e)
		{
			string[] x = Efforts.FirstOrDefault(r => r[0] == e);
			return x != null ? x[1] : e;
		}

		public string ModelTitle(string m)
		{
			string[] x = models.FirstOrDefault(r => r[0] == m);
			return x != null ? x[1] : m;
		}

		public static string ModeTitle(string m)
		{
			string[] x = Modes.FirstOrDefault(r => r[0] == m);
			return x != null ? x[1] : m;
		}

		public event Action<string, string> ModeChanged;                    // новый режим, прежний (выбор в списке)
		public event Action<string, string> ModelChanged, EffortChanged;    // новое значение, прежнее (выбор в списке)
		public event Action<string, string, Dictionary<string, object>, string> PlanAnswered;    // id, режим выполнения или "keep", ввод, замечание
		public event Action<string> SendRequested;
		public event Action StopRequested, NewChatRequested, ResumeRequested, AttachRequested, GetRequested, ChatsRequested;
		public event Action MapImageRequested, ScreenshotRequested, FileRequested;
		public event Action<string> OutFileClicked;                          // имя файла в ~/out
		public event Action<string, bool, Dictionary<string, object>> PermissionAnswered;

		public string Transcript { get { return transcript.ToString(); } }
		public bool PermissionPending { get { return permid != null; } }
		// Перед запросом отправить неотправленные правки из UDB (Claude видит ровно текущее состояние)
		public bool SendFirst { get { return sendfirst.Checked; } }
		public string InputText { get { return input.Text; } }

		#endregion

		#region ================== Constructor

		public ChatPanel()
		{
			Dock = DockStyle.Fill;
			Font = new Font("Segoe UI", 9f);

			FlowLayoutPanel top = new FlowLayoutPanel { Dock = DockStyle.Top, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(2), WrapContents = true };
			newchat = new Button { Text = "Новый чат", Width = 80 };
			resume = new Button { Text = "Продолжить", Width = 85 };
			Button chats = new Button { Text = "Чаты…", Width = 60 };
			stop = new Button { Text = "Стоп", Width = 50, Enabled = false };
			getbtn = new Button { Text = "Получить", Width = 75 };
			top.Controls.AddRange(new Control[] { newchat, resume, chats, stop, getbtn });
			chats.Click += (s, e) => { if(ChatsRequested != null) ChatsRequested(); };
			ToolTip ttips = new ToolTip();
			ttips.SetToolTip(resume, "Продолжить последний чат — с историей");
			ttips.SetToolTip(chats, "Все чаты этой рабочей копии на машине — выбрать и продолжить, переименовать");
			status = new Label { Dock = DockStyle.Top, Height = 18, Padding = new Padding(4, 2, 4, 0), ForeColor = SystemColors.GrayText, Text = "не подключено" };

			log = new RichTextBox { Dock = DockStyle.Fill, ReadOnly = true, BorderStyle = BorderStyle.None, BackColor = SystemColors.Window, DetectUrls = true, HideSelection = false };

			permbar = new Panel { Dock = DockStyle.Bottom, Height = 64, Visible = false, BackColor = Color.FromArgb(255, 246, 214), Padding = new Padding(4) };
			permtext = new Label { Dock = DockStyle.Fill, AutoEllipsis = true };
			FlowLayoutPanel pbtn = new FlowLayoutPanel { Dock = DockStyle.Right, Width = 170, FlowDirection = FlowDirection.TopDown };
			Button allow = new Button { Text = "Разрешить", Width = 160 }, deny = new Button { Text = "Отклонить", Width = 160 };
			allow.Click += (s, e) => AnswerPermission(true);
			deny.Click += (s, e) => AnswerPermission(false);
			pbtn.Controls.AddRange(new Control[] { allow, deny });
			permbar.Controls.Add(permtext);
			permbar.Controls.Add(pbtn);

			askbar = new Panel { Dock = DockStyle.Bottom, Height = 240, Visible = false, BackColor = Color.FromArgb(228, 242, 228), Padding = new Padding(4) };
			askbody = new FlowLayoutPanel { Dock = DockStyle.Fill, FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoScroll = true };
			FlowLayoutPanel abtn = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 32, FlowDirection = FlowDirection.RightToLeft };
			Button answerq = new Button { Text = "Ответить", AutoSize = true }, skipq = new Button { Text = "Не отвечать", AutoSize = true };
			answerq.Click += (s, e) => AnswerQuestions(null);
			skipq.Click += (s, e) => SkipQuestions();
			abtn.Controls.AddRange(new Control[] { answerq, skipq });
			askbar.Controls.Add(askbody);
			askbar.Controls.Add(abtn);

			planbar = new Panel { Dock = DockStyle.Bottom, Height = 260, Visible = false, BackColor = Color.FromArgb(230, 236, 250), Padding = new Padding(4) };
			Label planhead = new Label { Dock = DockStyle.Top, Height = 20, Font = new Font(Font, FontStyle.Bold), Text = "План Claude — выполнять?" };
			plantext = new TextBox { Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Vertical, BackColor = SystemColors.Window };
			FlowLayoutPanel pl = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = true, Padding = new Padding(0, 4, 0, 0) };
			Button runedits = new Button { Text = "Выполнять, принимая правки", AutoSize = true };
			Button runask = new Button { Text = "Выполнять, спрашивая", AutoSize = true };
			Button keep = new Button { Text = "Доработать план", AutoSize = true };
			runedits.Click += (s, e) => AnswerPlan("acceptEdits");
			runask.Click += (s, e) => AnswerPlan("manual");
			keep.Click += (s, e) => AnswerPlan("keep");
			pl.Controls.AddRange(new Control[] { runedits, runask, keep });
			ToolTip ptips = new ToolTip();
			ptips.SetToolTip(keep, "Замечания к плану — в поле запроса; Claude продолжит планировать");
			planbar.Controls.Add(plantext);
			planbar.Controls.Add(planhead);
			planbar.Controls.Add(pl);

			// Вложения: панели переносят кнопки на новую строку в узком докере
			FlowLayoutPanel opts = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, Padding = new Padding(2), WrapContents = true };
			attach = new Button { Text = "Выделенное", AutoSize = true };
			mapimage = new Button { Text = "Картинка карты", AutoSize = true };
			screenshot = new Button { Text = "Скриншот", AutoSize = true };
			projectfile = new Button { Text = "Файл…", AutoSize = true };
			sendfirst = new CheckBox { Text = "Сначала отправить мои правки", Checked = true, AutoSize = true, Padding = new Padding(4, 4, 0, 0) };
			Label modelabel = new Label { Text = "Режим:", AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
			modebox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 140 };
			foreach(string[] m in Modes) modebox.Items.Add(m[1]);
			modebox.SelectedIndex = Array.FindIndex(Modes, m => m[0] == mode);
			modetip.SetToolTip(modebox, Modes[modebox.SelectedIndex][2]);
			modebox.SelectedIndexChanged += (s, e) =>
			{
				if(modebox.SelectedIndex < 0) return;
				modetip.SetToolTip(modebox, Modes[modebox.SelectedIndex][2]);
				string prev = mode;
				mode = Modes[modebox.SelectedIndex][0];
				if(!modequiet && mode != prev && ModeChanged != null) ModeChanged(mode, prev);
			};
			// Модель и уровень размышлений — как в Claude Desktop; модель меняется на ходу, размышления — перезапуском сеанса
			// с той же историей (BuilderPlug.Chat)
			Label modellabel = new Label { Text = "Модель:", AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
			modelbox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 150 };
			Label effortlabel = new Label { Text = "Размышления:", AutoSize = true, Padding = new Padding(0, 7, 0, 0) };
			effortbox = new ComboBox { DropDownStyle = ComboBoxStyle.DropDownList, Width = 110 };
			foreach(string[] e in Efforts) effortbox.Items.Add(e[1]);
			effortbox.SelectedIndex = 0;
			FillModels();
			modelbox.SelectedIndexChanged += (s, e) =>
			{
				if(modelbox.SelectedIndex < 0 || modelbox.SelectedIndex >= models.Count) return;
				string prev = model;
				model = models[modelbox.SelectedIndex][0];
				UpdateModelTip();
				if(!optquiet && model != prev && ModelChanged != null) ModelChanged(model, prev);
			};
			effortbox.SelectedIndexChanged += (s, e) =>
			{
				if(effortbox.SelectedIndex < 0) return;
				string prev = effort;
				effort = Efforts[effortbox.SelectedIndex][0];
				modeltip.SetToolTip(effortbox, Efforts[effortbox.SelectedIndex][2]);
				if(!optquiet && effort != prev && EffortChanged != null) EffortChanged(effort, prev);
			};
			// подпись и список — одним блоком: в узком докере переносятся вместе
			opts.Controls.AddRange(new Control[] { Pair(modelabel, modebox), Pair(modellabel, modelbox), Pair(effortlabel, effortbox),
			                                       attach, mapimage, screenshot, projectfile, sendfirst });
			ToolTip tips = new ToolTip();
			tips.SetToolTip(attach, "Номера выделенных элементов карты — в поле запроса");
			tips.SetToolTip(mapimage, "Схема видимой области карты (выделенное подсвечено) — картинкой в сообщение");
			tips.SetToolTip(screenshot, "Картинка окна UDB — в сообщение");
			tips.SetToolTip(projectfile, "Путь файла проекта — в поле запроса (Claude прочитает его в своей рабочей копии)");
			// Полосы вложений и карточек ~/out — с ограниченной высотой и своей прокруткой (FitStrips): без ограничения десятки
			// карточек (снимки zt_shots) вытесняли ленту чата и перекрывали верхние кнопки
			atts = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoScroll = true, Padding = new Padding(2), WrapContents = true, Visible = false, Height = 34 };
			files = new FlowLayoutPanel { Dock = DockStyle.Bottom, AutoScroll = true, Padding = new Padding(2), WrapContents = true, Visible = false, Height = 34, BackColor = Color.FromArgb(232, 242, 255) };
			clearfiles = new Button { Text = "✕ убрать", AutoSize = true, FlatStyle = FlatStyle.Flat, ForeColor = SystemColors.GrayText };
			clearfiles.Click += (s, e) => ClearOutFiles();
			tips.SetToolTip(clearfiles, "Убрать карточки (файлы остаются в ~/out на машине, новые появятся снова)");
			files.Controls.Add(clearfiles);
			Panel bottom = new Panel { Dock = DockStyle.Bottom, Height = 70, Padding = new Padding(2) };
			input = new PasteTextBox { Dock = DockStyle.Fill, Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true, AllowDrop = true };
			// Картинка из буфера обмена (Ctrl+V, Shift+Insert, «Вставить») и перетаскивание файлов-картинок — вложением
			input.PasteImage = PasteImageFromClipboard;
			input.DragEnter += (s, e) => { e.Effect = ImageFiles(e.Data).Count > 0 ? DragDropEffects.Copy : DragDropEffects.None; };
			input.DragDrop += (s, e) => AddImageFiles(ImageFiles(e.Data));
			send = new Button { Dock = DockStyle.Right, Text = "Отправить\n(Ctrl+Enter)", Width = 90, Enabled = false };
			bottom.Controls.Add(input);
			bottom.Controls.Add(send);

			Controls.Add(log);
			Controls.Add(files);
			Controls.Add(planbar);
			Controls.Add(askbar);
			Controls.Add(permbar);
			Controls.Add(atts);
			Controls.Add(bottom);
			Controls.Add(opts);
			Controls.Add(status);
			Controls.Add(top);
			foreach(Control c in new Control[] { top, opts, permbar, askbar, planbar }) { c.VisibleChanged += (s, e) => FitStrips(); c.SizeChanged += (s, e) => FitStrips(); }

			send.Click += (s, e) => DoSend();
			input.KeyDown += (s, e) =>
			{
				if(e.Control && e.KeyCode == Keys.Enter) { DoSend(); e.SuppressKeyPress = true; }
				// Ctrl+V и Shift+Insert: картинка из буфера — вложением (текст вставится как обычно)
				else if(((e.Control && e.KeyCode == Keys.V) || (e.Shift && e.KeyCode == Keys.Insert)) && PasteImageFromClipboard())
				{
					e.SuppressKeyPress = true;
					e.Handled = true;
				}
			};
			ToolTip itips = new ToolTip();
			itips.SetToolTip(input, "Запрос Claude. Ctrl+Enter — отправить; Ctrl+V — вставить и картинку из буфера (снимок экрана), " +
			                        "файлы-картинки можно перетащить сюда");
			stop.Click += (s, e) => { if(StopRequested != null) StopRequested(); };
			newchat.Click += (s, e) => { if(NewChatRequested != null) NewChatRequested(); };
			resume.Click += (s, e) => { if(ResumeRequested != null) ResumeRequested(); };
			attach.Click += (s, e) => { if(AttachRequested != null) AttachRequested(); };
			mapimage.Click += (s, e) => { if(MapImageRequested != null) MapImageRequested(); };
			screenshot.Click += (s, e) => { if(ScreenshotRequested != null) ScreenshotRequested(); };
			projectfile.Click += (s, e) => { if(FileRequested != null) FileRequested(); };
			getbtn.Click += (s, e) => { if(GetRequested != null) GetRequested(); };
		}

		#endregion

		#region ================== Output

		public void SetStatus(string text, bool connected, bool busy)
		{
			status.Text = text;
			send.Enabled = connected && !busy;
			stop.Enabled = connected && busy;
		}

		private void Append(string text, Color color, FontStyle style)
		{
			log.SelectionStart = log.TextLength;
			log.SelectionLength = 0;
			log.SelectionColor = color;
			log.SelectionFont = new Font(log.Font, style);
			log.AppendText(text);
			log.SelectionColor = log.ForeColor;
			log.ScrollToCaret();
			transcript.Append(text);
		}

		public void User(string text) { Append("\n▸ " + text.Trim() + "\n\n", Color.FromArgb(30, 90, 160), FontStyle.Bold); }
		public void Text(string text) { Append(text, SystemColors.WindowText, FontStyle.Regular); }
		public void Tool(string name, string what) { Append("\n  ⚙ " + name + (what.Length > 0 ? ": " + what : "") + "\n", SystemColors.GrayText, FontStyle.Regular); }
		public void Note(string text) { Append("\n· " + text + "\n", Color.FromArgb(120, 120, 120), FontStyle.Italic); }
		public void Error(string text) { Append("\n✖ " + text + "\n", Color.FromArgb(180, 40, 40), FontStyle.Regular); }
		public void TurnEnd(string footer) { Append("\n" + footer + "\n", Color.FromArgb(140, 140, 140), FontStyle.Italic); }

		public void Clear() { log.Clear(); transcript.Clear(); }

		// История продолжаемого чата из файла сессии на машине: { "u", текст }, { "a", текст }, { "t", инструмент, что }
		public void History(List<string[]> items)
		{
			if(items.Count == 0) return;
			log.SuspendLayout();
			foreach(string[] it in items)
			{
				if(it.Length >= 2 && it[0] == "u") User(it[1]);
				else if(it.Length >= 2 && it[0] == "a") Text(it[1].TrimEnd() + "\n");
				else if(it.Length >= 3 && it[0] == "t") Tool(it[1], it[2]);
			}
			log.ResumeLayout();
			Note("— выше история чата; дальше — продолжение —");
		}

		#endregion

		#region ================== Permissions

		public void AskPermission(string id, string tool, string what, Dictionary<string, object> toolinput)
		{
			permid = id;
			perminput = toolinput;
			permtext.Text = "Claude просит: " + tool + (what.Length > 0 ? "\n" + what : "");
			permbar.Visible = true;
			Note("запрос разрешения: " + tool + (what.Length > 0 ? " — " + what : ""));
		}

		public void AnswerPermission(bool allow)
		{
			if(permid == null) return;
			string id = permid;
			permid = null;
			permbar.Visible = false;
			Note(allow ? "разрешено" : "отклонено");
			if(PermissionAnswered != null) PermissionAnswered(id, allow, perminput);
		}

		public void CancelPermission()
		{
			permid = null;
			permbar.Visible = false;
			askid = null;
			askbar.Visible = false;
			planid = null;
			planbar.Visible = false;
		}

		#endregion

		#region ================== Permission mode and plan

		public string Mode { get { return mode; } }

		// Показать режим без события (режим из system init, откат после отказа). CLI зовёт «manual» и «default»
		public void SetMode(string m)
		{
			if(m == "default") m = "manual";
			int i = Array.FindIndex(Modes, x => x[0] == m);
			if(i < 0 || i == modebox.SelectedIndex) { if(i >= 0) mode = m; return; }
			modequiet = true;
			modebox.SelectedIndex = i;
			modequiet = false;
		}

		#region ================== Model and effort

		private static Control Pair(Control label, Control box)
		{
			FlowLayoutPanel p = new FlowLayoutPanel { AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, WrapContents = false, Margin = new Padding(0) };
			p.Controls.Add(label);
			p.Controls.Add(box);
			return p;
		}

		public string Model { get { return model; } }
		public string Effort { get { return effort; } }
		public string ReportedModel { get { return reportedmodel; } }

		private void FillModels()
		{
			optquiet = true;
			modelbox.Items.Clear();
			foreach(string[] m in models) modelbox.Items.Add(m[1]);
			int i = models.FindIndex(x => x[0] == model);
			if(i < 0) { models.Add(new[] { model, model, "" }); modelbox.Items.Add(model); i = models.Count - 1; }
			modelbox.SelectedIndex = i;
			optquiet = false;
			UpdateModelTip();
		}

		private void UpdateModelTip()
		{
			int i = modelbox.SelectedIndex;
			string d = i >= 0 && i < models.Count ? models[i][2] : "";
			modeltip.SetToolTip(modelbox, d + (reportedmodel != null ? (d.Length > 0 ? "\n" : "") + "Сейчас отвечает: " + reportedmodel : ""));
		}

		// Модели подписки из ответа Claude Code на initialize: псевдонимы (default, opus, fable, sonnet, haiku) — в список;
		// полные имена (старые модели) — только если такая выбрана
		public void SetModels(List<Dictionary<string, object>> list)
		{
			List<string[]> r = new List<string[]>();
			foreach(Dictionary<string, object> m in list)
			{
				object v, n, d;
				string value = m.TryGetValue("value", out v) ? v as string : null;
				if(string.IsNullOrEmpty(value) || value.StartsWith("claude-", StringComparison.Ordinal)) continue;
				string name = m.TryGetValue("displayName", out n) ? n as string ?? value : value;
				string desc = m.TryGetValue("description", out d) ? d as string ?? "" : "";
				if(value == "default")
				{
					// «Sonnet 5.5 · Efficient for routine tasks» -> «по умолчанию (Sonnet 5.5)»
					string res = desc.Split('·')[0].Trim();
					r.Add(new[] { "", "по умолчанию" + (res.Length > 0 ? " (" + res + ")" : ""), "Модель подписки по умолчанию: " + desc });
				}
				else r.Add(new[] { value, name, desc });
			}
			if(r.Count == 0) return;
			models = r;
			FillModels();
		}

		// Модель, которой Claude Code отвечает сейчас (system init каждого хода) — в подсказку списка
		public void ReportModel(string m)
		{
			reportedmodel = m;
			UpdateModelTip();
		}

		// Показать модель или размышления без события (настройка при запуске UDB, откат после отказа)
		public void SetModelQuiet(string m)
		{
			model = m ?? "";
			FillModels();
		}

		public void SetEffortQuiet(string e)
		{
			int i = Array.FindIndex(Efforts, x => x[0] == (e ?? ""));
			if(i < 0) i = 0;
			effort = Efforts[i][0];
			optquiet = true;
			effortbox.SelectedIndex = i;
			optquiet = false;
		}

		// Выбрать как пользователь (с событием) — для MCP chat_set_model
		public bool SelectModelFromUi(string m)
		{
			int i = models.FindIndex(x => x[0] == (m == "default" ? "" : m ?? ""));
			if(i < 0) return false;
			modelbox.SelectedIndex = i;
			return true;
		}

		public bool SelectEffortFromUi(string e)
		{
			int i = Array.FindIndex(Efforts, x => x[0] == (e == "default" ? "" : e ?? ""));
			if(i < 0) return false;
			effortbox.SelectedIndex = i;
			return true;
		}

		#endregion

		// Выбрать режим как пользователь (с событием и подтверждением «Без вопросов») — для MCP chat_set_mode
		public bool SelectModeFromUi(string m)
		{
			int i = Array.FindIndex(Modes, x => x[0] == m);
			if(i < 0) return false;
			modebox.SelectedIndex = i;
			return true;
		}

		public bool PlanPending { get { return planid != null; } }
		public string PendingPlan { get { return planid != null ? plantext.Text : null; } }

		// Claude закончил план (ExitPlanMode): текст плана и кнопки «Выполнять…» / «Доработать план»
		public void AskPlan(string id, Dictionary<string, object> input)
		{
			planid = id;
			planinput = input;
			object p;
			string plan = input != null && input.TryGetValue("plan", out p) ? p as string ?? "" : "";
			plantext.Text = plan.Replace("\r\n", "\n").Replace("\n", "\r\n");
			planbar.Visible = true;
			Note("Claude предлагает план — «Выполнять…» под планом или «Доработать план» (замечания — в поле запроса)");
		}

		// choice — режим выполнения (acceptEdits, manual, auto) или "keep"; замечание к доработке — текст поля запроса
		public string AnswerPlan(string choice)
		{
			if(planid == null) return "плана нет";
			string feedback = "";
			if(choice == "keep")
			{
				feedback = input.Text.Trim();
				input.Clear();
			}
			string id = planid;
			planid = null;
			planbar.Visible = false;
			Note(choice == "keep" ? "план — на доработку" + (feedback.Length > 0 ? ": " + feedback : "") : "план принят, режим выполнения — " + ModeTitle(choice));
			if(PlanAnswered != null) PlanAnswered(id, choice, planinput, feedback);
			return null;
		}

		// Для MCP: замечание к плану — в поле запроса, как с клавиатуры
		public void SetInputText(string text) { input.Text = text ?? ""; }

		#endregion

		#region ================== Questions (AskUserQuestion)

		public bool QuestionPending { get { return askid != null; } }
		public Dictionary<string, object> PendingQuestions { get { return askinput; } }

		private static IEnumerable<Dictionary<string, object>> Questions(Dictionary<string, object> input)
		{
			object q;
			if(input == null || !input.TryGetValue("questions", out q) || !(q is System.Collections.IEnumerable)) yield break;
			foreach(object o in (System.Collections.IEnumerable)q)
				if(o is Dictionary<string, object>) yield return (Dictionary<string, object>)o;
		}

		private static string Str(Dictionary<string, object> d, string k) { object v; return d != null && d.TryGetValue(k, out v) ? v as string ?? "" : ""; }

		// Вопросы Claude: по каждому — варианты (радио или галочки при multiSelect) и «Другое» со своим текстом
		public void AskQuestions(string id, Dictionary<string, object> input)
		{
			askid = id;
			askinput = input;
			askcollect.Clear();
			askbody.SuspendLayout();
			foreach(Control c in askbody.Controls) c.Dispose();
			askbody.Controls.Clear();
			int w = Math.Max(200, askbody.ClientSize.Width - 24);
			ToolTip tips = new ToolTip();
			List<string> lognote = new List<string>();
			foreach(Dictionary<string, object> q in Questions(input))
			{
				string question = Str(q, "question"), header = Str(q, "header");
				object ms;
				bool multi = q.TryGetValue("multiSelect", out ms) && ms is bool && (bool)ms;
				lognote.Add(question);
				askbody.Controls.Add(new Label
				{
					Text = (header.Length > 0 ? header + ": " : "") + question + (multi ? " (можно несколько)" : ""),
					AutoSize = true, MaximumSize = new Size(w, 0), Font = new Font(Font, FontStyle.Bold), Margin = new Padding(2, 8, 2, 2)
				});
				// Радиокнопки одного вопроса — в своей панели, иначе они переключали бы друг друга между вопросами
				FlowLayoutPanel group = new FlowLayoutPanel { FlowDirection = FlowDirection.TopDown, WrapContents = false, AutoSize = true, Margin = new Padding(8, 0, 2, 0) };
				List<ButtonBase> boxes = new List<ButtonBase>();
				object opts;
				if(q.TryGetValue("options", out opts) && opts is System.Collections.IEnumerable)
					foreach(Dictionary<string, object> o in ((System.Collections.IEnumerable)opts).OfType<Dictionary<string, object>>())
					{
						ButtonBase b = multi ? (ButtonBase)new CheckBox { Text = Str(o, "label"), AutoSize = true } : new RadioButton { Text = Str(o, "label"), AutoSize = true };
						group.Controls.Add(b);
						boxes.Add(b);
						string desc = Str(o, "description");
						if(desc.Length > 0)
						{
							tips.SetToolTip(b, desc);
							group.Controls.Add(new Label { Text = desc, AutoSize = true, MaximumSize = new Size(w - 30, 0), ForeColor = SystemColors.GrayText, Margin = new Padding(20, 0, 2, 4) });
						}
					}
				ButtonBase other = multi ? (ButtonBase)new CheckBox { Text = "Другое:", AutoSize = true } : new RadioButton { Text = "Другое:", AutoSize = true };
				TextBox othertext = new TextBox { Width = Math.Max(120, w - 40), Margin = new Padding(20, 0, 2, 4) };
				othertext.TextChanged += (s, e) => { if(othertext.Text.Length > 0) SetChecked(other, true); };
				group.Controls.Add(other);
				group.Controls.Add(othertext);
				askbody.Controls.Add(group);

				askcollect.Add(() =>
				{
					List<string> picked = boxes.Where(IsChecked).Select(b => b.Text).ToList();
					if(IsChecked(other) && othertext.Text.Trim().Length > 0) picked.Add(othertext.Text.Trim());
					if(picked.Count == 0) return null;
					return new KeyValuePair<string, object>(question, string.Join(", ", picked));
				});
			}
			askbody.ResumeLayout();
			askbar.Visible = true;
			Note("Claude спрашивает: " + string.Join(" / ", lognote));
		}

		private static bool IsChecked(ButtonBase b) { return b is CheckBox ? ((CheckBox)b).Checked : ((RadioButton)b).Checked; }
		private static void SetChecked(ButtonBase b, bool v) { if(b is CheckBox) ((CheckBox)b).Checked = v; else ((RadioButton)b).Checked = v; }

		// Ответ: given — готовые ответы (MCP: вопрос -> текст), иначе — выбор в панели
		public string AnswerQuestions(Dictionary<string, object> given)
		{
			if(askid == null) return "вопроса нет";
			Dictionary<string, object> answers = new Dictionary<string, object>();
			if(given != null) foreach(KeyValuePair<string, object> kv in given) answers[kv.Key] = kv.Value;
			else foreach(Func<KeyValuePair<string, object>?> c in askcollect) { KeyValuePair<string, object>? a = c(); if(a.HasValue) answers[a.Value.Key] = a.Value.Value; }
			if(answers.Count == 0) { Note("выберите вариант ответа или «Не отвечать»"); return "ответ не выбран"; }
			object qs;
			askinput.TryGetValue("questions", out qs);
			Dictionary<string, object> updated = new Dictionary<string, object> { { "questions", qs }, { "answers", answers } };
			string id = askid;
			askid = null;
			askbar.Visible = false;
			Note("ответ: " + string.Join("; ", answers.Select(kv => kv.Key + " → " + kv.Value)));
			if(PermissionAnswered != null) PermissionAnswered(id, true, updated);
			return null;
		}

		public void SkipQuestions()
		{
			if(askid == null) return;
			string id = askid;
			askid = null;
			askbar.Visible = false;
			Note("без ответа");
			if(PermissionAnswered != null) PermissionAnswered(id, false, null);
		}

		#endregion

		#region ================== Input

		private void DoSend()
		{
			string text = input.Text.Trim();
			if(text.Length == 0 && images.Count > 0) text = "Посмотри на картинку.";
			if(text.Length == 0 || !send.Enabled) return;
			input.Clear();
			if(SendRequested != null) SendRequested(text);
		}

		// Картинка к следующему сообщению: кнопка в полосе вложений, клик по ней — убрать
		#region ================== Clipboard and drag-and-drop images

		private static readonly string[] ImageExts = { ".png", ".jpg", ".jpeg", ".bmp", ".gif" };

		// Вставка в поле запроса: в буфере картинка (снимок экрана, скопированное изображение) или файлы-картинки из проводника —
		// вложением; true — вставлено (текст не вставлять), false — обычная вставка текста
		private bool PasteImageFromClipboard()
		{
			try
			{
				// PNG из буфера сохраняет прозрачность — браузеры и редакторы кладут его рядом с обычным растром
				if(Clipboard.ContainsData("PNG"))
				{
					MemoryStream ms = Clipboard.GetData("PNG") as MemoryStream;
					if(ms != null)
						using(Image img = Image.FromStream(ms)) { AddImage("из буфера", ToPng(img)); return true; }
				}
				if(Clipboard.ContainsImage())
					using(Image img = Clipboard.GetImage()) { if(img != null) { AddImage("из буфера", ToPng(img)); return true; } }
				if(Clipboard.ContainsFileDropList())
				{
					List<string> files = Clipboard.GetFileDropList().Cast<string>().Where(IsImageFile).ToList();
					if(files.Count > 0) { AddImageFiles(files); return true; }
				}
			}
			catch(Exception ex) { Error("картинка из буфера не вставлена: " + ex.Message); return true; }
			return false;
		}

		private static bool IsImageFile(string path) { return ImageExts.Contains(Path.GetExtension(path).ToLowerInvariant()); }

		private static List<string> ImageFiles(IDataObject data)
		{
			string[] files = data != null && data.GetDataPresent(DataFormats.FileDrop) ? data.GetData(DataFormats.FileDrop) as string[] : null;
			return files != null ? files.Where(IsImageFile).ToList() : new List<string>();
		}

		private void AddImageFiles(List<string> files)
		{
			foreach(string f in files)
			{
				try { using(Image img = Image.FromFile(f)) AddImage(Path.GetFileName(f), ToPng(img)); }
				catch(Exception ex) { Error(Path.GetFileName(f) + " не вставлен: " + ex.Message); }
			}
		}

		// PNG не больше 1568 px по длинной стороне (больше API всё равно уменьшает)
		public static byte[] ToPng(Image src)
		{
			double k = Math.Min(1.0, 1568.0 / Math.Max(src.Width, src.Height));
			int w = Math.Max(1, (int)(src.Width * k)), h = Math.Max(1, (int)(src.Height * k));
			using(Bitmap bmp = new Bitmap(w, h))
			using(MemoryStream ms = new MemoryStream())
			{
				using(Graphics g = Graphics.FromImage(bmp))
				{
					g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
					g.DrawImage(src, 0, 0, w, h);
				}
				bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
				return ms.ToArray();
			}
		}

		// Для MCP: вставка в поле запроса, как Ctrl+V (WM_PASTE через тот же путь, что у клавиатуры и меню)
		public void PasteForMcp()
		{
			input.Focus();
			input.Paste();
		}

		#endregion

		public void AddImage(string label, byte[] png)
		{
			KeyValuePair<string, byte[]> item = new KeyValuePair<string, byte[]>(label, png);
			images.Add(item);
			Button b = new Button { Text = "🖼 " + label + " ✕", AutoSize = true, FlatStyle = FlatStyle.Flat };
			b.Click += (s, e) => { images.Remove(item); atts.Controls.Remove(b); b.Dispose(); atts.Visible = images.Count > 0; FitStrips(); };
			atts.Controls.Add(b);
			atts.Visible = true;
			FitStrips();
		}

		public int ImageCount { get { return images.Count; } }
		public IEnumerable<string> ImageLabels { get { foreach(KeyValuePair<string, byte[]> kv in images) yield return kv.Key; } }

		// Забрать картинки в отправляемое сообщение
		public List<byte[]> TakeImages()
		{
			List<byte[]> result = new List<byte[]>();
			foreach(KeyValuePair<string, byte[]> kv in images) result.Add(kv.Value);
			images.Clear();
			foreach(Control c in atts.Controls) c.Dispose();
			atts.Controls.Clear();
			atts.Visible = false;
			FitStrips();
			return result;
		}

		// Карточка файла из ~/out: имя и размер; новые и перезаписанные — первыми (после «✕ убрать»), сверх MAXCARDS старые
		// убираются (файлы остаются на машине)
		public void AddOutFile(string name, long size)
		{
			string text = "📄 " + name + " (" + FormatSize(size) + ")";
			Control card = null;
			foreach(Control c in files.Controls) if(c.Tag as string == name) { card = c; break; }
			if(card != null) { card.Text = text; SizeCard((Button)card); }
			else
			{
				// ширина — не больше полосы (длинное имя — с многоточием, полностью — в подсказке): без горизонтальной прокрутки
				Button b = new Button { Text = text, Tag = name, AutoEllipsis = true, FlatStyle = FlatStyle.Flat, TextAlign = ContentAlignment.MiddleLeft };
				b.Click += (s, e) => { if(OutFileClicked != null) OutFileClicked(name); };
				cardtips.SetToolTip(b, name + " — скачать и открыть");
				files.Controls.Add(b);
				SizeCard(b);
				card = b;
				Note("Claude положил файл в ~/out: " + name + " (" + FormatSize(size) + ") — кнопка над полем запроса: скачать и открыть");
			}
			files.Controls.SetChildIndex(card, 1);
			while(files.Controls.Count > MAXCARDS + 1)
			{
				Control old = files.Controls[files.Controls.Count - 1];
				files.Controls.Remove(old);
				old.Dispose();
			}
			files.Visible = true;
			FitStrips();
		}

		public IEnumerable<string> OutFiles { get { foreach(Control c in files.Controls) if(c.Tag is string) yield return (string)c.Tag; } }

		public void ClearOutFiles()
		{
			List<Control> cards = files.Controls.Cast<Control>().Where(c => c != clearfiles).ToList();
			foreach(Control c in cards) { files.Controls.Remove(c); c.Dispose(); }
			files.Visible = false;
			FitStrips();
		}

		// Высота полос карточек и вложений: по содержимому, но не выше MAXSTRIP и не больше половины места, которое остаётся
		// после прочих панелей и MINLOG для ленты чата; лишнее — прокруткой внутри полосы
		private void FitStrips()
		{
			if(files == null || atts == null || log == null) return;
			int other = 0;
			foreach(Control c in Controls) if(c.Visible && c != files && c != atts && c != log) other += c.Height;
			int room = Math.Max(0, ClientSize.Height - other - MINLOG);
			foreach(Control c in files.Controls) if(c != clearfiles && c is Button) SizeCard((Button)c);
			int strips = (files.Visible ? 1 : 0) + (atts.Visible ? 1 : 0);
			int max = strips > 0 ? Math.Min(MAXSTRIP, room / strips) : MAXSTRIP;
			foreach(FlowLayoutPanel p in new[] { files, atts })
			{
				if(!p.Visible) continue;
				int want = p.GetPreferredSize(new Size(Math.Max(60, p.ClientSize.Width), 0)).Height;
				int h = Math.Max(Math.Min(want, max), Math.Min(30, room));
				if(p.Height != h) p.Height = h;
			}
		}

		protected override void OnResize(EventArgs e)
		{
			base.OnResize(e);
			FitStrips();
		}

		// Карточка ~/out: по тексту, но не шире полосы (место под вертикальную прокрутку)
		private void SizeCard(Button b)
		{
			Size pref = b.GetPreferredSize(Size.Empty);
			int maxw = Math.Max(80, files.ClientSize.Width - SystemInformation.VerticalScrollBarWidth - b.Margin.Horizontal - 4);
			Size want = new Size(Math.Min(pref.Width, maxw), pref.Height);
			if(b.Size != want) b.Size = want;
		}

		private static string FormatSize(long n)
		{
			if(n < 1024) return n + " Б";
			if(n < 1024 * 1024) return (n / 1024.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " КБ";
			return (n / 1048576.0).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " МБ";
		}

		// Вставить текст в поле запроса (вложение «Выделенное»)
		public void InsertText(string text)
		{
			input.SelectedText = (input.TextLength > 0 && !input.Text.EndsWith(" ") ? " " : "") + text + " ";
			input.Focus();
		}

		// Отправить текст как с клавиатуры (MCP chat_send)
		// Пустой text — как кнопка «Отправить»: то, что в поле запроса (с подписями вложений)
		public bool SendText(string text)
		{
			if(!send.Enabled) return false;
			if(string.IsNullOrEmpty(text)) { DoSend(); return true; }
			if(SendRequested != null) SendRequested(text);
			return true;
		}

		#endregion
	}

	// Поле запроса: любая вставка (WM_PASTE — Ctrl+V, Shift+Insert, «Вставить» в контекстном меню) сначала предлагается
	// картинке из буфера; PasteImage вернул true — текст не вставляется
	internal sealed class PasteTextBox : TextBox
	{
		private const int WM_PASTE = 0x0302;
		public Func<bool> PasteImage;

		protected override void WndProc(ref Message m)
		{
			if(m.Msg == WM_PASTE && PasteImage != null && PasteImage()) return;
			base.WndProc(ref m);
		}
	}
}
