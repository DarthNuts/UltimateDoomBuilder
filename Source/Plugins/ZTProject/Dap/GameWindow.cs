#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading;

#endregion

namespace CodeImp.DoomBuilder.ZTProject.Dap
{
	// Окно игры на этом ПК (ZT/uzdoom-plan.md §4.2, решение 8): снимок — всегда; клавиши и консоль — только в окно UZDoom,
	// выведенное вперёд, и только по опции «Клавиши в игре на этом ПК» (её проверяет плагин до вызова).
	internal static class GameWindow
	{
		#region ================== Win32

		[DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
		[DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr h);
		[DllImport("user32.dll")] private static extern bool BringWindowToTop(IntPtr h);
		[DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr h, int cmd);
		[DllImport("user32.dll")] private static extern bool IsIconic(IntPtr h);
		[DllImport("user32.dll")] private static extern bool IsWindow(IntPtr h);
		[DllImport("user32.dll")] private static extern bool IsHungAppWindow(IntPtr h);
		[DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
		[DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
		[DllImport("user32.dll")] private static extern bool AttachThreadInput(uint a, uint b, bool attach);
		[DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr h, out RECT r);
		[DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr h, ref POINT p);
		[DllImport("user32.dll")] private static extern bool PrintWindow(IntPtr h, IntPtr hdc, uint flags);
		[DllImport("user32.dll")] private static extern uint SendInput(uint n, INPUT[] inputs, int size);
		[DllImport("user32.dll")] private static extern uint MapVirtualKey(uint code, uint type);
		[DllImport("user32.dll")] private static extern short VkKeyScan(char c);
		[DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc f, IntPtr l);
		[DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);
		[DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr h, uint cmd);
		[DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr h, out RECT r);
		[DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);

		private delegate bool EnumProc(IntPtr h, IntPtr l);

		[StructLayout(LayoutKind.Sequential)] private struct RECT { public int Left, Top, Right, Bottom; }
		[StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }

		[StructLayout(LayoutKind.Sequential)]
		private struct INPUT { public uint type; public INPUTUNION u; }

		[StructLayout(LayoutKind.Explicit)]
		private struct INPUTUNION { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }

		[StructLayout(LayoutKind.Sequential)]
		private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public IntPtr extra; }

		[StructLayout(LayoutKind.Sequential)]
		private struct KEYBDINPUT { public ushort vk, scan; public uint flags, time; public IntPtr extra; }

		private const uint INPUT_KEYBOARD = 1;
		private const uint KEYEVENTF_EXTENDEDKEY = 1, KEYEVENTF_KEYUP = 2, KEYEVENTF_UNICODE = 4, KEYEVENTF_SCANCODE = 8;
		private const uint PW_CLIENTONLY = 1, PW_RENDERFULLCONTENT = 2;

		#endregion

		#region ================== Finding

		// Окно игры: запущенной нами, иначе — единственного процесса uzdoom с окном
		public static IntPtr Find(Process game, out string why)
		{
			why = null;
			if(game != null)
			{
				try
				{
					if(game.HasExited) { why = "игра закрыта"; return IntPtr.Zero; }
					IntPtr h = MainOf(game.Id);
					if(h != IntPtr.Zero) return h;
				}
				catch(InvalidOperationException) { }
				why = "у игры ещё нет окна";
				return IntPtr.Zero;
			}
			List<IntPtr> ws = new List<IntPtr>();
			foreach(Process p in Process.GetProcessesByName("uzdoom"))
				using(p) { IntPtr h = MainOf(p.Id); if(h != IntPtr.Zero) ws.Add(h); }
			if(ws.Count == 0) { why = "UZDoom с окном не запущен"; return IntPtr.Zero; }
			if(ws.Count > 1) { why = "запущено несколько UZDoom — неясно, в какой"; return IntPtr.Zero; }
			return ws[0];
		}

		// Главное окно процесса: видимое, без владельца, с наибольшей клиентской частью. Process.MainWindowHandle
		// у UZDoom бывает служебным окном Direct3D 1x1 (temp_d3d_window).
		private static IntPtr MainOf(int pid)
		{
			IntPtr best = IntPtr.Zero;
			long area = 0;
			EnumWindows((h, l) =>
			{
				uint wp;
				GetWindowThreadProcessId(h, out wp);
				if(wp != (uint)pid || !IsWindowVisible(h) || GetWindow(h, 4) != IntPtr.Zero) return true;     // GW_OWNER
				RECT r;
				if(!GetClientRect(h, out r)) return true;
				long a = (long)(r.Right - r.Left) * (r.Bottom - r.Top);
				if(a > area || (best == IntPtr.Zero && IsIconic(h))) { area = a; best = h; }
				return true;
			}, IntPtr.Zero);
			return best;
		}

		public static bool IsForeground(IntPtr h) { return h != IntPtr.Zero && GetForegroundWindow() == h; }

		public static bool BringToFront(IntPtr h)
		{
			if(!IsWindow(h)) return false;
			if(IsIconic(h)) ShowWindow(h, 9);     // SW_RESTORE
			if(GetForegroundWindow() == h) return true;
			uint pid;
			uint fg = GetWindowThreadProcessId(GetForegroundWindow(), out pid), me = GetCurrentThreadId();
			bool attached = fg != 0 && fg != me && AttachThreadInput(me, fg, true);
			try
			{
				BringWindowToTop(h);
				SetForegroundWindow(h);
			}
			finally
			{
				if(attached) AttachThreadInput(me, fg, false);
			}
			for(int i = 0; i < 10 && GetForegroundWindow() != h; i++) Thread.Sleep(50);
			return GetForegroundWindow() == h;
		}

		#endregion

		#region ================== Capture

		// Снимок клиентской части окна (PNG). Сначала PrintWindow — снимает и перекрытое окно (OpenGL; кадр Vulkan он не
		// видит — отдаёт заставку загрузки или чёрный кадр). Пустой кадр — копия экрана, но только если окно игры ничем не
		// перекрыто: чужие окна пользователя не снимаем никогда. how — как снято или почему кадр, возможно, не тот.
		public static byte[] Capture(IntPtr h, out string how)
		{
			if(IsIconic(h)) throw new InvalidOperationException("окно игры свёрнуто — снимка нет");
			RECT r;
			if(!GetClientRect(h, out r)) throw new InvalidOperationException("окно игры не найдено");
			int w = Math.Max(1, r.Right - r.Left), hh = Math.Max(1, r.Bottom - r.Top);
			Bitmap printed = null;
			if(!IsHungAppWindow(h))
			{
				PrintJob job = new PrintJob();
				Thread th = new Thread(() =>
				{
					Bitmap b = null;
					try { b = Print(h, w, hh); }
					catch(Exception) { }
					lock(job)
					{
						if(job.Abandoned) { if(b != null) b.Dispose(); }
						else job.Result = b;
					}
				}) { IsBackground = true };
				th.Start();
				bool done = th.Join(3000);
				lock(job)
				{
					if(done) printed = job.Result;
					else job.Abandoned = true;
				}
			}
			try
			{
				if(printed != null && !IsBlank(printed)) { how = "PrintWindow"; return Png(printed); }
				POINT p = new POINT();
				ClientToScreen(h, ref p);
				if(Unobscured(h, p.X, p.Y, w, hh))
				{
					using(Bitmap bmp = new Bitmap(w, hh, PixelFormat.Format32bppArgb))
					{
						using(Graphics g = Graphics.FromImage(bmp)) g.CopyFromScreen(p.X, p.Y, 0, 0, new Size(w, hh));
						how = "с экрана (окно игры впереди и не перекрыто)";
						return Png(bmp);
					}
				}
				if(printed == null) throw new InvalidOperationException("окно игры не отвечает и перекрыто другими окнами — снимок не сделан (экран пользователя не снимаем); выведите окно игры вперёд");
				how = "PrintWindow: кадр пустой — игра ещё не нарисовала кадр (загрузка карты, стоит на точке), кадр и правда чёрный или Vulkan (его PrintWindow не снимает — dbg_start с backend opengl); окно игры перекрыто, с экрана не снимаем";
				return Png(printed);
			}
			finally
			{
				if(printed != null) printed.Dispose();
			}
		}

		private sealed class PrintJob { public Bitmap Result; public bool Abandoned; }

		// Окно не перекрыто: выше него по z-порядку нет видимых окон, задевающих его клиентскую часть
		private static bool Unobscured(IntPtr h, int x, int y, int w, int hh)
		{
			for(IntPtr o = GetWindow(h, 3); o != IntPtr.Zero; o = GetWindow(o, 3))      // GW_HWNDPREV
			{
				if(!IsWindowVisible(o) || IsIconic(o)) continue;
				int cloaked;
				if(DwmGetWindowAttribute(o, 14, out cloaked, 4) == 0 && cloaked != 0) continue;     // DWMWA_CLOAKED
				RECT wr;
				if(!GetWindowRect(o, out wr) || wr.Right <= wr.Left || wr.Bottom <= wr.Top) continue;
				if(wr.Left < x + w && wr.Right > x && wr.Top < y + hh && wr.Bottom > y) return false;
			}
			return true;
		}

		// Кадр пустой: все пробы одного цвета (чёрный кадр Vulkan, заливка)
		private static bool IsBlank(Bitmap b)
		{
			Color first = b.GetPixel(0, 0);
			for(int i = 1; i <= 15; i++)
				for(int j = 1; j <= 15; j++)
				{
					Color c = b.GetPixel(b.Width * i / 16, b.Height * j / 16);
					if(Math.Abs(c.R - first.R) + Math.Abs(c.G - first.G) + Math.Abs(c.B - first.B) > 24) return false;
				}
			return true;
		}

		private static Bitmap Print(IntPtr h, int w, int hh)
		{
			Bitmap bmp = new Bitmap(w, hh, PixelFormat.Format32bppArgb);
			bool ok;
			using(Graphics g = Graphics.FromImage(bmp))
			{
				IntPtr hdc = g.GetHdc();
				try { ok = PrintWindow(h, hdc, PW_CLIENTONLY | PW_RENDERFULLCONTENT); }
				finally { g.ReleaseHdc(hdc); }
			}
			if(ok) return bmp;
			bmp.Dispose();
			return null;
		}

		private static byte[] Png(Bitmap bmp)
		{
			using(MemoryStream ms = new MemoryStream())
			{
				bmp.Save(ms, ImageFormat.Png);
				return ms.ToArray();
			}
		}

		#endregion

		#region ================== Keys

		private struct Key { public ushort Vk; public int HoldMs; }

		private static readonly Dictionary<string, ushort> NAMES = new Dictionary<string, ushort>(StringComparer.OrdinalIgnoreCase)
		{
			{ "UP", 0x26 }, { "DOWN", 0x28 }, { "LEFT", 0x25 }, { "RIGHT", 0x27 }, { "ENTER", 0x0D }, { "RETURN", 0x0D },
			{ "ESC", 0x1B }, { "ESCAPE", 0x1B }, { "TAB", 0x09 }, { "BACKSPACE", 0x08 }, { "BS", 0x08 }, { "SPACE", 0x20 },
			{ "HOME", 0x24 }, { "END", 0x23 }, { "PGUP", 0x21 }, { "PGDN", 0x22 }, { "DEL", 0x2E }, { "INS", 0x2D },
			{ "SHIFT", 0x10 }, { "CTRL", 0x11 }, { "ALT", 0x12 }, { "GRAVE", 0xC0 }, { "TILDE", 0xC0 }, { "CONSOLE", 0xC0 },
			{ "PAUSE", 0x13 }, { "MINUS", 0xBD }, { "PLUS", 0xBB }, { "EQUALS", 0xBB }
		};

		private static readonly HashSet<ushort> EXTENDED = new HashSet<ushort> { 0x21, 0x22, 0x23, 0x24, 0x25, 0x26, 0x27, 0x28, 0x2D, 0x2E };

		// «{DOWN}{ENTER}», «{W 800}» — держать W 800 мс, «{F1}», простые символы — клавишами (как в игре). Буквы — по
		// положению клавиши (сканкоды), раскладка не мешает.
		private static List<Key> Parse(string spec)
		{
			List<Key> keys = new List<Key>();
			foreach(Match m in Regex.Matches(spec ?? "", @"\{([^}\s]+)(?:\s+(\d+))?\}|(.)", RegexOptions.Singleline))
			{
				if(m.Groups[1].Success)
				{
					string name = m.Groups[1].Value;
					int hold = m.Groups[2].Success ? int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture) : 0;
					ushort vk;
					if(NAMES.TryGetValue(name, out vk)) { }
					else if(Regex.IsMatch(name, @"^F([1-9]|1[0-2])$", RegexOptions.IgnoreCase)) vk = (ushort)(0x70 + int.Parse(name.Substring(1), CultureInfo.InvariantCulture) - 1);
					else if(name.Length == 1) vk = VkOf(name[0]);
					else throw new ArgumentException("неизвестная клавиша {" + name + "}");
					keys.Add(new Key { Vk = vk, HoldMs = Math.Min(hold, 10000) });
				}
				else keys.Add(new Key { Vk = VkOf(m.Groups[3].Value[0]) });
			}
			return keys;
		}

		private static ushort VkOf(char c)
		{
			char u = char.ToUpperInvariant(c);
			if((u >= 'A' && u <= 'Z') || (u >= '0' && u <= '9')) return u;
			if(c == ' ') return 0x20;
			short s = VkKeyScan(c);
			if(s == -1) throw new ArgumentException("символ «" + c + "» — не клавиша; текст в консоль — dbg_game_console");
			return (ushort)(s & 0xFF);
		}

		private static INPUT KeyInput(ushort vk, bool up)
		{
			uint scan = MapVirtualKey(vk, 0);
			uint flags = KEYEVENTF_SCANCODE | (up ? KEYEVENTF_KEYUP : 0) | (EXTENDED.Contains(vk) ? KEYEVENTF_EXTENDEDKEY : 0);
			return new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { vk = vk, scan = (ushort)scan, flags = flags } } };
		}

		private static INPUT CharInput(char c, bool up)
		{
			return new INPUT { type = INPUT_KEYBOARD, u = new INPUTUNION { ki = new KEYBDINPUT { scan = c, flags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0) } } };
		}

		private static void Send(params INPUT[] inputs)
		{
			SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
		}

		// Нажать клавиши в окне h; перед каждой — проверка, что окно игры всё ещё впереди (пользователь переключился —
		// остановиться). Итог — сколько нажато.
		private static readonly object InputLock = new object();

		public static string Press(IntPtr h, string spec, int gapms)
		{
			lock(InputLock) return PressLocked(h, spec, gapms);
		}

		public static string Console(IntPtr h, string command, bool close)
		{
			lock(InputLock) return ConsoleLocked(h, command, close);
		}

		private static string PressLocked(IntPtr h, string spec, int gapms)
		{
			List<Key> keys = Parse(spec);
			if(keys.Count == 0) throw new ArgumentException("нет клавиш");
			if(!BringToFront(h)) throw new InvalidOperationException("окно игры не вышло вперёд — клавиши не отправлены");
			Thread.Sleep(150);
			int n = 0;
			foreach(Key k in keys)
			{
				if(!IsForeground(h)) return "отправлено " + n + " из " + keys.Count + ": окно игры перестало быть активным — остановлено";
				Send(KeyInput(k.Vk, false));
				Thread.Sleep(Math.Max(30, k.HoldMs));
				Send(KeyInput(k.Vk, true));
				Thread.Sleep(Math.Max(20, gapms));
				n++;
			}
			return "нажато клавиш: " + n;
		}

		// Команда в консоль игры: открыть консоль (клавиша ~), набрать текст (символами Unicode — раскладка не мешает),
		// Enter, закрыть консоль
		private static string ConsoleLocked(IntPtr h, string command, bool close)
		{
			if(string.IsNullOrEmpty(command)) throw new ArgumentException("пустая команда");
			if(!BringToFront(h)) throw new InvalidOperationException("окно игры не вышло вперёд — команда не отправлена");
			Thread.Sleep(150);
			Send(KeyInput(0xC0, false)); Thread.Sleep(40); Send(KeyInput(0xC0, true));
			Thread.Sleep(350);
			foreach(char c in command)
			{
				if(!IsForeground(h)) return "окно игры перестало быть активным — команда набрана не до конца, Enter не нажат";
				Send(CharInput(c, false), CharInput(c, true));
				Thread.Sleep(15);
			}
			Thread.Sleep(50);
			if(!IsForeground(h)) return "окно игры перестало быть активным — Enter не нажат";
			Send(KeyInput(0x0D, false)); Thread.Sleep(40); Send(KeyInput(0x0D, true));
			if(close)
			{
				Thread.Sleep(300);
				if(IsForeground(h)) { Send(KeyInput(0xC0, false)); Thread.Sleep(40); Send(KeyInput(0xC0, true)); }
			}
			return "команда отправлена в консоль";
		}

		#endregion
	}
}
