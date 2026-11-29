#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

#endregion

namespace ZTMapMerge.Checks
{
	public enum CheckSeverity { Error, Warning }

	public sealed class CheckIssue
	{
		public CheckSeverity Severity;
		public string Check;        // names, copies, eol, language, sound, sprite
		public string File;         // путь от корня проекта через «/»
		public int Line;            // 0 — без строки
		public string Message;

		public override string ToString()
		{
			return (Severity == CheckSeverity.Error ? "ошибка" : "внимание") + " [" + Check + "] " + File + (Line > 0 ? ":" + Line : "") + " — " + Message;
		}
	}

	// Быстрые проверки проекта перед «Отправить» (ZT/workbench-plan.md §12), каждая — из реального случая: имена не из ASCII
	// («HELВ.png»), мусор «* (1).*» из присланных билдов, menudef.txt с LF, ключи LANGUAGE, звуки SNDINFO, кадры спрайтов
	// (анимация дробовика). Только System.IO и zip: файл общий у плагина ZTProject (.NET Framework 4.7.2, C# 7.3) и утилиты
	// ZTMapMerge (команда check). extra — архивы и WAD, которые игра грузит вместе с модом (gzdoom.pk3, IWAD, сторонние
	// pk3): их строки, звуки и спрайты тоже считаются определёнными.
	public static class ProjectChecks
	{
		#region ================== Run

		public static List<CheckIssue> Run(string projectdir, IEnumerable<string> extra)
		{
			List<CheckIssue> issues = new List<CheckIssue>();
			string root = Path.GetFullPath(projectdir).TrimEnd('\\', '/');
			List<string> files = new List<string>();
			foreach(string top in new[] { "src", "wad-src" })
			{
				string d = Path.Combine(root, top);
				if(Directory.Exists(d))
					files.AddRange(Directory.GetFiles(d, "*", SearchOption.AllDirectories).Select(f => f.Substring(root.Length + 1).Replace('\\', '/')));
			}
			files.Sort(StringComparer.OrdinalIgnoreCase);

			Names(files, issues);
			Copies(files, issues);
			LineEndings(root, issues);

			Resources res = new Resources();
			foreach(string e in extra ?? Enumerable.Empty<string>()) res.AddArchive(e);
			List<string> srcfiles = files.Where(f => f.StartsWith("src/", StringComparison.OrdinalIgnoreCase)).ToList();
			res.AddProject(root, srcfiles);
			Language(root, srcfiles, res, issues);
			Sounds(root, srcfiles, res, issues);
			Sprites(root, srcfiles, res, issues);
			return issues;
		}

		private static void Add(List<CheckIssue> issues, CheckSeverity s, string check, string file, int line, string message)
		{
			issues.Add(new CheckIssue { Severity = s, Check = check, File = file, Line = line, Message = message });
		}

		#endregion

		#region ================== Names, copies, line endings

		// Имена только из ASCII: GZDoom и zip на чужих системах портят остальное
		private static void Names(List<string> files, List<CheckIssue> issues)
		{
			foreach(string f in files)
				if(f.Any(c => c > 126 || c < 32))
					Add(issues, CheckSeverity.Error, "names", f, 0, "в имени файла не ASCII-символы — переименуйте латиницей");
		}

		private static readonly Regex CopyName = new Regex(@"( \(\d+\)| - (копия|Copy)( \(\d+\))?|^(Копия|Copy of) )(\.[^./]+)?$|( \(\d+\)| - (копия|Copy))\.[^./]+$", RegexOptions.IgnoreCase);

		// Мусор копирования из присланных билдов: «x (1).png», «x - копия.png». Одинаковое содержимое под разными именами
		// не ищется: в моде это норма (пробелы шрифтов, повторённые кадры спрайтов) — на проекте 500 таких пар.
		private static void Copies(List<string> files, List<CheckIssue> issues)
		{
			foreach(string f in files)
				if(CopyName.IsMatch(Path.GetFileName(f)))
					Add(issues, CheckSeverity.Warning, "copies", f, 0, "похоже на копию файла (« (1)», «копия») — нужен ли он?");
		}

		// Окончания строк по правилам мода: menudef.txt — CRLF
		private static void LineEndings(string root, List<CheckIssue> issues)
		{
			foreach(string rel in new[] { "src/menudef.txt" })
			{
				string p = Path.Combine(root, rel);
				if(!File.Exists(p)) continue;
				byte[] b = File.ReadAllBytes(p);
				int bare = 0, first = 0, line = 1;
				for(int i = 0; i < b.Length; i++)
					if(b[i] == '\n')
					{
						if(i == 0 || b[i - 1] != '\r') { bare++; if(first == 0) first = line; }
						line++;
					}
				if(bare > 0) Add(issues, CheckSeverity.Error, "eol", rel, first, "строк с LF вместо CRLF: " + bare + " (menudef.txt — только CRLF)");
			}
		}

		#endregion

		#region ================== Resources

		// Что определено: ключи LANGUAGE, звуки SNDINFO, лампы и кадры спрайтов — из проекта и из архивов игры
		private sealed class Resources
		{
			public readonly HashSet<string> Keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			public readonly HashSet<string> Sounds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			public readonly HashSet<string> Lumps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);       // имена лампов без расширения
			public readonly HashSet<string> Paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);       // полные пути в архиве
			public readonly Dictionary<string, HashSet<char>> Frames = new Dictionary<string, HashSet<char>>(StringComparer.OrdinalIgnoreCase);

			public void AddSpriteLump(string name)
			{
				name = name.ToUpperInvariant();
				if(name.Length < 6) return;
				AddFrame(name.Substring(0, 4), name[4]);
				if(name.Length >= 8) AddFrame(name.Substring(0, 4), name[6]);
			}

			private void AddFrame(string sprite, char frame)
			{
				HashSet<char> s;
				if(!Frames.TryGetValue(sprite, out s)) Frames[sprite] = s = new HashSet<char>();
				s.Add(frame);
			}

			public void AddText(string path, string text)
			{
				string name = Path.GetFileNameWithoutExtension(path);
				if(name.Equals("LANGUAGE", StringComparison.OrdinalIgnoreCase))
				{
					// CSV узнаётся по заголовку, а не по расширению: language.0 движка — тоже CSV
					string head = text.Substring(0, Math.Min(text.Length, 400)).ToLowerInvariant();
					if(head.StartsWith("default,") || head.Contains(",identifier,")) foreach(string k in CsvKeys(text)) Keys.Add(k);
					else foreach(Match m in LangKey.Matches(text)) Keys.Add(m.Groups[1].Value);
				}
				else if(name.Equals("SNDINFO", StringComparison.OrdinalIgnoreCase)) foreach(string s in SndinfoNames(text)) Sounds.Add(s);
				else if(name.Equals("TEXTURES", StringComparison.OrdinalIgnoreCase))
					foreach(Match m in TextureSprite.Matches(text)) AddSpriteLump(m.Groups[1].Value);
			}

			public void AddProject(string root, List<string> srcfiles)
			{
				foreach(string f in srcfiles)
				{
					string inner = f.Substring(4);      // путь внутри pk3
					Paths.Add(inner);
					Lumps.Add(Path.GetFileNameWithoutExtension(inner));
					if(inner.StartsWith("sprites/", StringComparison.OrdinalIgnoreCase)) AddSpriteLump(Path.GetFileNameWithoutExtension(inner));
					if(IsDefinitionLump(inner)) AddText(inner, ReadText(Path.Combine(root, f)));
				}
			}

			public void AddArchive(string path)
			{
				try
				{
					if(path.EndsWith(".wad", StringComparison.OrdinalIgnoreCase)) AddWad(path);
					else if(File.Exists(path))
						using(ZipArchive z = ZipFile.OpenRead(path))
							foreach(ZipArchiveEntry e in z.Entries)
							{
								if(e.FullName.EndsWith("/")) continue;
								Paths.Add(e.FullName);
								Lumps.Add(Path.GetFileNameWithoutExtension(e.Name));
								if(e.FullName.StartsWith("sprites/", StringComparison.OrdinalIgnoreCase)) AddSpriteLump(Path.GetFileNameWithoutExtension(e.Name));
								if(IsDefinitionLump(e.FullName))
									using(StreamReader r = new StreamReader(e.Open(), Encoding.UTF8)) AddText(e.FullName, r.ReadToEnd());
							}
				}
				catch(Exception) { }    // недоступный или битый архив — его ресурсы просто не учитываются
			}

			// WAD: каталог лампов; спрайты — между S_START и S_END
			private void AddWad(string path)
			{
				using(FileStream fs = File.OpenRead(path))
				using(BinaryReader br = new BinaryReader(fs))
				{
					string magic = Encoding.ASCII.GetString(br.ReadBytes(4));
					if(magic != "IWAD" && magic != "PWAD") return;
					int count = br.ReadInt32(), dir = br.ReadInt32();
					List<KeyValuePair<string, int[]>> lumps = new List<KeyValuePair<string, int[]>>();
					fs.Position = dir;
					for(int i = 0; i < count; i++)
					{
						int pos = br.ReadInt32(), size = br.ReadInt32();
						string name = Encoding.ASCII.GetString(br.ReadBytes(8)).TrimEnd('\0').ToUpperInvariant();
						lumps.Add(new KeyValuePair<string, int[]>(name, new[] { pos, size }));
					}
					bool sprites = false;
					foreach(KeyValuePair<string, int[]> l in lumps)
					{
						if(l.Key == "S_START" || l.Key == "SS_START") { sprites = true; continue; }
						if(l.Key == "S_END" || l.Key == "SS_END") { sprites = false; continue; }
						Lumps.Add(l.Key);
						if(sprites) AddSpriteLump(l.Key);
						if((l.Key == "LANGUAGE" || l.Key == "SNDINFO" || l.Key == "TEXTURES") && l.Value[1] > 0)
						{
							fs.Position = l.Value[0];
							AddText(l.Key, Encoding.UTF8.GetString(br.ReadBytes(l.Value[1])));
						}
					}
				}
			}

			private static bool IsDefinitionLump(string path)
			{
				string n = Path.GetFileNameWithoutExtension(path);
				return n.Equals("LANGUAGE", StringComparison.OrdinalIgnoreCase) || n.Equals("SNDINFO", StringComparison.OrdinalIgnoreCase) ||
				       n.Equals("TEXTURES", StringComparison.OrdinalIgnoreCase);
			}
		}

		private static readonly Regex LangKey = new Regex(@"^\s*([A-Za-z0-9_]+)\s*=", RegexOptions.Multiline);
		private static readonly Regex TextureSprite = new Regex(@"^\s*Sprite\s+""?([A-Za-z0-9_\[\]\\]{6,8})""?", RegexOptions.Multiline | RegexOptions.IgnoreCase);

		private static string ReadText(string path)
		{
			return File.ReadAllText(path, Encoding.UTF8);
		}

		// Столбец identifier CSV строк (номер — по заголовку); поля в кавычках могут содержать запятые и переводы строк
		private static IEnumerable<string> CsvKeys(string text)
		{
			int col = 0, idcol = 1;
			bool quoted = false, header = true;
			StringBuilder field = new StringBuilder();
			for(int i = 0; i <= text.Length; i++)
			{
				char c = i < text.Length ? text[i] : '\n';
				if(quoted)
				{
					if(c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
					else if(c == '"') quoted = false;
					else field.Append(c);
					continue;
				}
				if(c == '"') { quoted = true; continue; }
				if(c == ',' || c == '\n')
				{
					if(header && field.ToString().Trim().Equals("identifier", StringComparison.OrdinalIgnoreCase)) idcol = col;
					if(col == idcol && !header && field.ToString().Trim().Length > 0) yield return field.ToString().Trim();
					field.Clear();
					col++;
					if(c == '\n') { col = 0; header = false; }
					continue;
				}
				if(c != '\r') field.Append(c);
			}
		}

		// Логические имена звуков SNDINFO: «имя лапм», $random имя { … }, $alias имя …, $playersound класс пол имя лапм
		private static IEnumerable<string> SndinfoNames(string text)
		{
			foreach(string raw in text.Split('\n'))
			{
				string line = StripComment(raw).Trim();
				if(line.Length == 0) continue;
				string[] t = Tokens(line);
				if(t.Length == 0) continue;
				string k = t[0].ToLowerInvariant();
				if(k == "$random" || k == "$alias") { if(t.Length > 1) yield return t[1]; }
				else if(k == "$playersound" || k == "$playersounddup" || k == "$playeralias") { if(t.Length > 3) yield return t[3]; }
				else if(!k.StartsWith("$") && !k.StartsWith("{") && !k.StartsWith("}") && t.Length >= 2) yield return t[0];
			}
		}

		private static string StripComment(string line)
		{
			bool q = false;
			for(int i = 0; i < line.Length; i++)
			{
				if(line[i] == '"') q = !q;
				else if(!q && line[i] == '/' && i + 1 < line.Length && line[i + 1] == '/') return line.Substring(0, i);
			}
			return line;
		}

		private static string[] Tokens(string line)
		{
			return Regex.Matches(line, @"""([^""]*)""|(\S+)").Cast<Match>().Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value).ToArray();
		}

		#endregion

		#region ================== References

		// Текстовые файлы, где ищутся ссылки: DECORATE, ZScript, меню, HUD, MAPINFO и прочие определения
		private static bool IsCodeFile(string f)
		{
			string ext = Path.GetExtension(f).ToLowerInvariant(), name = Path.GetFileNameWithoutExtension(f).ToUpperInvariant();
			if(name == "LANGUAGE" || name == "SNDINFO") return false;
			return ext == ".dec" || ext == ".zs" || ext == ".zsc" || ext == ".txt" || (ext == "" && f.IndexOf('/', 4) < 0) ||
			       name == "MENUDEF" || name == "DECORATE" || name == "ZSCRIPT";
		}

		private static bool IsActorFile(string f)
		{
			string ext = Path.GetExtension(f).ToLowerInvariant(), name = Path.GetFileNameWithoutExtension(f).ToUpperInvariant();
			return ext == ".dec" || ext == ".zs" || ext == ".zsc" || name == "DECORATE" || name == "ZSCRIPT";
		}

		private static readonly Regex LangRef = new Regex(@"""\$([A-Za-z_][A-Za-z0-9_]*)""");

		private static void Language(string root, List<string> srcfiles, Resources res, List<CheckIssue> issues)
		{
			HashSet<string> reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach(string f in srcfiles.Where(IsCodeFile))
			{
				string[] lines = ReadText(Path.Combine(root, f)).Split('\n');
				for(int i = 0; i < lines.Length; i++)
					foreach(Match m in LangRef.Matches(StripComment(lines[i])))
					{
						string key = m.Groups[1].Value;
						if(key.EndsWith("_") || key.Length < 2) continue;      // «"$ZT_DOSSIER_" .. имя» — префикс, а не ключ
						if(!res.Keys.Contains(key) && reported.Add(key))
							Add(issues, CheckSeverity.Error, "language", f, i + 1, "ключа " + key + " нет в LANGUAGE.csv (и в строках игры)");
					}
			}
		}

		private static readonly Regex SoundProp = new Regex(@"^\s*(?:[A-Za-z]+\.)?(SeeSound|AttackSound|PainSound|DeathSound|ActiveSound|HowlSound|BounceSound|WallBounceSound|CrushPainSound|RipSound|PickupSound|UseSound|ReadySound|UpSound)\s+""([^""]+)""", RegexOptions.IgnoreCase);
		private static readonly Regex SoundCall = new Regex(@"\b(?:A_PlaySound|A_PlaySoundEx|A_StartSound|A_StartSoundEx|S_StartSound|A_PlayWeaponSound|PlaySound|StartSound)\s*\(\s*""([^""]+)""", RegexOptions.IgnoreCase);

		// Звуки: файлы, на которые ссылается SNDINFO проекта, есть; звуки акторов описаны в SNDINFO (или это лампы)
		private static void Sounds(string root, List<string> srcfiles, Resources res, List<CheckIssue> issues)
		{
			foreach(string f in srcfiles.Where(x => Path.GetFileNameWithoutExtension(x).Equals("SNDINFO", StringComparison.OrdinalIgnoreCase)))
			{
				string[] lines = ReadText(Path.Combine(root, f)).Split('\n');
				for(int i = 0; i < lines.Length; i++)
				{
					string[] t = Tokens(StripComment(lines[i]).Trim());
					if(t.Length < 2 || t[0].StartsWith("$") || t[0].StartsWith("{") || t[0].StartsWith("}")) continue;
					string lump = t[1];
					bool found = lump.Contains("/") ? res.Paths.Contains(lump) : res.Lumps.Contains(lump);
					if(!found) Add(issues, CheckSeverity.Error, "sound", f, i + 1, "звук " + t[0] + ": нет файла " + lump);
				}
			}

			HashSet<string> reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach(string f in srcfiles.Where(IsActorFile))
			{
				string[] lines = ReadText(Path.Combine(root, f)).Split('\n');
				for(int i = 0; i < lines.Length; i++)
				{
					string line = StripComment(lines[i]);
					IEnumerable<string> names = SoundProp.Matches(line).Cast<Match>().Select(m => m.Groups[2].Value)
						.Concat(SoundCall.Matches(line).Cast<Match>().Select(m => m.Groups[1].Value));
					foreach(string n in names)
					{
						if(n.Length == 0 || n.StartsWith("*") || n.Equals("null", StringComparison.OrdinalIgnoreCase) || n.Equals("none", StringComparison.OrdinalIgnoreCase) ||
						   res.Sounds.Contains(n) || res.Lumps.Contains(n) || res.Paths.Contains(n)) continue;
						if(n != n.Trim()) { if(reported.Add(n)) Add(issues, CheckSeverity.Error, "sound", f, i + 1, "звук «" + n + "» — пробел в начале или в конце имени"); continue; }
						if(reported.Add(n)) Add(issues, CheckSeverity.Warning, "sound", f, i + 1, "звук «" + n + "» не описан в SNDINFO");
					}
				}
			}
		}

		// Кадр состояния: [метка:] СПРАЙТ КАДРЫ ДЛИТЕЛЬНОСТЬ …
		// Группа 3 — длительность: состояние в 0 тиков не рисуется, его кадр проверять незачем (NULL A 0, EXPL AAAA 0)
		private static readonly Regex StateLine = new Regex(@"^\s*(?:[A-Za-z0-9_.]+\s*:\s*)*""?([A-Za-z0-9_#\-\[\]\\]{4})""?\s+""?([A-Za-z\[\]\\#^]+)""?\s+(-?\d+|random\s*\(|\()", RegexOptions.IgnoreCase);
		private static readonly Regex StatesStart = new Regex(@"\bstates\b", RegexOptions.IgnoreCase);

		// Спрайты: каждый кадр состояний DECORATE и ZScript есть в sprites/, TEXTURES или архивах игры
		private static void Sprites(string root, List<string> srcfiles, Resources res, List<CheckIssue> issues)
		{
			HashSet<string> reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
			foreach(string f in srcfiles.Where(IsActorFile))
			{
				string[] lines = ReadText(Path.Combine(root, f)).Split('\n');
				bool wait = false, comment = false;
				int depth = 0;
				for(int i = 0; i < lines.Length; i++)
				{
					string line = StripBlockComments(lines[i], ref comment);
					line = StripComment(line);
					if(depth == 0)
					{
						Match s = StatesStart.Match(line);
						if(s.Success) { wait = true; line = line.Substring(s.Index + s.Length); }
						if(!wait) continue;
						int open = line.IndexOf('{');
						if(open < 0) continue;
						wait = false;
						depth = 1;
						line = line.Substring(open + 1);
					}
					Match m = StateLine.Match(line);
					if(m.Success && m.Groups[3].Value != "0")
						Check(f, i + 1, m.Groups[1].Value.ToUpperInvariant(), m.Groups[2].Value.ToUpperInvariant(), res, reported, issues);
					foreach(char c in line)
					{
						if(c == '{') depth++;
						else if(c == '}') { depth--; if(depth == 0) break; }
					}
				}
			}
		}

		private static void Check(string file, int line, string sprite, string frames, Resources res, HashSet<string> reported, List<CheckIssue> issues)
		{
			if(sprite == "TNT1" || sprite.Contains("#") || sprite.Contains("-")) return;
			HashSet<char> have;
			res.Frames.TryGetValue(sprite, out have);
			if(have == null)
			{
				if(reported.Add(sprite)) Add(issues, CheckSeverity.Error, "sprite", file, line, "спрайта " + sprite + " нет (sprites/, TEXTURES, архивы игры)");
				return;
			}
			foreach(char fr in frames)
			{
				if(fr == '#' || fr == '^') continue;
				if(have != null && have.Contains(fr)) continue;
				if(!reported.Add(sprite + fr)) continue;
				Add(issues, CheckSeverity.Error, "sprite", file, line, "у спрайта " + sprite + " нет кадра " + fr + " (есть: " + new string(have.OrderBy(c => c).ToArray()) + ")");
			}
		}

		private static string StripBlockComments(string line, ref bool comment)
		{
			StringBuilder sb = new StringBuilder();
			for(int i = 0; i < line.Length; i++)
			{
				if(comment)
				{
					if(line[i] == '*' && i + 1 < line.Length && line[i + 1] == '/') { comment = false; i++; }
					continue;
				}
				if(line[i] == '/' && i + 1 < line.Length && line[i + 1] == '*') { comment = true; i++; continue; }
				sb.Append(line[i]);
			}
			return sb.ToString();
		}

		#endregion
	}
}
