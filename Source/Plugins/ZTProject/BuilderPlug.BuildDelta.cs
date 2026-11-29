#region ================== Namespaces

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

#endregion

namespace CodeImp.DoomBuilder.ZTProject
{
	// «Получить сборку»: pk3 докачивается по записям архива, а не целиком (слабый интернет у дизайнера: 450 МБ при каждой
	// правке src/). build.py пакует pk3 повторяемо — дата и права у всех записей одни, порядок по имени, каждая запись
	// сжата отдельно, — поэтому неизменившийся файл даёт в новом pk3 те же байты, только по другому смещению.
	// Участки файла — [локальный заголовок записи, следующий заголовок) по возрастанию смещений и хвост (центральный
	// каталог); одинаково на машине (Python) и на ПК (C#). Машина присылает список участков нового pk3 с sha1, ПК находит
	// их в своём старом pk3, недостающие машина складывает в один файл (*.delta), ПК его скачивает и собирает новый pk3.
	// Итог сверяется с sha256 сборки; не сошлось, старого pk3 нет или докачивать больше 70% — скачивание целиком, как раньше.
	public partial class BuilderPlug
	{
		#region ================== Remote scripts

		// Участки pk3 на машине: «ZTMANIFEST <участков> <размер>», затем «ZTR <смещение> <длина> <sha1>» по порядку
		private const string PK3_MANIFEST = @"import hashlib, struct, sys
p = sys.argv[1]
f = open(p, 'rb'); f.seek(0, 2); size = f.tell()
tail = min(size, 65536 + 22); f.seek(size - tail); buf = f.read(tail)
e = buf.rfind(b'PK\x05\x06')
n, cdsize, cdoff = struct.unpack_from('<HII', buf, e + 10)
f.seek(cdoff); cd = f.read(cdsize)
offs, q = [], 0
for _ in range(n):
    fl, xl, cl = struct.unpack_from('<HHH', cd, q + 28)
    offs.append(struct.unpack_from('<I', cd, q + 42)[0])
    q += 46 + fl + xl + cl
offs.sort()
b = ([0] if offs and offs[0] > 0 else []) + offs + [cdoff, size]
out = ['ZTMANIFEST %d %d' % (len(b) - 1, size)]
for a, z in zip(b, b[1:]):
    f.seek(a); out.append('ZTR %d %d %s' % (a, z - a, hashlib.sha1(f.read(z - a)).hexdigest()))
print('\n'.join(out))
";

		// Недостающие участки — одним файлом <pk3>.delta по порядку; NEED подставляет плагин. Участок изменился (pk3 успели
		// пересобрать) — «ZTSTALE», иначе «ZTDELTA <размер>»
		private const string PK3_DELTA = @"import hashlib, os, sys
NEED = [@NEED@]
src = sys.argv[1]; dst = src + '.delta'
with open(src, 'rb') as f, open(dst + '.tmp', 'wb') as o:
    for a, n, h in NEED:
        f.seek(a); b = f.read(n)
        if hashlib.sha1(b).hexdigest() != h:
            print('ZTSTALE'); sys.exit(0)
        o.write(b)
os.replace(dst + '.tmp', dst)
print('ZTDELTA %d' % os.path.getsize(dst))
";

		#endregion

		#region ================== Delta

		private sealed class Pk3Range
		{
			public long Off, Len;
			public string Sha1;
		}

		// Докачать pk3 по записям в part (sha256 — как у сборки). false — не вышло, качать целиком; note — что сделано
		private bool TryDeltaPk3(List<string> ssh, string scp, string host, string remote, string local, string part, string sha,
		                         out string note)
		{
			note = null;
			string deltalocal = local + ".delta.part";
			try
			{
				SetBuildStatus("сверяю " + Path.GetFileName(local) + " с машиной…", false);
				List<Pk3Range> have = Pk3Ranges(local);
				if(have == null) return false;
				// -C: список участков — текст, ssh его сожмёт
				string mf = Exec(ssh[0], ssh.Skip(1).Concat(new[] { "-C", host, "python3 - " + remote }), PK3_MANIFEST, 600000);
				List<Pk3Range> want = new List<Pk3Range>();
				long total = -1;
				foreach(string line in mf.Split('\n').Select(l => l.Trim()))
				{
					string[] w = line.Split(' ');
					if(w[0] == "ZTMANIFEST" && w.Length == 3) total = long.Parse(w[2], CultureInfo.InvariantCulture);
					else if(w[0] == "ZTR" && w.Length == 4)
						want.Add(new Pk3Range { Off = long.Parse(w[1], CultureInfo.InvariantCulture), Len = long.Parse(w[2], CultureInfo.InvariantCulture), Sha1 = w[3] });
				}
				if(total <= 0 || want.Count == 0 || want.Sum(x => x.Len) != total) return false;

				Dictionary<string, Pk3Range> bysha = new Dictionary<string, Pk3Range>();
				foreach(Pk3Range h in have) if(!bysha.ContainsKey(h.Sha1)) bysha[h.Sha1] = h;
				List<Pk3Range> need = want.Where(x => x.Len > 0 && !bysha.ContainsKey(x.Sha1)).ToList();
				long needbytes = need.Sum(x => x.Len);
				if(needbytes > total * 7 / 10) return false;      // почти всё новое — проще целиком

				if(need.Count > 0)
				{
					string list = string.Join(",", need.Select(x => "(" + x.Off.ToString(CultureInfo.InvariantCulture) + "," +
						x.Len.ToString(CultureInfo.InvariantCulture) + ",'" + x.Sha1 + "')"));
					string d = Exec(ssh[0], ssh.Skip(1).Concat(new[] { host, "python3 - " + remote }), PK3_DELTA.Replace("@NEED@", list), 600000);
					if(!d.Contains("ZTDELTA")) return false;          // ZTSTALE: pk3 на машине уже другой
					if(File.Exists(deltalocal)) File.Delete(deltalocal);
					ScpWithProgress(ssh, scp, host, remote + ".delta", deltalocal, Path.GetFileName(local) + ": изменения", needbytes);
					try { Exec(ssh[0], ssh.Skip(1).Concat(new[] { host, "rm -f " + remote + ".delta; true" }), null, 60000); }
					catch(Exception) { }
					if(new FileInfo(deltalocal).Length != needbytes) return false;
				}

				// Новый pk3: участки по порядку — из старого файла или из скачанных изменений; заодно sha256
				SetBuildStatus("собираю " + Path.GetFileName(local) + "…", false);
				if(File.Exists(part)) File.Delete(part);
				byte[] buf = new byte[1 << 20];
				using(SHA256 hash = SHA256.Create())
				{
					using(FileStream old = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
					using(FileStream dl = need.Count > 0 ? new FileStream(deltalocal, FileMode.Open, FileAccess.Read) : null)
					using(FileStream outp = new FileStream(part, FileMode.Create, FileAccess.Write))
					{
						foreach(Pk3Range x in want)
						{
							Pk3Range h;
							Stream src;
							if(bysha.TryGetValue(x.Sha1, out h)) { old.Seek(h.Off, SeekOrigin.Begin); src = old; }
							else src = dl;
							for(long left = x.Len; left > 0;)
							{
								int n = src.Read(buf, 0, (int)Math.Min(buf.Length, left));
								if(n <= 0) throw new EndOfStreamException("участок pk3 оборвался");
								outp.Write(buf, 0, n);
								hash.TransformBlock(buf, 0, n, null, 0);
								left -= n;
							}
						}
					}
					hash.TransformFinalBlock(new byte[0], 0, 0);
					string got = BitConverter.ToString(hash.Hash).Replace("-", "").ToLowerInvariant();
					if(got != sha) { File.Delete(part); return false; }
				}
				note = Path.GetFileName(local) + ": докачано " + Mb(needbytes) + " из " + Mb(total) + " (" + need.Count + " записей)";
				General.WriteLogLine("ZT: " + note);
				return true;
			}
			catch(Exception ex)
			{
				General.WriteLogLine("ZT: докачка " + Path.GetFileName(local) + " не вышла (" + ex.Message.Split('\n')[0] + ") — качаю целиком");
				try { if(File.Exists(part)) File.Delete(part); } catch(IOException) { }
				return false;
			}
			finally
			{
				try { if(File.Exists(deltalocal)) File.Delete(deltalocal); } catch(IOException) { }
			}
		}

		private static string Mb(long bytes)
		{
			return (bytes / 1048576.0).ToString(bytes < 10 * 1048576 ? "0.0" : "0", CultureInfo.InvariantCulture) + " МБ";
		}

		// scp файла с ходом в строке состояния (размер — для «X из Y МБ»); compress — сжатие (-C) для несжатого (WAD)
		private void ScpWithProgress(List<string> ssh, string scp, string host, string remote, string localpart, string label, long size,
		                             bool compress = false)
		{
			SetBuildStatus("качаю " + label + " (" + Mb(size) + ")…", false);
			using(System.Threading.Timer progress = new System.Threading.Timer(_ =>
			{
				try { if(File.Exists(localpart)) SetBuildStatus("качаю " + label + ": " + Mb(new FileInfo(localpart).Length) + " из " + Mb(size) + "…", false); }
				catch(IOException) { }
			}, null, 2000, 2000))
			{
				IEnumerable<string> args = ssh.Skip(1);
				if(compress) args = args.Concat(new[] { "-C" });
				Exec(scp, args.Concat(new[] { "-q", host + ":" + remote, localpart }), null, 3600000);
			}
		}

		// Участки pk3 (zip без ZIP64): [смещение локального заголовка, следующее) по возрастанию, затем центральный каталог
		// до конца; sha1 каждого. null — не zip или ZIP64 (тогда качать целиком). Тот же разбор — PK3_MANIFEST на машине
		private static List<Pk3Range> Pk3Ranges(string path)
		{
			using(FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
			{
				long size = fs.Length;
				int tail = (int)Math.Min(size, 65536 + 22);
				if(tail < 22) return null;
				byte[] buf = new byte[tail];
				fs.Seek(size - tail, SeekOrigin.Begin);
				ReadFull(fs, buf, tail);
				int e = -1;
				for(int i = tail - 22; i >= 0; i--)
					if(buf[i] == 0x50 && buf[i + 1] == 0x4B && buf[i + 2] == 5 && buf[i + 3] == 6) { e = i; break; }
				if(e < 0) return null;
				int n = BitConverter.ToUInt16(buf, e + 10);
				long cdsize = BitConverter.ToUInt32(buf, e + 12), cdoff = BitConverter.ToUInt32(buf, e + 16);
				if(n == 0xFFFF || cdoff == 0xFFFFFFFF || cdoff + cdsize > size) return null;
				byte[] cd = new byte[cdsize];
				fs.Seek(cdoff, SeekOrigin.Begin);
				ReadFull(fs, cd, cd.Length);
				List<long> offs = new List<long>();
				int p = 0;
				for(int k = 0; k < n; k++)
				{
					if(p + 46 > cd.Length || BitConverter.ToUInt32(cd, p) != 0x02014b50) return null;
					int fl = BitConverter.ToUInt16(cd, p + 28), xl = BitConverter.ToUInt16(cd, p + 30), cl = BitConverter.ToUInt16(cd, p + 32);
					offs.Add(BitConverter.ToUInt32(cd, p + 42));
					p += 46 + fl + xl + cl;
				}
				offs.Sort();
				List<long> bounds = new List<long>();
				if(offs.Count > 0 && offs[0] > 0) bounds.Add(0);
				bounds.AddRange(offs);
				bounds.Add(cdoff);
				bounds.Add(size);

				List<Pk3Range> r = new List<Pk3Range>();
				byte[] chunk = new byte[1 << 20];
				using(SHA1 h = SHA1.Create())
				{
					for(int i = 0; i + 1 < bounds.Count; i++)
					{
						long a = bounds[i], len = bounds[i + 1] - a;
						if(len < 0) return null;
						fs.Seek(a, SeekOrigin.Begin);
						h.Initialize();
						for(long left = len; left > 0;)
						{
							int got = fs.Read(chunk, 0, (int)Math.Min(chunk.Length, left));
							if(got <= 0) return null;
							h.TransformBlock(chunk, 0, got, null, 0);
							left -= got;
						}
						h.TransformFinalBlock(new byte[0], 0, 0);
						r.Add(new Pk3Range { Off = a, Len = len, Sha1 = BitConverter.ToString(h.Hash).Replace("-", "").ToLowerInvariant() });
					}
				}
				return r;
			}
		}

		private static void ReadFull(Stream s, byte[] buf, int count)
		{
			for(int got = 0; got < count;)
			{
				int n = s.Read(buf, got, count - got);
				if(n <= 0) throw new EndOfStreamException();
				got += n;
			}
		}

		#endregion
	}
}
