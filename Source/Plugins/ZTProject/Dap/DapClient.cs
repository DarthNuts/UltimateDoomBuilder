#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

#endregion

namespace CodeImp.DoomBuilder.ZTProject.Dap
{
	// Клиент Debug Adapter Protocol к отладчику ZScript в UZDoom (ZT/uzdoom-plan.md §4.1): TCP, кадры «Content-Length»,
	// JSON. Запросы ждут свой ответ (по request_seq), события отдаются обработчику из потока чтения. Соединение закрылось —
	// ждущие запросы получают IOException; Closed и CloseReason — почему.
	internal sealed class DapClient : IDisposable
	{
		#region ================== Variables

		private readonly TcpClient tcp;
		private readonly NetworkStream stream;
		private readonly object sendlock = new object();
		private readonly object resplock = new object();
		private readonly Dictionary<int, Dictionary<string, object>> responses = new Dictionary<int, Dictionary<string, object>>();
		private readonly HashSet<int> abandoned = new HashSet<int>();     // запросы, ответа на которые уже не ждут
		private readonly Thread reader;
		private readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue, RecursionLimit = 1000 };
		private int seq;
		private volatile bool closed;
		private string closereason = "";

		// Событие DAP: { event, body } — в потоке чтения, обработчик не должен ждать ответов (иначе взаимная блокировка)
		public Action<Dictionary<string, object>> OnEvent;
		public Action<string> OnClosed;

		#endregion

		#region ================== Properties

		public bool Closed { get { return closed; } }
		public string CloseReason { get { return closereason; } }

		#endregion

		#region ================== Constructor

		private DapClient(TcpClient tcp)
		{
			this.tcp = tcp;
			tcp.NoDelay = true;
			stream = tcp.GetStream();
			reader = new Thread(ReadLoop) { IsBackground = true, Name = "ZT DAP" };
		}

		// Подключиться к 127.0.0.1:port. null — порт закрыт.
		public static DapClient TryConnect(string host, int port, int timeoutms)
		{
			TcpClient t = new TcpClient();
			try
			{
				IAsyncResult ar = t.BeginConnect(host, port, null, null);
				if(!ar.AsyncWaitHandle.WaitOne(timeoutms) || !t.Connected) { t.Close(); return null; }
				t.EndConnect(ar);
			}
			catch(SocketException) { t.Close(); return null; }
			DapClient c = new DapClient(t);
			return c;
		}

		// Чтение — после того, как вызывающий назначил OnEvent (иначе первые события потерялись бы)
		public void Start() { reader.Start(); }

		public void Dispose()
		{
			Close("закрыто клиентом");
		}

		private void Close(string reason)
		{
			if(closed) return;
			closed = true;
			closereason = reason;
			try { tcp.Close(); } catch(Exception) { }
			lock(resplock) Monitor.PulseAll(resplock);
			Action<string> h = OnClosed;
			if(h != null) try { h(reason); } catch(Exception) { }
		}

		#endregion

		#region ================== Protocol

		// Запрос и ответ. Ответ с success=false — DapException с сообщением движка.
		public Dictionary<string, object> Request(string command, Dictionary<string, object> args, int timeoutms)
		{
			if(closed) throw new IOException("соединение с отладчиком закрыто: " + closereason);
			int my;
			lock(sendlock)
			{
				my = ++seq;
				Dictionary<string, object> msg = new Dictionary<string, object>
				{
					{ "seq", my }, { "type", "request" }, { "command", command }, { "arguments", args ?? new Dictionary<string, object>() }
				};
				byte[] body = Encoding.UTF8.GetBytes(json.Serialize(msg));
				byte[] head = Encoding.ASCII.GetBytes("Content-Length: " + body.Length + "\r\n\r\n");
				try
				{
					stream.Write(head, 0, head.Length);
					stream.Write(body, 0, body.Length);
					stream.Flush();
				}
				catch(Exception ex)
				{
					Close("запись не удалась: " + ex.Message);
					throw new IOException("соединение с отладчиком закрыто: " + closereason);
				}
			}
			DateTime end = DateTime.UtcNow.AddMilliseconds(timeoutms);
			Dictionary<string, object> r;
			lock(resplock)
			{
				while(!responses.TryGetValue(my, out r))
				{
					if(closed) throw new IOException("соединение с отладчиком закрыто: " + closereason);
					int left = (int)(end - DateTime.UtcNow).TotalMilliseconds;
					if(left <= 0) { abandoned.Add(my); throw new TimeoutException("отладчик не ответил на «" + command + "» за " + timeoutms / 1000.0 + " с"); }
					Monitor.Wait(resplock, Math.Min(left, 500));
				}
				responses.Remove(my);
			}
			object ok;
			if(r.TryGetValue("success", out ok) && ok is bool && !(bool)ok)
			{
				object m;
				string text = r.TryGetValue("message", out m) && m != null ? m.ToString() : "ошибка";
				Dictionary<string, object> b = Body(r);
				object err;
				if(b != null && b.TryGetValue("error", out err) && err is Dictionary<string, object>)
				{
					object f;
					if(((Dictionary<string, object>)err).TryGetValue("format", out f) && f != null) text = f.ToString();
				}
				throw new DapException(command + ": " + text);
			}
			return r;
		}

		public static Dictionary<string, object> Body(Dictionary<string, object> m)
		{
			object b;
			return m != null && m.TryGetValue("body", out b) ? b as Dictionary<string, object> : null;
		}

		private void ReadLoop()
		{
			byte[] buf = new byte[65536];
			MemoryStream pending = new MemoryStream();
			try
			{
				while(!closed)
				{
					int n = stream.Read(buf, 0, buf.Length);
					if(n <= 0) { Close("отладчик закрыл соединение"); return; }
					pending.Write(buf, 0, n);
					while(true)
					{
						byte[] data = pending.GetBuffer();
						int len = (int)pending.Length;
						int hdrend = IndexOf(data, len, new byte[] { 13, 10, 13, 10 });
						if(hdrend < 0) break;
						string head = Encoding.ASCII.GetString(data, 0, hdrend);
						int clen = -1;
						foreach(string line in head.Split(new[] { "\r\n" }, StringSplitOptions.RemoveEmptyEntries))
						{
							int c = line.IndexOf(':');
							if(c > 0 && string.Equals(line.Substring(0, c).Trim(), "Content-Length", StringComparison.OrdinalIgnoreCase))
								clen = int.Parse(line.Substring(c + 1).Trim(), CultureInfo.InvariantCulture);
						}
						if(clen < 0) { Close("кадр без Content-Length"); return; }
						int start = hdrend + 4;
						if(len - start < clen) break;
						string text = Encoding.UTF8.GetString(data, start, clen);
						byte[] rest = new byte[len - start - clen];
						Array.Copy(data, start + clen, rest, 0, rest.Length);
						pending = new MemoryStream();
						pending.Write(rest, 0, rest.Length);
						Dispatch(text);
					}
				}
			}
			catch(Exception ex)
			{
				Close(closed ? closereason : "чтение прервано: " + ex.Message);
			}
		}

		private void Dispatch(string text)
		{
			Dictionary<string, object> m;
			try { m = json.Deserialize<Dictionary<string, object>>(text); }
			catch(Exception) { return; }
			if(m == null) return;
			object type;
			m.TryGetValue("type", out type);
			if("response".Equals(type))
			{
				object rs;
				if(!m.TryGetValue("request_seq", out rs)) return;
				lock(resplock)
				{
					int rseq = Convert.ToInt32(rs, CultureInfo.InvariantCulture);
					if(!abandoned.Remove(rseq)) responses[rseq] = m;
					Monitor.PulseAll(resplock);
				}
			}
			else if("event".Equals(type))
			{
				Action<Dictionary<string, object>> h = OnEvent;
				if(h != null) try { h(m); } catch(Exception) { }
			}
		}

		private static int IndexOf(byte[] data, int len, byte[] pat)
		{
			for(int i = 0; i + pat.Length <= len; i++)
			{
				int j = 0;
				while(j < pat.Length && data[i + j] == pat[j]) j++;
				if(j == pat.Length) return i;
			}
			return -1;
		}

		#endregion
	}

	internal sealed class DapException : Exception
	{
		public DapException(string message) : base(message) { }
	}
}
