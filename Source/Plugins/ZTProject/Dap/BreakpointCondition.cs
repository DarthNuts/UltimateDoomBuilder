#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

#endregion

namespace CodeImp.DoomBuilder.ZTProject.Dap
{
	// Условия, счётчики попаданий и журнал точек считает плагин: UZDoom их не поддерживает (нет
	// supportsConditionalBreakpoints — condition/hitCondition/logMessage он молча пропускает), а его evaluate вычисляет
	// только имя или цепочку полей. Условие: операнд [оп операнд], операнды — имя/цепочка полей (через evaluate движка)
	// или литерал (число, true/false, null, "строка"); оп — == != ~== < <= > >=; ! перед операндом; && и || (без скобок,
	// && сильнее).
	internal static class BreakpointCondition
	{
		private static readonly Regex TOKEN = new Regex(
			@"\s*(?:(?<str>""(?:[^""\\]|\\.)*"")|(?<num>-?\d+(?:\.\d+)?(?:e[-+]?\d+)?)|(?<op>~==|==|!=|<=|>=|&&|\|\||<|>|!)|(?<path>[A-Za-z_]\w*(?:\.[A-Za-z_]\w*)*))",
			RegexOptions.IgnoreCase);

		// true/false — значение условия; исключение — не разобрать или не вычислить
		public static bool Eval(string cond, Func<string, string> value)
		{
			List<string> toks = Tokens(cond);
			int pos = 0;
			bool r = Or(toks, ref pos, value);
			if(pos != toks.Count) throw new FormatException("лишнее в условии: «" + toks[pos] + "»");
			return r;
		}

		private static List<string> Tokens(string s)
		{
			List<string> list = new List<string>();
			int i = 0;
			while(i < s.Length)
			{
				if(char.IsWhiteSpace(s[i])) { i++; continue; }
				Match m = TOKEN.Match(s, i);
				if(!m.Success || m.Index != i) throw new FormatException("не разобрать условие с «" + s.Substring(i) + "» (можно: имя.поле, числа, true/false/null, \"строки\", == != ~== < <= > >=, !, &&, ||)");
				list.Add(m.Value.Trim());
				i += m.Length;
			}
			if(list.Count == 0) throw new FormatException("пустое условие");
			return list;
		}

		private static bool Or(List<string> t, ref int pos, Func<string, string> value)
		{
			bool r = And(t, ref pos, value);
			while(pos < t.Count && t[pos] == "||") { pos++; bool b = And(t, ref pos, value); r = r || b; }
			return r;
		}

		private static bool And(List<string> t, ref int pos, Func<string, string> value)
		{
			bool r = Cmp(t, ref pos, value);
			while(pos < t.Count && t[pos] == "&&") { pos++; bool b = Cmp(t, ref pos, value); r = r && b; }
			return r;
		}

		private static bool Cmp(List<string> t, ref int pos, Func<string, string> value)
		{
			bool not = false;
			while(pos < t.Count && t[pos] == "!") { not = !not; pos++; }
			object a = Operand(t, ref pos, value);
			bool r;
			if(pos < t.Count && IsCmp(t[pos]))
			{
				string op = t[pos++];
				object b = Operand(t, ref pos, value);
				r = Compare(a, op, b);
			}
			else r = Truthy(a);
			return not ? !r : r;
		}

		private static bool IsCmp(string s) { return s == "==" || s == "!=" || s == "~==" || s == "<" || s == "<=" || s == ">" || s == ">="; }

		// Значение операнда: double, bool, string, null или Pointer (ненулевой объект)
		private sealed class Pointer { public string Text; }

		private static object Operand(List<string> t, ref int pos, Func<string, string> value)
		{
			if(pos >= t.Count) throw new FormatException("условие оборвано");
			string s = t[pos++];
			if(s.StartsWith("\"")) return Regex.Unescape(s.Substring(1, s.Length - 2));
			double d;
			if(char.IsDigit(s[0]) || s[0] == '-')
			{
				if(double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
				throw new FormatException("не число: " + s);
			}
			if(string.Equals(s, "true", StringComparison.OrdinalIgnoreCase)) return true;
			if(string.Equals(s, "false", StringComparison.OrdinalIgnoreCase)) return false;
			if(string.Equals(s, "null", StringComparison.OrdinalIgnoreCase)) return null;
			if(IsCmp(s) || s == "&&" || s == "||" || s == "!") throw new FormatException("ожидалось значение, а не «" + s + "»");
			return FromEngine(value(s));
		}

		// Ответ evaluate движка -> значение: "\"MAP01\"" — строка, "0.500000" — число, "Class<X> <NULL>" — null
		public static object FromEngine(string r)
		{
			if(r == null) return null;
			string s = r.Trim();
			if(s.Length >= 2 && s[0] == '"' && s[s.Length - 1] == '"') return s.Substring(1, s.Length - 2);
			if(s == "true") return true;
			if(s == "false") return false;
			double d;
			if(double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out d)) return d;
			if(s.EndsWith("<NULL>") || s == "null" || s == "nullptr" || s.EndsWith("(0000000000000000)")) return null;
			return new Pointer { Text = s };
		}

		private static bool Truthy(object v)
		{
			if(v == null) return false;
			if(v is bool) return (bool)v;
			if(v is double) return (double)v != 0;
			if(v is string) return ((string)v).Length > 0;
			return true;
		}

		private static bool Compare(object a, string op, object b)
		{
			if(op == "~==") return string.Equals(Convert.ToString(a, CultureInfo.InvariantCulture), Convert.ToString(b, CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase);
			if(a is bool && b is double) a = (bool)a ? 1.0 : 0.0;
			if(b is bool && a is double) b = (bool)b ? 1.0 : 0.0;
			if(a is double && b is double)
			{
				double x = (double)a, y = (double)b;
				switch(op)
				{
					case "==": return x == y;
					case "!=": return x != y;
					case "<": return x < y;
					case "<=": return x <= y;
					case ">": return x > y;
					case ">=": return x >= y;
				}
			}
			bool eq;
			if(a == null || b == null) eq = a == null && b == null;
			else if(a is Pointer && b is Pointer) eq = ((Pointer)a).Text == ((Pointer)b).Text;
			else eq = Equals(a, b);
			if(op == "==") return eq;
			if(op == "!=") return !eq;
			if(a is string && b is string)
			{
				int c = string.CompareOrdinal((string)a, (string)b);
				switch(op) { case "<": return c < 0; case "<=": return c <= 0; case ">": return c > 0; case ">=": return c >= 0; }
			}
			throw new FormatException("нельзя сравнить " + Show(a) + " " + op + " " + Show(b));
		}

		private static string Show(object v)
		{
			if(v == null) return "null";
			if(v is Pointer) return ((Pointer)v).Text;
			return Convert.ToString(v, CultureInfo.InvariantCulture);
		}

		// Счётчик попаданий: «N» или «>=N» — с N-го попадания, «>N», «==N», «%N» — каждое N-е
		public static bool HitOk(string cond, int hits)
		{
			Match m = Regex.Match(cond ?? "", @"^\s*(>=|>|==|=|%)?\s*(\d+)\s*$");
			if(!m.Success) throw new FormatException("hit_condition — N, >=N, >N, ==N или %N");
			int n = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
			switch(m.Groups[1].Value)
			{
				case ">": return hits > n;
				case "==": case "=": return hits == n;
				case "%": return n > 0 && hits % n == 0;
				default: return hits >= n;
			}
		}

		// Журнал точки: «{выражение}» — значение из evaluate движка
		public static string Interpolate(string message, Func<string, string> value)
		{
			return Regex.Replace(message, @"\{([^{}]+)\}", m =>
			{
				try { return value(m.Groups[1].Value.Trim()) ?? "null"; }
				catch(Exception ex) { return "<" + ex.Message + ">"; }
			});
		}
	}
}
