#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.Linq;
using System.Web.Script.Serialization;
using System.Windows.Forms;

#endregion

namespace CodeImp.DoomBuilder.ZTProject.Chat
{
	// Чат на машине: id сессии Claude Code, своё название (~/.zt/chat-names.json), первый запрос, число запросов, когда менялся
	internal sealed class ChatInfo
	{
		public string Id, Name, First, Entry;
		public int Prompts;
		public DateTime Updated;

		public string Title { get { return Name.Length > 0 ? Name : First.Replace("\r", " ").Replace("\n", " "); } }
	}

	// Список чатов и история чата — по файлам сессий Claude Code на машине (~/.claude/projects/<папка>/<id>.jsonl).
	// Скрипты на Python идут в stdin `python3 -`, данные (id, название) встроены в них JSON-литералом — без кавычек в ssh.
	internal static class ChatList
	{
		#region ================== Remote scripts

		// Общее: папка сессий рабочей копии (как её называет Claude Code) и текст сообщения пользователя без служебных вставок
		private const string COMMON = @"import json, os, glob, re, sys
d = os.path.expanduser(os.environ.get('ZT_CHAT_DIR', '~/projects/ZeroTolerance'))
proj = os.path.expanduser('~/.claude/projects/' + re.sub(r'[^A-Za-z0-9]', '-', d))
names_path = os.path.expanduser('~/.zt/chat-names.json')

def load_names():
    try:
        return json.load(open(names_path, encoding='utf-8'))
    except Exception:
        return {}

def text_of(c):
    if isinstance(c, str):
        parts, pics = [c], 0
    elif isinstance(c, list):
        parts = [b.get('text', '') for b in c if isinstance(b, dict) and b.get('type') == 'text']
        pics = sum(1 for b in c if isinstance(b, dict) and b.get('type') == 'image')
        if any(isinstance(b, dict) and b.get('type') == 'tool_result' for b in c):
            return ''
    else:
        return ''
    t = re.sub(r'<system-reminder>.*?</system-reminder>', '', '\n'.join(parts), flags=re.S).strip()
    if pics:
        t = (t + '\n' if t else '') + '[картинок: %d]' % pics
    return t

def lines(f):
    for l in open(f, encoding='utf-8', errors='replace'):
        try:
            yield json.loads(l)
        except Exception:
            pass
";

		private const string LIST = @"
names = load_names()
out = []
for f in sorted(glob.glob(proj + '/*.jsonl'), key=os.path.getmtime, reverse=True)[:80]:
    first, prompts, entry = None, 0, ''
    for m in lines(f):
        if not entry and m.get('entrypoint'):
            entry = m['entrypoint']
        if m.get('type') != 'user' or m.get('isMeta'):
            continue
        t = text_of(m.get('message', {}).get('content'))
        if t:
            prompts += 1
            first = first or t
    if prompts:
        sid = os.path.basename(f)[:-6]
        out.append({'id': sid, 'name': names.get(sid, ''), 'first': first[:300], 'prompts': prompts,
                    'updated': int(os.path.getmtime(f)), 'entry': entry})
print(json.dumps(out, ensure_ascii=False))
";

		// История: ['u', текст] — запросы, ['a', текст] — ответы, ['t', инструмент, что делает] — шаги; последние 400
		private const string HISTORY = @"
def what(i):
    if not isinstance(i, dict):
        return ''
    q = i.get('questions')
    if isinstance(q, list) and q and isinstance(q[0], dict):
        return str(q[0].get('question', ''))[:160]
    for k in ('file_path', 'command', 'pattern', 'path', 'url', 'description', 'prompt'):
        v = i.get(k)
        if isinstance(v, str) and v:
            return v.replace('\n', ' ')[:160]
    return ', '.join(list(i.keys())[:4])

items = []
for m in lines(os.path.join(proj, SID + '.jsonl')):
    t = m.get('type')
    if t == 'user' and not m.get('isMeta'):
        x = text_of(m.get('message', {}).get('content'))
        if x:
            items.append(['u', x])
    elif t == 'assistant':
        c = m.get('message', {}).get('content')
        for b in (c if isinstance(c, list) else []):
            if not isinstance(b, dict):
                continue
            if b.get('type') == 'text' and b.get('text', '').strip():
                if items and items[-1][0] == 'a':
                    items[-1][1] += '\n' + b['text']
                else:
                    items.append(['a', b['text']])
            elif b.get('type') == 'tool_use':
                items.append(['t', b.get('name', ''), what(b.get('input'))])
print(json.dumps(items[-400:], ensure_ascii=False))
";

		private const string RENAME = @"
names = load_names()
if NAME:
    names[SID] = NAME
else:
    names.pop(SID, None)
os.umask(0o077)
os.makedirs(os.path.dirname(names_path), exist_ok=True)
json.dump(names, open(names_path, 'w', encoding='utf-8'), ensure_ascii=False, indent=1)
print('ok')
";

		private static readonly JavaScriptSerializer Json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };

		public static string ListScript { get { return COMMON + LIST; } }
		public static string HistoryScript(string id) { return COMMON + "SID = " + Json.Serialize(id) + "\n" + HISTORY; }
		public static string RenameScript(string id, string name) { return COMMON + "SID = " + Json.Serialize(id) + "\nNAME = " + Json.Serialize(name ?? "") + "\n" + RENAME; }

		#endregion

		#region ================== Parsing

		public static List<ChatInfo> ParseList(string output)
		{
			List<ChatInfo> list = new List<ChatInfo>();
			object[] arr = Json.DeserializeObject(LastLine(output)) as object[];
			if(arr == null) return list;
			foreach(Dictionary<string, object> d in arr.OfType<Dictionary<string, object>>())
				list.Add(new ChatInfo
				{
					Id = Str(d, "id"), Name = Str(d, "name"), First = Str(d, "first"), Entry = Str(d, "entry"),
					Prompts = d.ContainsKey("prompts") ? Convert.ToInt32(d["prompts"], CultureInfo.InvariantCulture) : 0,
					Updated = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(d.ContainsKey("updated") ? Convert.ToDouble(d["updated"], CultureInfo.InvariantCulture) : 0).ToLocalTime()
				});
			return list;
		}

		// Элементы истории: { "u", текст } / { "a", текст } / { "t", инструмент, что }
		public static List<string[]> ParseHistory(string output)
		{
			List<string[]> list = new List<string[]>();
			object[] arr = Json.DeserializeObject(LastLine(output)) as object[];
			if(arr == null) return list;
			foreach(object[] it in arr.OfType<object[]>())
				list.Add(it.Select(x => x as string ?? "").ToArray());
			return list;
		}

		private static string LastLine(string s)
		{
			string[] l = s.Replace("\r\n", "\n").Split('\n').Where(x => x.Trim().Length > 0).ToArray();
			return l.Length > 0 ? l[l.Length - 1] : "[]";
		}

		private static string Str(Dictionary<string, object> d, string k) { object v; return d.TryGetValue(k, out v) ? v as string ?? "" : ""; }

		#endregion

		#region ================== Dialog

		// Окно «Чаты»: выбор чата для продолжения (null — отмена). rename(id, name) — сохранить название на машине
		public static string Choose(IWin32Window owner, List<ChatInfo> chats, string current, Func<string, string, string> rename)
		{
			using(Form f = new Form
			{
				Text = "ZT: чаты с Claude",
				FormBorderStyle = FormBorderStyle.Sizable,
				StartPosition = FormStartPosition.CenterParent,
				ClientSize = new Size(780, 420),
				MinimizeBox = false,
				ShowInTaskbar = false
			})
			{
				Label hint = new Label
				{
					Dock = DockStyle.Top, Height = 34, Padding = new Padding(8, 6, 8, 0),
					Text = "Чаты этой рабочей копии на машине. Двойной щелчок или «Продолжить» — продолжить чат: Claude помнит разговор, " +
					       "история появится в панели."
				};
				ListView lv = new ListView { Dock = DockStyle.Fill, View = View.Details, FullRowSelect = true, HideSelection = false, MultiSelect = false, GridLines = true };
				lv.Columns.Add("Изменён", 120);
				lv.Columns.Add("Чат", 520);
				lv.Columns.Add("Запросов", 70);
				Action fill = () =>
				{
					lv.BeginUpdate();
					lv.Items.Clear();
					foreach(ChatInfo c in chats)
					{
						ListViewItem it = new ListViewItem(new[] { c.Updated.ToString("dd.MM.yyyy HH:mm"), c.Title, c.Prompts.ToString(CultureInfo.InvariantCulture) }) { Tag = c };
						if(c.Id == current) it.Font = new Font(lv.Font, FontStyle.Bold);
						lv.Items.Add(it);
					}
					if(lv.Items.Count > 0) lv.Items[0].Selected = true;
					lv.EndUpdate();
				};
				fill();

				FlowLayoutPanel bottom = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 42, Padding = new Padding(6) };
				Button cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Width = 90 };
				Button open = new Button { Text = "Продолжить", DialogResult = DialogResult.OK, Width = 110 };
				Button ren = new Button { Text = "Переименовать…", Width = 120 };
				Label err = new Label { AutoSize = true, ForeColor = Color.FromArgb(180, 40, 40), Padding = new Padding(0, 8, 0, 0) };
				bottom.Controls.AddRange(new Control[] { cancel, open, ren, err });
				f.AcceptButton = open;
				f.CancelButton = cancel;
				lv.DoubleClick += (s, e) => { if(lv.SelectedItems.Count > 0) f.DialogResult = DialogResult.OK; };
				ren.Click += (s, e) =>
				{
					if(lv.SelectedItems.Count == 0) return;
					ChatInfo c = (ChatInfo)lv.SelectedItems[0].Tag;
					string name = AskName(f, c.Title);
					if(name == null) return;
					string why = rename(c.Id, name);
					if(why != null) { err.Text = why; return; }
					c.Name = name;
					fill();
					foreach(ListViewItem it in lv.Items) it.Selected = it.Tag == c;
				};

				f.Controls.Add(lv);
				f.Controls.Add(hint);
				f.Controls.Add(bottom);
				if(f.ShowDialog(owner) != DialogResult.OK || lv.SelectedItems.Count == 0) return null;
				return ((ChatInfo)lv.SelectedItems[0].Tag).Id;
			}
		}

		// Название чата; пустое — снова по первому запросу. null — отмена
		private static string AskName(IWin32Window owner, string current)
		{
			using(Form f = new Form
			{
				Text = "ZT: название чата", FormBorderStyle = FormBorderStyle.FixedDialog, StartPosition = FormStartPosition.CenterParent,
				ClientSize = new Size(460, 96), MinimizeBox = false, MaximizeBox = false, ShowInTaskbar = false
			})
			{
				Label l = new Label { Dock = DockStyle.Top, Height = 22, Padding = new Padding(8, 6, 8, 0), Text = "Название (пусто — по первому запросу):" };
				TextBox tb = new TextBox { Dock = DockStyle.Top, Text = current.Length > 80 ? current.Substring(0, 80) : current };
				FlowLayoutPanel p = new FlowLayoutPanel { Dock = DockStyle.Bottom, FlowDirection = FlowDirection.RightToLeft, Height = 40, Padding = new Padding(6) };
				Button cancel = new Button { Text = "Отмена", DialogResult = DialogResult.Cancel, Width = 90 };
				Button ok = new Button { Text = "Сохранить", DialogResult = DialogResult.OK, Width = 100 };
				p.Controls.AddRange(new Control[] { cancel, ok });
				f.AcceptButton = ok;
				f.CancelButton = cancel;
				f.Controls.Add(tb);
				f.Controls.Add(l);
				f.Controls.Add(p);
				f.Shown += (s, e) => { tb.Focus(); tb.SelectAll(); };
				return f.ShowDialog(owner) == DialogResult.OK ? tb.Text.Trim() : null;
			}
		}

		#endregion
	}
}
