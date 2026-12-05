#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;
using CodeImp.DoomBuilder.Actions;
using CodeImp.DoomBuilder.Controls;
using CodeImp.DoomBuilder.Editing;
using CodeImp.DoomBuilder.Geometry;
using CodeImp.DoomBuilder.Windows;
using CodeImp.DoomBuilder.ZTProject.Chat;
using CodeImp.DoomBuilder.ZTProject.Mcp;

#endregion

namespace CodeImp.DoomBuilder.ZTProject
{
	// Чат с Claude в UDB (ZT/workbench-plan.md §4, этап 3): докер «Чат Claude», сеанс — ChatSession через ssh рабочей копии.
	// Перед запуском на машину пишутся ~/.zt/udb-mcp.json (MCP UDB через обратный порт, токен) и ~/.zt/chat.sh (запуск
	// Claude Code пользователя), права 600 — порт на localhost машины видят все её пользователи, поэтому нужен токен.
	public partial class BuilderPlug
	{
		#region ================== Variables

		private ChatPanel chatpanel;
		private Docker chatdocker;
		private ChatSession chat;
		private List<string> chatssh;          // ssh рабочей копии и адрес машины — для ~/out
		private string chathost;
		private readonly Dictionary<string, string> outseen = new Dictionary<string, string>();   // ~/out: имя -> «время размер»

		private string ChatLastSession
		{
			get { return General.Settings.ReadPluginSetting("chatsession", ""); }
			set { General.Settings.WritePluginSetting("chatsession", value); }
		}

		// Порт на машине для обратного туннеля к MCP-серверу UDB. Порт на 127.0.0.1 машины общий для всех её пользователей,
		// поэтому у каждого свой: настройка chatport или (0, по умолчанию) 47390 + uid − 1000 — dev (1001) 47391, design (1003) 47393;
		// считает машина при подготовке сеанса (RemoteSetup) и возвращает строкой «ZTPORT <порт>»
		private int ChatPortSetting { get { return General.Settings.ReadPluginSetting("chatport", 0); } }
		private int chatremoteport = 47391;

		// Команда на машине вместо chat.sh (для проверки — учебный «claude»); пусто — настоящий Claude Code
		private string ChatCommand { get { return chatcommand ?? General.Settings.ReadPluginSetting("chatcommand", ""); } }
		internal string chatcommand;     // на один сеанс (MCP chat_start command — учебный «claude» для проверки)

		// Режим разрешений Claude Code, выбранный в панели (по умолчанию — как было: правки без вопросов)
		private string ChatMode
		{
			get
			{
				string m = General.Settings.ReadPluginSetting("chatmode", "acceptEdits");
				return ChatPanel.Modes.Any(x => x[0] == m) ? m : "acceptEdits";
			}
			set { General.Settings.WritePluginSetting("chatmode", value); }
		}
		// Модель и уровень размышлений, выбранные в панели (пусто — по умолчанию подписки): ключи --model / --effort при запуске
		private string ChatModel { get { return General.Settings.ReadPluginSetting("chatmodel", ""); } set { General.Settings.WritePluginSetting("chatmodel", value); } }
		private string ChatEffort { get { return General.Settings.ReadPluginSetting("chateffort", ""); } set { General.Settings.WritePluginSetting("chateffort", value); } }
		private string chatmodelgood = "";            // модель, которую сеанс точно принял (откат при отказе)
		private bool effortrestart;                     // уровень размышлений сменили во время хода — перезапуск после него
		private string chatmodegood = "acceptEdits";    // режим, который сеанс точно принял (откат при отказе)

		#endregion

		#region ================== Interface

		private void InitChat()
		{
			chatpanel = new ChatPanel();
			chatdocker = new Docker("ztchat", "Чат Claude", chatpanel);
			General.Interface.AddDocker(chatdocker);
			chatpanel.SendRequested += ChatSend;
			chatpanel.StopRequested += () => { if(chat != null && chat.Running) chat.Interrupt(); };
			chatpanel.NewChatRequested += () => StartChat(null);
			chatpanel.ResumeRequested += () => StartChat(ChatLastSession.Length > 0 ? ChatLastSession : null);
			chatpanel.ChatsRequested += ChooseChat;
			chatpanel.AttachRequested += AttachSelection;
			chatpanel.MapImageRequested += () => AttachMapImage();
			chatpanel.ScreenshotRequested += () => AttachScreenshot();
			chatpanel.FileRequested += AttachFileDialog;
			chatpanel.OutFileClicked += name => DownloadOutFile(name, true);
			chatpanel.GetRequested += () => Get();
			chatpanel.PermissionAnswered += (id, allow, input) => { if(chat != null && chat.Running) chat.Answer(id, allow, input, null); };
			chatpanel.SetMode(ChatMode);
			chatpanel.ModeChanged += ChatModeChanged;
			chatpanel.SetModelQuiet(ChatModel);
			chatpanel.SetEffortQuiet(ChatEffort);
			chatpanel.ModelChanged += ChatModelChanged;
			chatpanel.EffortChanged += ChatEffortChanged;
			chatpanel.PlanAnswered += PlanAnswered;
			menu.DropDownItems.Insert(0, new ToolStripMenuItem("Чат с Claude", null, (s, e) => ShowChat()));
			menu.DropDownItems.Insert(1, new ToolStripSeparator());
		}

		private void DisposeChat()
		{
			if(chat != null) { chat.Dispose(); chat = null; }
			if(chatdocker != null) { General.Interface.RemoveDocker(chatdocker); chatdocker = null; }
		}

		[BeginAction("ztchat")]
		private void ShowChat()
		{
			General.Interface.SelectDocker(chatdocker);
			if(chat == null || !chat.Running) chatpanel.SetStatus("не подключено — «Новый чат» или «Продолжить»", false, false);
		}

		private void Ui(System.Action a)
		{
			try { General.MainWindow.BeginInvoke((MethodInvoker)(() => a())); }
			catch(InvalidOperationException) { }
		}

		#endregion

		#region ================== Session

		// Запуск сеанса; resume — id прежней сессии Claude (null — новый чат). null — запущен, иначе — почему нет.
		internal string StartChat(string resume)
		{
			if(chat != null) { chat.Dispose(); chat = null; }
			chatpanel.CancelPermission();
			string dir = ProjectDir;
			if(!ProjectMap.IsProjectDir(dir)) return Fail("папка проекта не выбрана (ZT → «Папка проекта…»)");
			string url = Git.Run(dir, "config", "--get", "remote.origin.url").StdOut.Trim();
			int colon = url.IndexOf(':');
			if(colon <= 1 || url.Contains("://")) return Fail("сервер рабочей копии — не ИИ-машина по SSH (" + url + ")");
			string host = url.Substring(0, colon);
			List<string> ssh = SplitCommand(Git.Run(dir, "config", "--get", "core.sshCommand").StdOut.Trim());
			if(ssh.Count == 0) ssh.Add("ssh");

			// MCP-сервер UDB нужен Claude для живой карты: включить на время сеанса, если выключен
			if(mcp == null) SetMcpMode(McpMode.ReadWrite, false);
			if(mcp == null) return Fail("MCP-сервер UDB не запустился");

			List<string> setupnotes = new List<string>();     // заметки подготовки машины — в ленту после её очистки
			try
			{
				string setup = Exec(ssh[0], ssh.Skip(1).Concat(new[] { host, "bash -s" }), RemoteSetup(mcp.ChatToken), 60000) ?? "";
				System.Text.RegularExpressions.Match pm = System.Text.RegularExpressions.Regex.Match(setup, @"ZTPORT (\d+)");
				chatremoteport = pm.Success ? int.Parse(pm.Groups[1].Value, CultureInfo.InvariantCulture) : (ChatPortSetting > 0 ? ChatPortSetting : 47391);
				foreach(string line in setup.Split('\n')) if(line.StartsWith("ZTNOTE ", StringComparison.Ordinal)) setupnotes.Add(line.Substring(7).Trim());
			}
			catch(Exception ex) { return Fail("не удалось подготовить машину: " + ex.Message.Split('\n')[0]); }

			// Продолжение чата: прежние запросы и ответы — из файла сессии на машине (Claude помнит их и так, панель — нет)
			List<string[]> history = null;
			string histerr = null;
			if(resume != null)
			{
				try { history = ChatList.ParseHistory(Exec(ssh[0], ssh.Skip(1).Concat(new[] { host, "python3 -" }), ChatList.HistoryScript(resume), 60000)); }
				catch(Exception ex) { histerr = ex.Message.Split('\n')[0]; }
			}

			string cmd = ChatCommand.Length > 0 ? ChatCommand : "bash ~/.zt/chat.sh";
			if(resume != null) cmd += " --resume " + resume;
			cmd += " --permission-mode " + chatpanel.Mode;
			chatmodegood = chatpanel.Mode;
			// модель и уровень размышлений (значения — псевдонимы или имена моделей из списка Claude Code, без пробелов)
			if(chatpanel.Model.Length > 0) cmd += " --model " + chatpanel.Model;
			if(chatpanel.Effort.Length > 0) cmd += " --effort " + chatpanel.Effort;
			chatmodelgood = chatpanel.Model;
			effortrestart = false;
			chat = new ChatSession();
			ChatSession me = chat;
			chat.SessionStarted += id => Ui(() => { if(me != chat) return; ChatLastSession = id; chatpanel.SetStatus("сессия " + id, true, chat.Busy); });
			chat.TextDelta += t => Ui(() => { if(me == chat) chatpanel.Text(t); });
			chat.ToolUse += (n, w) => Ui(() => { if(me == chat) chatpanel.Tool(n, w); });
			chat.PermissionRequest += (id, tool, input) => Ui(() =>
			{
				if(me != chat) return;
				General.Interface.SelectDocker(chatdocker);     // ждёт человека — панель выдвинуть
				// вопрос Claude — варианты ответа, готовый план — «Выполнять / Доработать», остальное — «Разрешить / Отклонить»
				if(tool == "AskUserQuestion") chatpanel.AskQuestions(id, input);
				else if(tool == "ExitPlanMode") chatpanel.AskPlan(id, input);
				else chatpanel.AskPermission(id, tool, ChatSession.Summary(tool, input), input);
			});
			chat.ModeReported += m => Ui(() => { if(me == chat) { chatpanel.SetMode(m); chatmodegood = chatpanel.Mode; } });
			chat.ModeResult += (m, err) => Ui(() =>
			{
				if(me != chat) return;
				if(err == null) { chatmodegood = m; chatpanel.Note("режим: " + ChatPanel.ModeTitle(m)); return; }
				chatpanel.Error("режим «" + ChatPanel.ModeTitle(m) + "» не включился: " + err);
				chatpanel.SetMode(chatmodegood);
				ChatMode = chatmodegood;
			});
			chat.ModelsReported += list => Ui(() => { if(me == chat) chatpanel.SetModels(list); });
			chat.ModelReported += m => Ui(() =>
			{
				if(me != chat) return;
				if(m != chatpanel.ReportedModel) chatpanel.Note("модель: " + m + (chatpanel.Effort.Length > 0 ? ", размышления: " + ChatPanel.EffortTitle(chatpanel.Effort) : ""));
				chatpanel.ReportModel(m);
			});
			chat.ModelResult += (m, err) => Ui(() =>
			{
				if(me != chat) return;
				string mm = m == "default" ? "" : m;
				if(err == null) { chatmodelgood = mm; chatpanel.Note("модель: " + chatpanel.ModelTitle(mm) + " — со следующего ответа"); return; }
				chatpanel.Error("модель «" + chatpanel.ModelTitle(mm) + "» не включилась: " + err);
				chatpanel.SetModelQuiet(chatmodelgood);
				ChatModel = chatmodelgood;
			});
			chat.Ready += x => Ui(() =>
			{
				// запрос мог уйти сразу после запуска («Попросить ИИ свести») — тогда Claude уже думает
				if(me == chat && chat.SessionId == null) chatpanel.SetStatus(chat.Busy ? "Claude думает…" : "готово — пишите запрос", true, chat.Busy);
			});
			chat.TurnFinished += (text, error, seconds) => Ui(() =>
			{
				if(me != chat) return;
				if(error) chatpanel.Error(text.Length > 0 ? text : "ход прерван");     // «Стоп»: error_during_execution без текста
				chatpanel.TurnEnd(seconds > 0 ? string.Format(CultureInfo.InvariantCulture, "— ход завершён за {0:0} с", seconds) : "— ход завершён");
				chatpanel.SetStatus("сессия " + chat.SessionId, true, false);
				ScanOut(true);
				if(effortrestart) RestartForEffort();
			});
			chat.Info += t => Ui(() => { if(me == chat) chatpanel.Note(t); });
			chat.Exited += code => Ui(() =>
			{
				if(me != chat) return;
				chatpanel.CancelPermission();
				chatpanel.Note("сеанс завершён (код " + code + ")");
				chatpanel.SetStatus("не подключено — «Новый чат» или «Продолжить»", false, false);
			});
			chatpanel.Clear();
			chatpanel.ClearOutFiles();
			if(history != null) chatpanel.History(history);
			else if(histerr != null) chatpanel.Note("история чата не загружена: " + histerr);
			chatssh = ssh;
			chathost = host;
			ScanOut(false);     // что уже лежит в ~/out — не новое
			foreach(string n in setupnotes) chatpanel.Note(n);
			chatpanel.Note((resume != null ? "продолжение сессии " + resume : "новый чат") + " — " + host + ", MCP UDB через порт " + chatremoteport);
			try { chat.Start(ssh, host, chatremoteport, mcp.Port, cmd); }
			catch(Exception ex) { chat = null; return Fail("ssh не запустился: " + ex.Message); }
			chatpanel.SetStatus("подключение…", true, false);
			General.Interface.SelectDocker(chatdocker);
			return null;
		}

		// Выбор режима в панели: «Без вопросов» — только после подтверждения; идущему сеансу — на ходу, иначе — со следующего запуска
		private void ChatModeChanged(string mode, string prev)
		{
			if(mode == "bypassPermissions" &&
			   General.ShowWarningMessage("ZT: режим «Без вопросов».\n\nClaude на машине будет без спроса править и удалять файлы, " +
			                              "запускать любые команды и отправлять в git — от имени твоего пользователя. Вопросы Claude " +
			                              "(варианты ответа) и план по-прежнему показываются.\n\nВключить?", MessageBoxButtons.YesNo) != DialogResult.Yes)
			{
				chatpanel.SetMode(prev);
				return;
			}
			ChatMode = mode;
			if(chat != null && chat.Running)
			{
				try { chat.SetMode(mode); }
				catch(Exception ex) { chatpanel.Error(ex.Message); }
			}
			else chatpanel.Note("режим «" + ChatPanel.ModeTitle(mode) + "» — со следующего запуска чата");
		}

		// Выбор модели: идущему сеансу — на ходу (set_model, со следующего ответа), иначе — со следующего запуска
		private void ChatModelChanged(string model, string prev)
		{
			ChatModel = model;
			if(chat != null && chat.Running)
			{
				try { chat.SetModel(model.Length > 0 ? model : "default"); }
				catch(Exception ex) { chatpanel.Error(ex.Message); }
			}
			else chatpanel.Note("модель «" + chatpanel.ModelTitle(model) + "» — со следующего запуска чата");
		}

		// Выбор уровня размышлений: на ходу Claude Code его не меняет (set_effort нет) — сеанс перезапускается с той же
		// историей (--resume) и новым --effort; во время хода — после него
		private void ChatEffortChanged(string effort, string prev)
		{
			ChatEffort = effort;
			if(chat == null || !chat.Running) { chatpanel.Note("размышления «" + ChatPanel.EffortTitle(effort) + "» — со следующего запуска чата"); return; }
			if(chat.Busy) { effortrestart = true; chatpanel.Note("размышления «" + ChatPanel.EffortTitle(effort) + "» — после этого ответа (сеанс перезапустится с той же историей)"); return; }
			RestartForEffort();
		}

		private void RestartForEffort()
		{
			effortrestart = false;
			string sid = chat != null ? chat.SessionId : null;
			string why = StartChat(sid);
			if(why == null) chatpanel.Note("размышления: " + ChatPanel.EffortTitle(chatpanel.Effort) + (sid != null ? " — сеанс перезапущен с той же историей" : ""));
		}

		// Ответ на план: выполнять — сначала режим выполнения, потом разрешение (иначе первые правки пришли бы ещё в режиме
		// плана); доработать — отказ с замечанием, Claude продолжает планировать
		private void PlanAnswered(string id, string choice, Dictionary<string, object> input, string feedback)
		{
			if(chat == null || !chat.Running) return;
			try
			{
				if(choice == "keep")
				{
					chat.Answer(id, false, null, "Пользователь хочет доработать план" +
						(feedback.Length > 0 ? ": " + feedback : ". Спроси, что изменить, или предложи варианты."));
					return;
				}
				chatpanel.SetMode(choice);
				chat.SetMode(choice);
				chat.Answer(id, true, input, null);
			}
			catch(Exception ex) { chatpanel.Error(ex.Message); }
		}

		#region ================== Chat list

		// ssh рабочей копии и адрес машины (как у сеанса чата); null — сервер не машина по SSH
		private string ChatRemote(out List<string> ssh, out string host)
		{
			string bare;
			ssh = null; host = null;
			if(!ProjectMap.IsProjectDir(ProjectDir)) return "папка проекта не выбрана";
			return RemoteOf(ProjectDir, out ssh, out host, out bare) ? null : "сервер рабочей копии — не ИИ-машина по SSH";
		}

		// Чаты этой рабочей копии на машине — по файлам сессий Claude Code, новые первыми
		internal List<ChatInfo> LoadChatList()
		{
			List<string> ssh;
			string host, why = ChatRemote(out ssh, out host);
			if(why != null) throw new InvalidOperationException(why);
			return ChatList.ParseList(Exec(ssh[0], ssh.Skip(1).Concat(new[] { host, "python3 -" }), ChatList.ListScript, 60000));
		}

		// Название чата — в ~/.zt/chat-names.json на машине (пустое — снова по первому запросу). null — сохранено
		internal string RenameChat(string id, string name)
		{
			List<string> ssh;
			string host, why = ChatRemote(out ssh, out host);
			if(why != null) return why;
			try { Exec(ssh[0], ssh.Skip(1).Concat(new[] { host, "python3 -" }), ChatList.RenameScript(id, name), 60000); return null; }
			catch(Exception ex) { return "не сохранено: " + ex.Message.Split('\n')[0]; }
		}

		// «Чаты…»: список чатов на машине, выбранный — продолжить с историей
		private void ChooseChat()
		{
			List<ChatInfo> list;
			Cursor.Current = Cursors.WaitCursor;
			try { list = LoadChatList(); }
			catch(Exception ex) { chatpanel.Error("список чатов не получен: " + ex.Message.Split('\n')[0]); return; }
			finally { Cursor.Current = Cursors.Default; }
			if(list.Count == 0) { chatpanel.Note("чатов на машине ещё нет — «Новый чат»"); return; }
			string current = chat != null && chat.Running && chat.SessionId != null ? chat.SessionId : ChatLastSession;
			string id = ChatList.Choose(General.Interface, list, current, RenameChat);
			if(id != null) StartChat(id);
		}

		#endregion

		internal string SelectChatModelForMcp(string model, string effort)
		{
			// инструменты MCP и так идут в потоке интерфейса (McpServer.OnUi) — выбор сразу, ошибка возвращается
			if(model != null && !chatpanel.SelectModelFromUi(model)) return "нет модели «" + model + "» в списке";
			if(effort != null && !chatpanel.SelectEffortFromUi(effort)) return "нет уровня «" + effort + "»";
			return null;
		}

		internal bool SelectChatModeForMcp(string mode)
		{
			if(!ChatPanel.Modes.Any(x => x[0] == mode)) return false;
			Ui(() => chatpanel.SelectModeFromUi(mode));      // как выбор в списке; подтверждение «Без вопросов» — окном
			return true;
		}

		private string Fail(string why)
		{
			chatpanel.Error(why);
			chatpanel.SetStatus("не подключено", false, false);
			return why;
		}

		private void ChatSend(string text)
		{
			if(chat == null || !chat.Running) { chatpanel.Error("сеанс не запущен"); return; }
			int n = chatpanel.ImageCount;
			string labels = string.Join(", ", chatpanel.ImageLabels);
			List<byte[]> images = chatpanel.TakeImages();
			chatpanel.User(text + (n > 0 ? "\n🖼 " + labels : ""));
			if(chatpanel.SendFirst)
			{
				string sent = QuietSend();
				if(sent != null) chatpanel.Note(sent);
			}
			try { chat.Send(text, images); chatpanel.SetStatus("Claude думает…", true, true); }
			catch(Exception ex) { chatpanel.Error(ex.Message); }
		}

		// Файлы на машине: MCP-конфиг (обратный порт + токен) и запуск Claude Code; рабочая копия — «доверенная»,
		// иначе Claude игнорирует разрешения из .claude/settings.json проекта
		private string RemoteSetup(string token)
		{
			string mcpjson = new JavaScriptSerializer().Serialize(new Dictionary<string, object>
			{
				{ "mcpServers", new Dictionary<string, object>
					{
						{ "udb", new Dictionary<string, object>
							{
								{ "type", "http" }, { "url", "http://127.0.0.1:${P}/mcp" },
								{ "headers", new Dictionary<string, object> { { "Authorization", "Bearer " + token } } }
							}
						}
					}
				}
			});
			const string prompt = "Ты в чате панели Ultimate Doom Builder владельца проекта (плагин ZT). MCP-сервер udb — его UDB на ПК: " +
			                      "открытая карта (map_info, get_elements, set_fields, render_2d…) и окна UDB. Правки файлов проекта коммить и " +
			                      "отправляй по правилам проекта — владелец заберёт их кнопкой «Получить». Отдельные файлы для владельца " +
			                      "(картинки, отчёты, логи — не файлы проекта) клади в папку ~/out под простыми латинскими именами: в панели " +
			                      "появится кнопка скачать и открыть. Движок игры выбирает пользователь в UDB: GZDoom или UZDoom (выбор — " +
			                      "в ~/.zt/engine; check-zscript.py без --engine берёт его, --engine uzdoom — проверка в UZDoom). Отладка " +
			                      "ZScript и DECORATE — инструменты udb dbg_*: dbg_start (из чата по умолчанию target remote: UZDoom на этой " +
			                      "машине с твоей рабочей копией — src/ с незакоммиченными правками, WAD карт из wad-src) сразу с точками " +
			                      "(breakpoints — файл src/... и строки, functions — Класс.Метод), затем dbg_wait, dbg_stack, dbg_vars, " +
			                      "dbg_eval, dbg_step или dbg_continue; правка кода — и dbg_start заново; в конце dbg_stop. Игра: снимок — " +
			                      "dbg_game_screenshot, клавиши — dbg_game_keys, консоль — dbg_game_console (поверх PDA и меню консоль не " +
			                      "открывается — сначала клавиша {ESC}). Карта начинается с брифинга и сообщения PDA: листать — {ENTER}, " +
			                      "PDA закрыть — {ESC}; в игру, стоящую на точке, клавиши не доходят. Точку в коде каждого тика (WorldTick) " +
			                      "после осмотра убери (dbg_breakpoints) или дай ей счётчик — иначе игра останавливается каждый тик и до " +
			                      "карты не доходит. target local — игра на ПК пользователя: только если он сам попросил, UDB спросит его. " +
			                      "Отвечай по-русски.";
			return "set -e\numask 077\nmkdir -p ~/.zt ~/out\n" +
			       // порт обратного туннеля — свой у каждого пользователя машины (см. ChatPortSetting)
			       "P=" + (ChatPortSetting > 0 ? ChatPortSetting.ToString(CultureInfo.InvariantCulture) : "") + "\n" +
			       "[ -n \"$P\" ] || P=$((47390 + $(id -u) - 1000))\n" +
			       "{ [ \"$P\" -ge 1024 ] && [ \"$P\" -le 65535 ]; } || P=47391\n" +
			       // порт держит прежний сеанс чата этого же пользователя: UDB упал или закрыт с открытым чатом — ssh на ПК и сеанс
			       // на машине остались (sshd без ClientAliveInterval о разрыве не узнаёт), новый -R падал «remote port forwarding
			       // failed». ss -p номер sshd не покажет (процесс закрыт для чтения), поэтому сеансы чата — по Claude этого
			       // пользователя с --mcp-config ~/.zt/udb-mcp.json: он и его sshd завершаются, порт освобождается. Git и сессии
			       // Claude Desktop не трогаются. Занят чужим — следующий свободный (+100)
			       "if ss -ltnH \"sport = :$P\" | grep -q .; then\n" +
			       "  for c in $(pgrep -u \"$(id -u)\" -f -- \"--mcp-config $HOME/.zt/udb-mcp.json\"); do\n" +
			       "    pp=$(ps -o ppid= -p \"$c\" | tr -d ' '); pc=$(ps -o comm= -p \"$pp\" 2>/dev/null)\n" +
			       "    kill \"$c\" 2>/dev/null || continue\n" +
			       "    case \"$pc\" in sshd*) kill \"$pp\" 2>/dev/null ;; esac\n" +
			       "    echo \"ZTNOTE порт $P держал прежний сеанс чата — он завершён\"\n" +
			       "  done\n" +
			       "fi\n" +
			       "for i in 1 2 3 4 5 6 7 8 9 10; do ss -ltnH \"sport = :$P\" | grep -q . || break; sleep 0.3; done\n" +
			       "k=0; while ss -ltnH \"sport = :$P\" | grep -q . && [ $k -lt 20 ]; do P=$((P + 100)); k=$((k + 1)); done\n" +
			       "[ $k -eq 0 ] || echo \"ZTNOTE порт занят другим процессом — взят $P\"\n" +
			       "cat > ~/.zt/udb-mcp.json <<ZTEOF\n" + mcpjson + "\nZTEOF\n" +
			       "cat > ~/.zt/chat.sh <<'ZTEOF'\n" +
			       "#!/usr/bin/env bash\n" +
			       "# ZT: чат UDB — немодифицированный Claude Code пользователя в его рабочей копии (файл пишет плагин ZTProject)\n" +
			       "cd \"${ZT_CHAT_DIR:-$HOME/projects/ZeroTolerance}\" || exit 1\n" +
			       "C=$(command -v claude || ls -1t \"$HOME\"/.local/bin/claude \"$HOME\"/.claude/remote/ccd-cli/* 2>/dev/null | head -1)\n" +
			       "[ -n \"$C\" ] || { echo '{\"type\":\"result\",\"is_error\":true,\"result\":\"на машине не найден Claude Code\"}'; exit 1; }\n" +
			       "exec \"$C\" -p --input-format stream-json --output-format stream-json --verbose --include-partial-messages \\\n" +
			       // режим — аргументом от панели (--permission-mode, на ходу — set_permission_mode); «Без вопросов» включается
			       // только после подтверждения в панели, но разрешён заранее, иначе на ходу его не включить
			       "  --permission-prompt-tool stdio --allow-dangerously-skip-permissions --mcp-config \"$HOME/.zt/udb-mcp.json\" --strict-mcp-config \\\n" +
			       "  --allowedTools \"" + string.Join(",", mcptools.ChatAllowedNames().Select(n => "mcp__udb__" + n)) + "\" \\\n" +
			       "  --append-system-prompt \"" + prompt + "\" \"$@\"\n" +
			       "ZTEOF\n" +
			       "chmod 700 ~/.zt/chat.sh\n" +
			       "python3 - <<'ZTEOF'\n" +
			       "import json, os\n" +
			       "p = os.path.expanduser('~/.claude.json')\n" +
			       "d = json.load(open(p)) if os.path.exists(p) else {}\n" +
			       "w = os.path.expanduser(os.environ.get('ZT_CHAT_DIR', '~/projects/ZeroTolerance'))\n" +
			       "pr = d.setdefault('projects', {}).setdefault(w, {})\n" +
			       "if not pr.get('hasTrustDialogAccepted'):\n" +
			       "    pr['hasTrustDialogAccepted'] = True\n" +
			       "    json.dump(d, open(p, 'w'), indent=2)\n" +
			       "ZTEOF\n" +
			       "echo \"ZTPORT $P\"\n";
		}

		#endregion

		#region ================== Attachments and sending

		// «Выделенное»: номера выделенных элементов карты (как в TEXTMAP) — подробности Claude возьмёт через MCP
		private void AttachSelection()
		{
			if(General.Map == null) { chatpanel.Note("карта не открыта"); return; }
			CodeImp.DoomBuilder.Map.MapSet m = General.Map.Map;
			List<string> parts = new List<string>();
			Func<string, IEnumerable<int>, string> fmt = (name, ids) =>
			{
				List<int> l = ids.ToList();
				return l.Count == 0 ? null : name + " " + string.Join(", ", l.Take(60)) + (l.Count > 60 ? " … (всего " + l.Count + ")" : "");
			};
			foreach(string s in new[]
			{
				fmt("секторы", m.GetSelectedSectors(true).Select(x => x.Index)),
				fmt("линии", m.GetSelectedLinedefs(true).Select(x => x.Index)),
				fmt("вещи", m.GetSelectedThings(true).Select(x => x.Index)),
				fmt("вершины", m.GetSelectedVertices(true).Select(x => x.Index))
			}) if(s != null) parts.Add(s);
			if(parts.Count == 0) { chatpanel.Note("на карте ничего не выделено"); return; }
			chatpanel.InsertText("[в UDB выделено на " + General.Map.Options.CurrentName + " (revision " + McpTools.Revision + "): " + string.Join("; ", parts) + "]");
		}

		// «Картинка карты»: схема видимой области 2D-вида (в 3D — вокруг выделенного или вся карта), выделенное подсвечено
		// номерами; уходит картинкой в следующем сообщении, в поле запроса — подпись с координатами области
		internal string AttachMapImage()
		{
			if(General.Map == null) { chatpanel.Note("карта не открыта"); return null; }
			CodeImp.DoomBuilder.Map.MapSet m = General.Map.Map;
			Dictionary<string, List<int>> hl = new Dictionary<string, List<int>>();
			Action<string, IEnumerable<int>> add = (k, ids) => { List<int> l = ids.ToList(); if(l.Count > 0) hl[k] = l; };
			add("sector", m.GetSelectedSectors(true).Select(x => x.Index));
			add("linedef", m.GetSelectedLinedefs(true).Select(x => x.Index));
			add("thing", m.GetSelectedThings(true).Select(x => x.Index));
			add("vertex", m.GetSelectedVertices(true).Select(x => x.Index));
			double[] rect = null;
			if(General.Editing.Mode is ClassicMode && General.Interface.Display != null)
			{
				System.Drawing.Size s = General.Interface.Display.ClientSize;
				Vector2D lt = General.Map.Renderer2D.DisplayToMap(new Vector2D(0, 0));
				Vector2D rb = General.Map.Renderer2D.DisplayToMap(new Vector2D(s.Width, s.Height));
				rect = new[] { lt.x, rb.y, rb.x, lt.y };
			}
			byte[] png = MapRender.Render(hl, rect, 512, 1400, true, true);
			string name = General.Map.Options.CurrentName;
			chatpanel.AddImage("схема " + name, png);
			string caption = "[картинка: схема карты " + name + " из UDB" +
				(rect != null ? string.Format(CultureInfo.InvariantCulture, ", область x {0:0}…{1:0}, y {2:0}…{3:0}", rect[0], rect[2], rect[1], rect[3]) : "") +
				(hl.Count > 0 ? ", выделенное подсвечено номерами" : "") + "]";
			chatpanel.InsertText(caption);
			return caption;
		}

		// «Скриншот»: главное окно UDB как есть
		internal string AttachScreenshot()
		{
			byte[] png = UiAutomation.Capture("");
			chatpanel.AddImage("скриншот UDB", png);
			return "скриншот " + png.Length / 1024 + " КБ";
		}

		private void AttachFileDialog()
		{
			using(OpenFileDialog d = new OpenFileDialog { Title = "Файл для Claude", Filter = "Все файлы|*.*" })
			{
				if(ProjectMap.IsProjectDir(ProjectDir)) d.InitialDirectory = ProjectDir;
				if(d.ShowDialog(General.MainWindow) == DialogResult.OK) chatpanel.Note(AttachFile(d.FileName));
			}
		}

		// Файл проекта — путем в поле запроса (Claude читает его в своей рабочей копии); картинка вне проекта — вложением
		internal string AttachFile(string path)
		{
			string full = Path.GetFullPath(path);
			string dir = ProjectDir;
			if(ProjectMap.IsProjectDir(dir))
			{
				string root = Path.GetFullPath(dir).TrimEnd('\\', '/') + "\\";
				if(full.StartsWith(root, StringComparison.OrdinalIgnoreCase))
				{
					string rel = full.Substring(root.Length).Replace('\\', '/');
					chatpanel.InsertText("[файл проекта: " + rel + "]");
					return "в запрос добавлен путь " + rel + (chatpanel.SendFirst ? "" : " — без «Сначала отправить мои правки» Claude увидит версию с сервера");
				}
			}
			string ext = Path.GetExtension(full).ToLowerInvariant();
			if(ext == ".png" || ext == ".jpg" || ext == ".jpeg" || ext == ".bmp" || ext == ".gif")
			{
				chatpanel.AddImage(Path.GetFileName(full), ImageAsPng(full));
				return "картинка " + Path.GetFileName(full) + " добавлена к сообщению";
			}
			return "файл вне проекта — Claude на машине его не увидит; положите его в проект или пришлите картинкой";
		}

		// Картинка из файла — PNG не больше 1568 px по длинной стороне (больше API всё равно уменьшает)
		private static byte[] ImageAsPng(string path)
		{
			using(System.Drawing.Image src = System.Drawing.Image.FromFile(path))
			{
				double k = Math.Min(1.0, 1568.0 / Math.Max(src.Width, src.Height));
				int w = Math.Max(1, (int)(src.Width * k)), h = Math.Max(1, (int)(src.Height * k));
				using(System.Drawing.Bitmap bmp = new System.Drawing.Bitmap(w, h))
				using(MemoryStream ms = new MemoryStream())
				{
					using(System.Drawing.Graphics g = System.Drawing.Graphics.FromImage(bmp))
					{
						g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.HighQualityBicubic;
						g.DrawImage(src, 0, 0, w, h);
					}
					bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
					return ms.ToArray();
				}
			}
		}

		#endregion

		#region ================== AI merge

		// «Попросить ИИ свести» доступно, если сервер рабочей копии — машина по SSH (там Claude пользователя)
		private static bool CanAskAiMerge(string dir)
		{
			string url = Git.Run(dir, "config", "--get", "remote.origin.url").StdOut.Trim();
			int colon = url.IndexOf(':');
			return colon > 1 && !url.Contains("://");
		}

		// Конфликт при «Получить» → свести силами Claude (ZT/workbench-plan.md §2.3, п. 4): слияние отменяется, локальный коммит
		// уходит на сервер во временную ветку <ветка>-merge-<время> (у дизайнера — design-merge-…, её пропускает хук прав),
		// Claude сливает её в свою рабочую копию и отправляет ветку; человек потом жмёт «Получить» — это перемотка вперёд
		private void AskAiMerge(string dir, string branch, List<string> conflicts, bool mapconflicts)
		{
			string local = Git.Run(dir, "rev-parse", "--short", "HEAD").StdOut.Trim();
			Git.Run(dir, "merge", "--abort");
			string temp = branch + "-merge-" + DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
			GitResult p = Git.Run(dir, "push", "origin", "HEAD:refs/heads/" + temp);
			if(!p.Ok)
			{
				Dialogs.ShowText(General.Interface, "ZT: временная ветка не отправлена",
					"Слияние отменено, ваши правки на месте (локальный коммит " + local + ").\r\n\r\n" + p.Output);
				return;
			}
			string msg = "Сведи мои правки из UDB с сервером. Ветка " + temp + " — мои правки (локальный коммит " + local + "); при «Получить» " +
			             "она конфликтует с " + branch + " с сервера в файлах:\n" + string.Join("\n", conflicts.Select(c => "  - " + c)) + "\n\n" +
			             "Что сделать: в своей рабочей копии обнови " + branch + " с сервера (git fetch), слей в неё origin/" + temp + ", разреши " +
			             "конфликты по смыслу, сохранив правки обеих сторон (TEXTMAP карт сливает драйвер merge=udmf); если правки " +
			             "противоречат друг другу — спроси меня. Прогони проверки по правилам проекта. Закоммить слияние и отправь " + branch +
			             " на сервер — на этот коммит и push я согласен. Потом удали временную ветку: git push origin --delete " + temp +
			             ". Результат я заберу кнопкой «Получить»." +
			             (mapconflicts ? "\n\nВ картах конфликтуют поля: драйвер merge=udmf оставляет в TEXTMAP значение нашей стороны " +
			                             "(той ветки, в которую сливаешь) и печатает список конфликтов (элемент, поле, база / наше / их); " +
			                             "нужное значение поправь прямо в TEXTMAP — номера элементов в списке как в файле результата." : "");
			General.Interface.DisplayStatus(StatusType.Info, "ZT: правки во временной ветке " + temp + " — Claude сводит их в чате.");

			if(chat == null || !chat.Running)
			{
				string why = StartChat(null);
				if(why != null)
				{
					Dialogs.ShowText(General.Interface, "ZT: чат не запустился",
						"Ваши правки отправлены во временную ветку " + temp + ", слияние отменено. Чат не запустился (" + why + ") — " +
						"попросите Claude свести их сами, например так:\r\n\r\n" + msg);
					return;
				}
			}
			General.Interface.SelectDocker(chatdocker);
			if(chat.Busy)
			{
				chatpanel.InsertText(msg);
				chatpanel.Note("Claude сейчас занят — запрос на слияние в поле ввода, отправьте его, когда ход закончится");
				return;
			}
			chatpanel.User(msg);
			try { chat.Send(msg, null); chatpanel.SetStatus("Claude сводит правки…", true, true); }
			catch(Exception ex) { chatpanel.Error(ex.Message); chatpanel.InsertText(msg); }
		}

		#endregion

		#region ================== Files from Claude (~/out)

		// Сверка ~/out на машине (в фоне): новые и изменившиеся файлы — карточки в панели. announce=false — только запомнить
		private void ScanOut(bool announce)
		{
			List<string> ssh = chatssh;
			string host = chathost;
			if(ssh == null || host == null) return;
			new Thread(() =>
			{
				string listing;
				try { listing = Exec(ssh[0], ssh.Skip(1).Concat(new[] { "-n", host, "mkdir -p ~/out && cd ~/out && find . -type f ! -name '*.part' -printf '%T@ %s %P\\n'" }), null, 60000); }
				catch(Exception ex) { if(announce) Ui(() => chatpanel.Note("~/out не прочитана: " + ex.Message.Split('\n')[0])); return; }
				List<KeyValuePair<string, long>> fresh = new List<KeyValuePair<string, long>>();
				lock(outseen)
				{
					if(!announce) outseen.Clear();
					foreach(string line in listing.Split('\n'))
					{
						string[] f = line.Trim().Split(new[] { ' ' }, 3);
						if(f.Length < 3 || f[2].Length == 0) continue;
						string stamp = f[0] + " " + f[1], old;
						if(outseen.TryGetValue(f[2], out old) && old == stamp) continue;
						outseen[f[2]] = stamp;
						long size;
						if(announce && long.TryParse(f[1], out size)) fresh.Add(new KeyValuePair<string, long>(f[2], size));
					}
				}
				if(fresh.Count > 0) Ui(() => { foreach(KeyValuePair<string, long> kv in fresh) chatpanel.AddOutFile(kv.Key, kv.Value); });
			}) { IsBackground = true, Name = "ZT chat out scan" }.Start();
		}

		internal static string OutDir { get { return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ZTWorkbench", "out"); } }

		// Скачать файл из ~/out в %LOCALAPPDATA%\ZTWorkbench\out и открыть программой по умолчанию (в фоне)
		internal void DownloadOutFile(string name, bool open)
		{
			List<string> ssh = chatssh;
			string host = chathost;
			if(ssh == null || host == null) { chatpanel.Error("сеанс чата не запускался — машина неизвестна"); return; }
			if(name.Split('/').Any(x => x == ".." || x.Length == 0)) { chatpanel.Error("странное имя файла: " + name); return; }
			string local = Path.Combine(OutDir, name.Replace('/', '\\'));
			chatpanel.Note("качаю " + name + "…");
			new Thread(() =>
			{
				try
				{
					Directory.CreateDirectory(Path.GetDirectoryName(local));
					string part = local + ".part";
					if(File.Exists(part)) File.Delete(part);
					string scp = ssh[0] == "ssh" ? "scp" : Path.Combine(Path.GetDirectoryName(ssh[0]) ?? "", "scp" + Path.GetExtension(ssh[0]));
					Exec(scp, ssh.Skip(1).Concat(new[] { "-q", host + ":out/" + name, part }), null, 3600000);
					if(File.Exists(local)) File.Delete(local);
					File.Move(part, local);
					Ui(() =>
					{
						chatpanel.Note("скачано: " + local);
						if(open)
						{
							try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(local) { UseShellExecute = true }); }
							catch(Exception ex) { chatpanel.Error("не открылся: " + ex.Message); }
						}
					});
				}
				catch(Exception ex) { Ui(() => chatpanel.Error("не скачан " + name + ": " + ex.Message.Split('\n')[0])); }
			}) { IsBackground = true, Name = "ZT chat out download" }.Start();
		}

		#endregion

		#region ================== Sending

		// Перед запросом: сохранить карту, закоммитить и отправить неотправленное (без окна комментария). null — нечего
		private string QuietSend()
		{
			string dir = ProjectDir;
			if(!ProjectMap.IsProjectDir(dir)) return null;
			if(!SaveProjectMap()) return "карта не сохранена — правки не отправлены";
			List<string> changes = Git.Lines(Git.Run(dir, "status", "--porcelain"));
			if(changes.Count == 0) return null;
			busy++;
			try
			{
				Cursor.Current = Cursors.WaitCursor;
				string branch = CurrentBranch(dir);
				string checks = ChecksNote(dir, changes);
				if(checks != null) chatpanel.Note(checks);
				Git.Run(dir, "add", "-A");
				GitResult c = Git.CommitWithMessage(dir, "UDB: " + SummaryLine(changes) + "\n\n" + Summarize(changes) +
					"\n\nОтправлено перед запросом в чат Claude.\n");
				if(!c.Ok) return "коммит не удался: " + c.Output.Split('\n')[0];
				Push(dir, branch);
				return "правки из UDB отправлены в " + branch + ": " + SummaryLine(changes);
			}
			finally
			{
				busy--;
				SyncWatch();
				Cursor.Current = Cursors.Default;
			}
		}

		#endregion

		#region ================== For MCP

		internal ChatPanel ChatPanelForMcp { get { return chatpanel; } }
		internal string AttachSelectionForMcp() { AttachSelection(); return chatpanel.InputText; }
		internal void ScanOutForMcp() { ScanOut(true); }
		internal ChatSession ChatForMcp { get { return chat; } }

		#endregion
	}
}
