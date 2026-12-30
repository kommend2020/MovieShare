using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Forms;

namespace MovieShare
{
    static class Program
    {
        [STAThread]
        static void Main(string[] args)
        {
            if (args.Length >= 5 && args[0] == "--dumpmoov")
            {
                try
                {
                    long mo;
                    byte[] m = Mp4.BuildFilteredMoov(args[1], int.Parse(args[2]), int.Parse(args[3]), out mo);
                    File.WriteAllText(args[4], "OK offset=" + mo + " size=" + m.Length);
                    File.WriteAllBytes(args[4] + ".moov", m);
                }
                catch (Exception ex) { File.WriteAllText(args[4], "ERR " + ex.Message); }
                return;
            }
            if (args.Length >= 5 && args[0] == "--filter")
            {
                try
                {
                    Mp4.CreateFilteredCopy(args[1], args[2], int.Parse(args[3]), int.Parse(args[4]), null);
                    File.WriteAllText(args[2] + ".log", "OK");
                }
                catch (Exception ex)
                {
                    File.WriteAllText(args[2] + ".log", "ERR " + ex.Message);
                }
                return;
            }
            if (args.Length >= 4 && args[0] == "--convert")
            {
                try
                {
                    ProbeInfo pi = Ffmpeg.Probe(args[1]);
                    StringBuilder dbg = new StringBuilder();
                    dbg.AppendLine("probe ffmpeg=" + Ffmpeg.FfmpegExe + " streams=" + pi.Streams.Count + " dur=" + pi.Duration);
                    foreach (ProbeTrack st in pi.Streams) dbg.AppendLine("  #" + st.Index + " type=" + st.Type + " codec=" + st.Codec + " pix=" + st.PixFmt + " ch=" + st.Channels + " lang=" + st.Lang + " title=" + st.Title + " pic=" + st.AttachedPic + " def=" + st.Default + " px=" + st.Width + "x" + st.Height);
                    ProbeTrack burn = null;
                    if (args.Length >= 5)
                    {
                        int bi = int.Parse(args[4]);
                        foreach (ProbeTrack st in pi.Streams) if (st.Type == "subtitle" && st.Index == bi) burn = st;
                    }
                    File.WriteAllText(args[3], dbg.ToString(), Encoding.UTF8);
                    string note;
                    DateTime t0 = DateTime.Now;
                    Ffmpeg.ConvertToMp4(args[1], args[2], pi, burn, delegate(int pct) { }, CancellationToken.None, out note);
                    File.AppendAllText(args[3], "OK note=" + note + " elapsed=" + (DateTime.Now - t0).TotalSeconds.ToString("0.0"), Encoding.UTF8);
                }
                catch (Exception ex) { File.AppendAllText(args[3], "ERR " + ex, Encoding.UTF8); }
                return;
            }
            if (args.Length >= 3 && args[0] == "--estimate")
            {
                try
                {
                    ProbeInfo pi = Ffmpeg.Probe(args[1]);
                    ProbeTrack v = null;
                    foreach (ProbeTrack st in pi.Streams) if (st.Type == "video" && !st.AttachedPic) { v = st; break; }
                    long sz = new FileInfo(args[1]).Length;
                    double m1 = Ffmpeg.EstimateMinutes(pi, v, true, sz);
                    double m2 = Ffmpeg.EstimateMinutes(pi, v, false, sz);
                    File.WriteAllText(args[2], "dur=" + pi.Duration + " speed=" + Ffmpeg.LoadSpeedFactor() + " reencode=" + Ffmpeg.FormatMinutes(m1) + " (" + m1.ToString("0.0") + "m) copy=" + Ffmpeg.FormatMinutes(m2) + " (" + m2.ToString("0.0") + "m)", Encoding.UTF8);
                }
                catch (Exception ex) { File.WriteAllText(args[2], "ERR " + ex.Message, Encoding.UTF8); }
                return;
            }
            if (args.Length >= 2 && args[0] == "--makeicon")
            {
                AppIconRenderer.SaveIco(args[1]);
                return;
            }
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);
            string openPath = null; int openA = -1, openS = -1; bool autoStart = false; bool autoConfirm = false;
            if (args.Length >= 2 && args[0] == "--open")
            {
                openPath = args[1];
                if (args.Length >= 4) { openA = int.Parse(args[2]); openS = int.Parse(args[3]); }
            }
            for (int i = 0; i < args.Length; i++)
            {
                if (args[i] == "--start") autoStart = true;
                else if (args[i] == "--yes") autoConfirm = true;
            }
            Application.Run(new MainForm(openPath, openA, openS, autoStart, autoConfirm));
        }
    }

    class TrackInfo
    {
        public string Handler;
        public string Lang;
        public string Name;
        public string Codec;
        public string Note = "";
    }

    static class Mp4
    {
        public static long U32(byte[] b, long o)
        {
            return ((long)b[o] << 24) | ((long)b[o + 1] << 16) | ((long)b[o + 2] << 8) | b[o + 3];
        }
        public static long U64(byte[] b, long o)
        {
            return (U32(b, o) << 32) | U32(b, o + 4);
        }
        public static int U16(byte[] b, long o)
        {
            return (b[o] << 8) | b[o + 1];
        }

        public static bool IsBox(byte[] b, long off, long limit, out long size, out string type, out long dataStart)
        {
            size = 0; type = ""; dataStart = 0;
            if (off + 8 > limit) return false;
            long sz = U32(b, off);
            string t = Encoding.ASCII.GetString(b, (int)off + 4, 4);
            long hdr = 8;
            if (sz == 1)
            {
                if (off + 16 > limit) return false;
                sz = U64(b, off + 8);
                hdr = 16;
            }
            else if (sz == 0)
            {
                sz = limit - off;
            }
            if (sz < hdr || off + sz > limit) return false;
            size = sz; type = t; dataStart = off + hdr;
            return true;
        }

        public static bool FindNested(byte[] b, long start, long end, string[] path, out long dataStart, out long dataEnd)
        {
            long s = start, e = end;
            dataStart = 0; dataEnd = 0;
            for (int p = 0; p < path.Length; p++)
            {
                bool found = false;
                long off = s;
                while (off < e)
                {
                    long sz; string t; long ds;
                    if (!IsBox(b, off, e, out sz, out t, out ds)) { return false; }
                    if (t == path[p])
                    {
                        s = ds; e = off + sz; found = true; break;
                    }
                    off += sz;
                }
                if (!found) return false;
            }
            dataStart = s; dataEnd = e;
            return true;
        }

        public static List<TrackInfo> ParseTracks(string path)
        {
            List<TrackInfo> list = new List<TrackInfo>();
            long moovOff, moovSize;
            byte[] b = ReadMoov(path, out moovOff, out moovSize);
            if (b == null) return list;
            long end = b.Length;
            long off = 8;
            while (off < end)
            {
                long sz; string t; long ds;
                if (!IsBox(b, off, end, out sz, out t, out ds)) break;
                if (t == "trak")
                {
                    TrackInfo ti = new TrackInfo();
                    ti.Handler = "?"; ti.Lang = "?"; ti.Name = ""; ti.Codec = "";
                    long hs, he;
                    string hdlrName = "";
                    if (FindNested(b, ds, off + sz, new string[] { "mdia", "hdlr" }, out hs, out he))
                    {
                        giEh(b, hs, out ti.Handler);
                        hdlrName = HdlrName(b, hs, he);
                    }
                    long ms, me;
                    if (FindNested(b, ds, off + sz, new string[] { "mdia", "mdhd" }, out ms, out me))
                    {
                        int ver = b[ms];
                        long lo = ms + (ver == 0 ? 20 : 32);
                        int raw = U16(b, lo);
                        ti.Lang = "" + (char)(((raw >> 10) & 31) + 0x60) + (char)(((raw >> 5) & 31) + 0x60) + (char)((raw & 31) + 0x60);
                    }
                    long ns, ne;
                    if (FindNested(b, ds, off + sz, new string[] { "udta", "name" }, out ns, out ne))
                    {
                        int nlen = (int)(ne - ns);
                        int z = Array.IndexOf(b, (byte)0, (int)ns, nlen);
                        if (z >= 0) nlen = z - (int)ns;
                        ti.Name = Encoding.UTF8.GetString(b, (int)ns, nlen);
                    }
                    if (string.IsNullOrEmpty(ti.Name)) ti.Name = hdlrName;
                    long cs, ce;
                    if (FindNested(b, ds, off + sz, new string[] { "mdia", "minf", "stbl", "stsd" }, out cs, out ce))
                    {
                        if (cs + 16 <= ce) ti.Codec = Encoding.ASCII.GetString(b, (int)cs + 12, 4);
                    }
                    list.Add(ti);
                }
                off += sz;
            }
            return list;
        }

        static void giEh(byte[] b, long hdlrData, out string handler)
        {
            handler = Encoding.ASCII.GetString(b, (int)hdlrData + 8, 4);
        }

        static string HdlrName(byte[] b, long hs, long he)
        {
            if (hs + 24 > he) return "";
            int start = (int)hs + 24;
            int len = (int)he - start;
            if (len <= 0) return "";
            int z = Array.IndexOf(b, (byte)0, start, len);
            if (z >= 0) len = z - start;
            if (len > 200) len = 200;
            string n = Encoding.UTF8.GetString(b, start, len).Trim();
            if (n == "SoundHandler" || n == "VideoHandler" || n == "SubtitleHandler" || n == "Core Media Audio" || n == "Core Media Video" || n == "Core Media Text") return "";
            return n;
        }

        public static bool ReadAt(FileStream fs, long off, byte[] buf, int count)
        {
            fs.Seek(off, SeekOrigin.Begin);
            int got = 0;
            while (got < count)
            {
                int n = fs.Read(buf, got, count - got);
                if (n <= 0) return false;
                got += n;
            }
            return true;
        }

        // 流式扫描顶层 box 定位 moov，支持 moov 位于文件末尾的大文件
        public static bool LocateMoov(string path, out long moovOff, out long moovSize)
        {
            moovOff = 0; moovSize = 0;
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                long len = fs.Length;
                long off = 0;
                byte[] h = new byte[16];
                while (off + 8 <= len)
                {
                    if (!ReadAt(fs, off, h, 8)) return false;
                    long sz = U32(h, 0);
                    string t = Encoding.ASCII.GetString(h, 4, 4);
                    long hdr = 8;
                    if (sz == 1)
                    {
                        if (!ReadAt(fs, off + 8, h, 8)) return false;
                        sz = U64(h, 0);
                        hdr = 16;
                    }
                    else if (sz == 0) sz = len - off;
                    if (sz < hdr || off + sz > len) return false;
                    if (t == "moov") { moovOff = off; moovSize = sz; return true; }
                    off += sz;
                }
            }
            return false;
        }

        public static byte[] ReadMoov(string path, out long moovOff, out long moovSize)
        {
            if (!LocateMoov(path, out moovOff, out moovSize)) return null;
            if (moovSize <= 0 || moovSize > 512L * 1024 * 1024) return null;
            byte[] b = new byte[moovSize];
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            {
                if (!ReadAt(fs, moovOff, b, b.Length)) return null;
            }
            return b;
        }

        // 在内存中生成过滤后的 moov（长度与原始 moov 完全一致，mdat 偏移不变，无需复制文件）
        public static byte[] BuildFilteredMoov(string src, int keepAudio, int keepSub, out long moovOffset)
        {
            long moovSize;
            byte[] moovBuf = ReadMoov(src, out moovOffset, out moovSize);
            if (moovBuf == null) throw new Exception("找不到 moov 信息（可能不是标准 MP4）");
            return FilterMoov(moovBuf, keepAudio, keepSub);
        }

        static byte[] FilterMoov(byte[] moovBuf, int keepAudio, int keepSub)
        {
            long moovSize = moovBuf.Length;
            MemoryStream nm = new MemoryStream();
            nm.Write(new byte[] { 0, 0, 0, 0 }, 0, 4);
            nm.Write(Encoding.ASCII.GetBytes("moov"), 0, 4);
            int audioCount = 0, textCount = 0;
            long end = moovSize;
            long off = 8;
            while (off < end)
            {
                long sz; string t; long ds;
                if (!IsBox(moovBuf, off, end, out sz, out t, out ds)) break;
                bool keep = true;
                if (t == "trak")
                {
                    string handler = "?";
                    long hs, he;
                    if (FindNested(moovBuf, ds, off + sz, new string[] { "mdia", "hdlr" }, out hs, out he)) giEh(moovBuf, hs, out handler);
                    if (handler == "soun")
                    {
                        if (keepAudio >= 0) keep = (audioCount == keepAudio);
                        audioCount++;
                    }
                    else if (handler == "text" || handler == "sbtl")
                    {
                        if (keepSub >= 0) keep = (textCount == keepSub);
                        textCount++;
                    }
                }
                if (keep) nm.Write(moovBuf, (int)off, (int)sz);
                off += sz;
            }
            long pad = moovSize - nm.Length;
            if (pad >= 8)
            {
                byte[] ph = new byte[] { (byte)(pad >> 24), (byte)(pad >> 16), (byte)(pad >> 8), (byte)pad };
                nm.Write(ph, 0, 4);
                nm.Write(Encoding.ASCII.GetBytes("free"), 0, 4);
                byte[] zeros = new byte[1024];
                long left = pad - 8;
                while (left > 0) { int n = (int)Math.Min(left, zeros.Length); nm.Write(zeros, 0, n); left -= n; }
            }
            byte[] res = nm.ToArray();
            res[0] = (byte)(moovSize >> 24); res[1] = (byte)(moovSize >> 16);
            res[2] = (byte)(moovSize >> 8); res[3] = (byte)moovSize;
            return res;
        }

        // 生成只保留指定音轨/字幕轨的副本（moov 重写 + free 补齐长度，mdat 偏移不变）
        public static void CreateFilteredCopy(string src, string dst, int keepAudio, int keepSub, Action<int> progress)
        {
            lastPct = -1;
            long moovOff, moovSize;
            byte[] moovBuf = ReadMoov(src, out moovOff, out moovSize);
            if (moovBuf == null) throw new Exception("找不到 moov");
            byte[] newMoov = FilterMoov(moovBuf, keepAudio, keepSub);

            long total = new FileInfo(src).Length;
            long done = 0;
            byte[] buf = new byte[1024 * 1024];
            using (FileStream fi = new FileStream(src, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
            using (FileStream fo = new FileStream(dst, FileMode.Create, FileAccess.Write, FileShare.Read))
            {
                CopyRange(fi, fo, 0, moovOff, buf, ref done, total, progress);
                fo.Write(newMoov, 0, newMoov.Length);
                done += newMoov.Length;
                Report(done, total, progress);
                CopyRange(fi, fo, moovOff + moovSize, total, buf, ref done, total, progress);
            }
        }

        static void CopyRange(FileStream fi, FileStream fo, long from, long to, byte[] buf, ref long done, long total, Action<int> progress)
        {
            fi.Seek(from, SeekOrigin.Begin);
            long left = to - from;
            while (left > 0)
            {
                int want = (int)Math.Min(buf.Length, left);
                int n = fi.Read(buf, 0, want);
                if (n <= 0) break;
                fo.Write(buf, 0, n);
                left -= n; done += n;
                Report(done, total, progress);
            }
        }

        static int lastPct = -1;
        static void Report(long done, long total, Action<int> progress)
        {
            if (progress == null || total <= 0) return;
            int pct = (int)(done * 100 / total);
            if (pct != lastPct) { lastPct = pct; progress(pct); }
        }
    }

    class MiniHttpServer
    {
        TcpListener listener;
        Thread acceptThread;
        readonly object sync = new object();
        string currentFile;
        byte[] moovOverride;
        long moovOffset, moovSize;
        public int Port;
        public volatile bool Running;

        public void SetSource(string path, byte[] moov, long offset, long size)
        {
            lock (sync)
            {
                currentFile = path;
                moovOverride = moov;
                moovOffset = offset;
                moovSize = size;
            }
        }

        public void Start()
        {
            if (Running) return;
            try { listener = new TcpListener(IPAddress.Any, 8765); listener.Start(); Port = 8765; }
            catch
            {
                listener = new TcpListener(IPAddress.Any, 0);
                listener.Start();
                Port = ((IPEndPoint)listener.LocalEndpoint).Port;
            }
            Running = true;
            acceptThread = new Thread(AcceptLoop);
            acceptThread.IsBackground = true;
            acceptThread.Start();
        }

        public void Stop()
        {
            Running = false;
            try { if (listener != null) listener.Stop(); } catch { }
            try { if (acceptThread != null) acceptThread.Join(400); } catch { }
            listener = null;
            acceptThread = null;
            lock (sync) { currentFile = null; moovOverride = null; moovOffset = 0; moovSize = 0; }
            Port = 0;
        }

        void AcceptLoop()
        {
            while (Running)
            {
                try
                {
                    TcpClient c = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, c);
                }
                catch { if (!Running) break; }
            }
        }

        static bool Allowed(IPAddress ip)
        {
            if (IPAddress.IsLoopback(ip)) return true;
            string s = ip.ToString();
            return s.StartsWith("26.");
        }

        void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                client.ReceiveTimeout = 15000;
                client.SendTimeout = 15000;
                NetworkStream ns = client.GetStream();
                byte[] buf = new byte[16384];
                int len = 0;
                while (len < buf.Length)
                {
                    int n = ns.Read(buf, len, buf.Length - len);
                    if (n <= 0) break;
                    len += n;
                    string sofar = Encoding.ASCII.GetString(buf, 0, len);
                    if (sofar.Contains("\r\n\r\n")) break;
                }
                if (len == 0) return;
                string req = Encoding.ASCII.GetString(buf, 0, len);
                string first = req.Split('\n')[0].Trim();
                string[] parts = first.Split(' ');
                if (parts.Length < 2) { SendText(ns, 400, "Bad Request", "text/plain"); return; }
                string method = parts[0];
                string target = parts[1];
                string remote = ((IPEndPoint)client.Client.RemoteEndPoint).Address.ToString();

                if (method == "OPTIONS")
                {
                    string h = "HTTP/1.1 204 No Content\r\nAccess-Control-Allow-Origin: *\r\nAccess-Control-Allow-Methods: GET, HEAD, OPTIONS\r\nAccess-Control-Allow-Headers: Range\r\nConnection: close\r\n\r\n";
                    byte[] hb = Encoding.ASCII.GetBytes(h);
                    ns.Write(hb, 0, hb.Length);
                    return;
                }
                if (!Allowed(((IPEndPoint)client.Client.RemoteEndPoint).Address))
                {
                    SendText(ns, 403, "Forbidden", "text/plain");
                    return;
                }
                string file;
                byte[] ov;
                long moff, msize;
                lock (sync)
                {
                    file = currentFile; ov = moovOverride; moff = moovOffset; msize = moovSize;
                }
                if (string.IsNullOrEmpty(file) || !File.Exists(file))
                {
                    if (target == "/" || target == "/index.html")
                    {
                        SendText(ns, 200, "MovieShare is running. Select a movie in the app.", "text/plain");
                    }
                    else SendText(ns, 404, "No movie selected", "text/plain");
                    return;
                }
                string reqPath = target;
                int q = reqPath.IndexOf('?');
                if (q >= 0) reqPath = reqPath.Substring(0, q);
                reqPath = Uri.UnescapeDataString(reqPath.TrimStart('/'));
                string fname = Path.GetFileName(file);
                if (!string.Equals(reqPath, fname, StringComparison.OrdinalIgnoreCase))
                {
                    SendText(ns, 404, "Not Found", "text/plain");
                    return;
                }
                using (FileStream fs = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                {
                    long total = fs.Length;
                    long start = 0, end = total - 1;
                    bool partial = false;
                    string range = GetHeader(req, "Range");
                    if (!string.IsNullOrEmpty(range) && range.StartsWith("bytes="))
                    {
                        string r = range.Substring(6).Trim();
                        int comma = r.IndexOf(',');
                        if (comma >= 0) r = r.Substring(0, comma).Trim();
                        string[] ab = r.Split('-');
                        if (ab.Length == 2)
                        {
                            if (ab[0].Length == 0 && ab[1].Length > 0)
                            {
                                long suffix;
                                if (long.TryParse(ab[1], out suffix))
                                {
                                    start = Math.Max(0, total - suffix);
                                    end = total - 1;
                                    partial = true;
                                }
                            }
                            else
                            {
                                long s0;
                                if (long.TryParse(ab[0], out s0))
                                {
                                    start = s0;
                                    long e0;
                                    if (ab[1].Length > 0 && long.TryParse(ab[1], out e0)) end = e0;
                                    partial = true;
                                }
                            }
                        }
                    }
                    if (partial && (start < 0 || start >= total || start > end))
                    {
                        byte[] h = Encoding.ASCII.GetBytes("HTTP/1.1 416 Range Not Satisfiable\r\nContent-Range: bytes */" + total + "\r\nContent-Length: 0\r\nConnection: close\r\n\r\n");
                        ns.Write(h, 0, h.Length);
                        return;
                    }
                    if (end >= total) end = total - 1;
                    long clen = end - start + 1;
                    string ctype = "video/mp4";
                    StringBuilder sb = new StringBuilder();
                    sb.Append(partial ? "HTTP/1.1 206 Partial Content\r\n" : "HTTP/1.1 200 OK\r\n");
                    sb.Append("Content-Type: " + ctype + "\r\n");
                    sb.Append("Accept-Ranges: bytes\r\n");
                    if (partial) sb.Append("Content-Range: bytes " + start + "-" + end + "/" + total + "\r\n");
                    sb.Append("Content-Length: " + clen + "\r\n");
                    sb.Append("Access-Control-Allow-Origin: *\r\n");
                    sb.Append("Connection: close\r\n\r\n");
                    byte[] headBytes = Encoding.ASCII.GetBytes(sb.ToString());
                    ns.Write(headBytes, 0, headBytes.Length);
                    if (method == "HEAD") return;
                    fs.Seek(start, SeekOrigin.Begin);
                    byte[] sbuf = new byte[256 * 1024];
                    long pos = start, remain = clen;
                    while (remain > 0)
                    {
                        if (ov != null && pos >= moff && pos < moff + msize)
                        {
                            int take = (int)Math.Min(moff + msize - pos, remain);
                            ns.Write(ov, (int)(pos - moff), take);
                            pos += take; remain -= take;
                            if (remain > 0) fs.Seek(pos, SeekOrigin.Begin);
                            continue;
                        }
                        long boundary = pos + remain;
                        if (ov != null && pos < moff) boundary = Math.Min(boundary, moff);
                        int want = (int)Math.Min(sbuf.Length, boundary - pos);
                        int n = fs.Read(sbuf, 0, want);
                        if (n <= 0) break;
                        ns.Write(sbuf, 0, n);
                        pos += n; remain -= n;
                    }
                }
            }
            catch { }
            finally
            {
                try { client.Close(); } catch { }
            }
        }

        static string GetHeader(string req, string name)
        {
            string[] lines = req.Split('\n');
            for (int i = 1; i < lines.Length; i++)
            {
                string ln = lines[i].Trim();
                int c = ln.IndexOf(':');
                if (c > 0 && ln.Substring(0, c).Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                {
                    return ln.Substring(c + 1).Trim();
                }
            }
            return "";
        }

        static void SendText(NetworkStream ns, int code, string msg, string ctype)
        {
            byte[] body = Encoding.UTF8.GetBytes(msg);
            string h = "HTTP/1.1 " + code + " " + (code == 200 ? "OK" : code == 403 ? "Forbidden" : code == 404 ? "Not Found" : "Error") +
                "\r\nContent-Type: " + ctype + "; charset=utf-8\r\nContent-Length: " + body.Length + "\r\nConnection: close\r\n\r\n";
            byte[] hb = Encoding.ASCII.GetBytes(h);
            ns.Write(hb, 0, hb.Length);
            ns.Write(body, 0, body.Length);
        }
    }

    class RoundPanel : Panel
    {
        public int Radius = 16;
        public Color FillColor = Color.FromArgb(22, 27, 38);
        public Color BorderColor = Color.FromArgb(35, 42, 58);
        public RoundPanel()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            if (Parent != null) { using (SolidBrush pb = new SolidBrush(Parent.BackColor)) g.FillRectangle(pb, ClientRectangle); }
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1);
            using (GraphicsPath path = RoundRect(r, Radius))
            using (SolidBrush b = new SolidBrush(FillColor))
            using (Pen p = new Pen(BorderColor, 1))
            {
                g.FillPath(b, path);
                g.DrawPath(p, path);
            }
        }
        public static GraphicsPath RoundRect(Rectangle r, int radius)
        {
            int d = radius * 2;
            GraphicsPath p = new GraphicsPath();
            p.AddArc(r.X, r.Y, d, d, 180, 90);
            p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
            p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
            p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
            p.CloseFigure();
            return p;
        }
    }

    class GradientButton : Control
    {
        public Color C1 = Color.FromArgb(124, 92, 255);
        public Color C2 = Color.FromArgb(34, 211, 238);
        public int Radius = 12;
        bool hover, down;
        float flash;
        System.Windows.Forms.Timer flashTimer;
        public GradientButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            ForeColor = Color.White;
            flashTimer = new System.Windows.Forms.Timer();
            flashTimer.Interval = 16;
            flashTimer.Tick += delegate
            {
                flash -= 0.09f;
                if (flash <= 0f) { flash = 0f; flashTimer.Stop(); }
                Invalidate();
            };
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && Enabled) { down = true; flash = 0.75f; flashTimer.Start(); Invalidate(); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { if (!Enabled) { hover = false; down = false; } Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Color.FromArgb(14, 17, 24));
            int oy = (down && Enabled) ? 1 : 0;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1 - oy);
            // 悬停外发光
            if (hover && Enabled)
            {
                using (GraphicsPath gp = RoundPanel.RoundRect(new Rectangle(1, 1, Width - 3, Height - 3), Radius + 1))
                using (Pen glow = new Pen(Color.FromArgb(70, C2.R, C2.G, C2.B), 3f)) g.DrawPath(glow, gp);
            }
            using (GraphicsPath path = RoundPanel.RoundRect(r, Radius))
            {
                Color a = C1, b = C2;
                if (!Enabled) { a = Color.FromArgb(40, 46, 60); b = Color.FromArgb(40, 46, 60); }
                else if (down) { a = Darken(C1, 0.22f); b = Darken(C2, 0.22f); }
                else if (hover) { a = Lighten(C1, 0.16f); b = Lighten(C2, 0.16f); }
                using (LinearGradientBrush lb = new LinearGradientBrush(new Rectangle(r.X, r.Y, Math.Max(2, r.Width), Math.Max(2, r.Height)), a, b, 35f))
                    g.FillPath(lb, path);
                if (Enabled)
                {
                    // 顶部高光
                    using (GraphicsPath hp = RoundPanel.RoundRect(new Rectangle(r.X + 2, r.Y + 2, r.Width - 4, Math.Max(4, r.Height / 2)), Math.Max(2, Radius - 3)))
                    using (LinearGradientBrush hb = new LinearGradientBrush(hp.GetBounds(), Color.FromArgb(down ? 12 : 46, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                        g.FillPath(hb, hp);
                }
                if (!Enabled)
                {
                    using (GraphicsPath dp = RoundPanel.RoundRect(new Rectangle(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2), Math.Max(2, Radius - 1)))
                    using (Pen p = new Pen(Color.FromArgb(52, 60, 76), 1)) g.DrawPath(p, dp);
                }
                if (flash > 0f && Enabled)
                {
                    using (GraphicsPath fp = RoundPanel.RoundRect(new Rectangle(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2), Math.Max(2, Radius - 1)))
                    using (SolidBrush fb = new SolidBrush(Color.FromArgb((int)(110 * flash), 255, 255, 255))) g.FillPath(fb, fp);
                }
            }
            Rectangle tr = new Rectangle(0, oy + (down ? 1 : 0), Width, Height - oy);
            TextRenderer.DrawText(g, Text, Font, tr, Enabled ? Color.White : Color.FromArgb(104, 112, 128), TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
        static Color Lighten(Color c, float f) { return Color.FromArgb(c.A, Math.Min(255, (int)(c.R + (255 - c.R) * f)), Math.Min(255, (int)(c.G + (255 - c.G) * f)), Math.Min(255, (int)(c.B + (255 - c.B) * f))); }
        static Color Darken(Color c, float f) { return Color.FromArgb(c.A, (int)(c.R * (1 - f)), (int)(c.G * (1 - f)), (int)(c.B * (1 - f))); }
    }

    class GhostButton : Control
    {
        public int Radius = 10;
        public bool Danger;
        bool hover, down;
        float flash;
        System.Windows.Forms.Timer flashTimer;
        public GhostButton()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Cursor = Cursors.Hand;
            Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Regular);
            ForeColor = Color.FromArgb(200, 208, 222);
            flashTimer = new System.Windows.Forms.Timer();
            flashTimer.Interval = 16;
            flashTimer.Tick += delegate
            {
                flash -= 0.09f;
                if (flash <= 0f) { flash = 0f; flashTimer.Stop(); }
                Invalidate();
            };
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left && Enabled) { down = true; flash = 0.6f; flashTimer.Start(); Invalidate(); }
            base.OnMouseDown(e);
        }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnEnabledChanged(EventArgs e) { if (!Enabled) { hover = false; down = false; } Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Color.FromArgb(14, 17, 24));
            int oy = (down && Enabled) ? 1 : 0;
            Rectangle r = new Rectangle(0, 0, Width - 1, Height - 1 - oy);
            using (GraphicsPath path = RoundPanel.RoundRect(r, Radius))
            {
                Color fill = Color.FromArgb(23, 28, 40);
                if (!Enabled) fill = Color.FromArgb(20, 24, 34);
                else if (down) fill = Danger ? Color.FromArgb(110, 38, 48) : Color.FromArgb(58, 72, 104);
                else if (hover) fill = Danger ? Color.FromArgb(70, 32, 40) : Color.FromArgb(36, 44, 64);
                using (SolidBrush b = new SolidBrush(fill)) g.FillPath(b, path);
                Color border = !Enabled ? Color.FromArgb(35, 42, 58) : (hover ? (Danger ? Color.FromArgb(248, 113, 113) : Color.FromArgb(110, 130, 190)) : (Danger ? Color.FromArgb(120, 60, 70) : Color.FromArgb(55, 65, 88)));
                using (Pen p = new Pen(border, 1)) g.DrawPath(p, path);
                if (flash > 0f && Enabled)
                {
                    using (GraphicsPath fp = RoundPanel.RoundRect(new Rectangle(r.X + 1, r.Y + 1, r.Width - 2, r.Height - 2), Math.Max(2, Radius - 1)))
                    using (SolidBrush fb = new SolidBrush(Danger ? Color.FromArgb((int)(70 * flash), 255, 150, 150) : Color.FromArgb((int)(70 * flash), 160, 200, 255))) g.FillPath(fb, fp);
                }
            }
            Rectangle tr = new Rectangle(0, oy + (down ? 1 : 0), Width, Height - oy);
            Color tc = !Enabled ? Color.FromArgb(100, 108, 124) : (hover ? (Danger ? Color.FromArgb(255, 190, 190) : Color.White) : ForeColor);
            TextRenderer.DrawText(g, Text, Font, tr, tc, TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    class ToggleSwitch : Control
    {
        bool isOn;
        bool hover, down;
        float anim;
        System.Windows.Forms.Timer timer;
        public event EventHandler CheckedChanged;
        public bool Checked
        {
            get { return isOn; }
            set
            {
                if (isOn == value) return;
                isOn = value;
                timer.Start();
                Invalidate();
                if (CheckedChanged != null) CheckedChanged(this, EventArgs.Empty);
            }
        }
        public ToggleSwitch()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Size = new Size(50, 26);
            Cursor = Cursors.Hand;
            BackColor = Color.FromArgb(14, 17, 24);
            timer = new System.Windows.Forms.Timer();
            timer.Interval = 15;
            timer.Tick += delegate
            {
                float target = isOn ? 1f : 0f;
                if (Math.Abs(anim - target) < 0.05f) { anim = target; timer.Stop(); }
                else anim += (target - anim) * 0.32f;
                Invalidate();
            };
        }
        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); base.OnMouseEnter(e); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; down = false; Invalidate(); base.OnMouseLeave(e); }
        protected override void OnMouseDown(MouseEventArgs e) { if (e.Button == MouseButtons.Left && Enabled) { down = true; Invalidate(); } base.OnMouseDown(e); }
        protected override void OnMouseUp(MouseEventArgs e) { down = false; Invalidate(); base.OnMouseUp(e); }
        protected override void OnClick(EventArgs e)
        {
            if (Enabled) Checked = !Checked;
            base.OnClick(e);
        }
        protected override void OnEnabledChanged(EventArgs e) { if (!Enabled) { hover = false; down = false; } Invalidate(); base.OnEnabledChanged(e); }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : BackColor);
            float t = Math.Max(0f, Math.Min(1f, anim));
            float trackH = Height - 2;
            RectangleF track = new RectangleF(0.5f, 1f, Width - 1.5f, trackH);
            int rad = (int)(trackH / 2);
            using (GraphicsPath path = RoundPanel.RoundRect(Rectangle.Round(track), rad))
            {
                Color off1 = Color.FromArgb(38, 46, 64), off2 = Color.FromArgb(38, 46, 64);
                Color on1 = Color.FromArgb(124, 92, 255), on2 = Color.FromArgb(34, 211, 238);
                Color c1 = Lerp(off1, on1, t), c2 = Lerp(off2, on2, t);
                if (!Enabled) { c1 = Color.FromArgb(26, 31, 44); c2 = Color.FromArgb(26, 31, 44); }
                using (LinearGradientBrush b = new LinearGradientBrush(new RectangleF(0, 0, Width, Height), c1, c2, 0f))
                    g.FillPath(b, path);
                Color border = !Enabled ? Color.FromArgb(40, 48, 64) : (hover ? Color.FromArgb(140, 160, 220) : Lerp(Color.FromArgb(66, 78, 104), Color.FromArgb(150, 190, 255), t));
                using (Pen p = new Pen(border, 1)) g.DrawPath(p, path);
            }
            float knobD = trackH - 6;
            float kx = 4 + t * (Width - knobD - 8);
            float ky = (Height - knobD) / 2f;
            using (SolidBrush sh = new SolidBrush(Color.FromArgb(70, 0, 0, 0)))
                g.FillEllipse(sh, kx, ky + 1.2f, knobD, knobD);
            using (SolidBrush kb = new SolidBrush(Enabled ? Color.White : Color.FromArgb(96, 104, 120)))
                g.FillEllipse(kb, kx, ky, knobD, knobD);
            if (Enabled && t > 0.5f)
            {
                using (SolidBrush dot = new SolidBrush(Color.FromArgb(124, 92, 255)))
                    g.FillEllipse(dot, kx + knobD * 0.32f, ky + knobD * 0.32f, knobD * 0.36f, knobD * 0.36f);
            }
        }
        static Color Lerp(Color a, Color b, float t)
        {
            return Color.FromArgb(
                (int)(a.A + (b.A - a.A) * t), (int)(a.R + (b.R - a.R) * t),
                (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
        }
    }

    static class AppIconRenderer
    {
        public static void Draw(Graphics g, RectangleF r)
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            float d = r.Width;
            RectangleF body = new RectangleF(r.X, r.Y, d, r.Height);
            using (GraphicsPath p = RoundPanel.RoundRect(Rectangle.Round(body), (int)Math.Max(3, d * 0.24f)))
            {
                using (LinearGradientBrush b = new LinearGradientBrush(body, Color.FromArgb(124, 92, 255), Color.FromArgb(34, 211, 238), 42f))
                    g.FillPath(b, p);
                // 底部压暗增加层次
                RectangleF low = new RectangleF(r.X, r.Y + d * 0.5f, d, d * 0.5f);
                using (GraphicsPath lp = new GraphicsPath())
                {
                    lp.AddArc(r.X, r.Y, d * 0.24f * 2, d * 0.24f * 2, 180, 90);
                    lp.AddArc(r.X + d * 0.76f, r.Y, d * 0.24f * 2, d * 0.24f * 2, 270, 90);
                    lp.AddArc(r.X + d * 0.76f, r.Y + d * 0.76f, d * 0.24f * 2, d * 0.24f * 2, 0, 90);
                    lp.AddArc(r.X, r.Y + d * 0.76f, d * 0.24f * 2, d * 0.24f * 2, 90, 90);
                    lp.CloseFigure();
                    using (LinearGradientBrush lb = new LinearGradientBrush(body, Color.FromArgb(0, 0, 0, 0), Color.FromArgb(55, 0, 0, 0), 90f))
                    using (Region old = g.Clip) { g.SetClip(p); g.FillRectangle(lb, r); g.Clip = old; }
                }
                // 左上高光
                RectangleF hl = new RectangleF(r.X + d * 0.08f, r.Y + d * 0.06f, d * 0.84f, d * 0.38f);
                using (GraphicsPath hp = RoundPanel.RoundRect(Rectangle.Round(hl), (int)Math.Max(2, d * 0.16f)))
                using (LinearGradientBrush hb = new LinearGradientBrush(hl, Color.FromArgb(60, 255, 255, 255), Color.FromArgb(0, 255, 255, 255), 90f))
                    g.FillPath(hb, hp);
                g.SetClip(p);
                // 播放三角
                PointF[] sh = new PointF[] {
                    new PointF(r.X + d * 0.385f, r.Y + d * 0.285f),
                    new PointF(r.X + d * 0.385f, r.Y + d * 0.745f),
                    new PointF(r.X + d * 0.755f, r.Y + d * 0.515f)
                };
                using (SolidBrush sb = new SolidBrush(Color.FromArgb(60, 0, 0, 0))) g.FillPolygon(sb, sh);
                PointF[] tri = new PointF[] {
                    new PointF(r.X + d * 0.375f, r.Y + d * 0.27f),
                    new PointF(r.X + d * 0.375f, r.Y + d * 0.73f),
                    new PointF(r.X + d * 0.745f, r.Y + d * 0.50f)
                };
                using (SolidBrush wb = new SolidBrush(Color.White)) g.FillPolygon(wb, tri);
                g.ResetClip();
                using (Pen ring = new Pen(Color.FromArgb(55, 255, 255, 255), Math.Max(1f, d * 0.018f))) g.DrawPath(ring, p);
            }
        }

        public static void SaveIco(string path)
        {
            int[] sizes = { 16, 24, 32, 48, 64, 128, 256 };
            List<byte[]> pngs = new List<byte[]>();
            foreach (int s in sizes)
            {
                using (Bitmap bmp = new Bitmap(s, s, System.Drawing.Imaging.PixelFormat.Format32bppArgb))
                {
                    using (Graphics g = Graphics.FromImage(bmp))
                    {
                        g.Clear(Color.Transparent);
                        Draw(g, new RectangleF(0, 0, s, s));
                    }
                    using (MemoryStream ms = new MemoryStream())
                    {
                        bmp.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
                        pngs.Add(ms.ToArray());
                    }
                }
            }
            using (FileStream fs = new FileStream(path, FileMode.Create))
            using (BinaryWriter w = new BinaryWriter(fs))
            {
                w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
                int offset = 6 + 16 * sizes.Length;
                for (int i = 0; i < sizes.Length; i++)
                {
                    byte dim = (byte)(sizes[i] >= 256 ? 0 : sizes[i]);
                    w.Write(dim); w.Write(dim); w.Write((byte)0); w.Write((byte)0);
                    w.Write((short)1); w.Write((short)32);
                    w.Write(pngs[i].Length); w.Write(offset);
                    offset += pngs[i].Length;
                }
                foreach (byte[] png in pngs) w.Write(png);
            }
        }
    }

    class ProgressBarEx : Control
    {
        int val;
        public int Value { get { return val; } set { val = Math.Max(0, Math.Min(100, value)); Invalidate(); } }
        public ProgressBarEx()
        {
            SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
            Height = 6;
            Visible = false;
        }
        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.Clear(Parent != null ? Parent.BackColor : Color.FromArgb(22, 27, 38));
            using (GraphicsPath bg = RoundPanel.RoundRect(new Rectangle(0, 0, Width - 1, Height - 1), Height / 2))
            using (SolidBrush b = new SolidBrush(Color.FromArgb(35, 42, 58))) g.FillPath(b, bg);
            int w = (int)((Width - 1) * val / 100.0);
            if (w > 2)
            {
                using (GraphicsPath fg = RoundPanel.RoundRect(new Rectangle(0, 0, Math.Max(w, Height), Height - 1), Height / 2))
                using (LinearGradientBrush lb = new LinearGradientBrush(new Rectangle(0, 0, Math.Max(w, 10), Height), Color.FromArgb(124, 92, 255), Color.FromArgb(34, 211, 238), 0f)) g.FillPath(lb, fg);
            }
        }
    }

    class ProbeTrack
    {
        public int Index;
        public string Type;
        public string Codec;
        public string Profile;
        public string PixFmt;
        public int Channels;
        public string ChannelLayout;
        public string Lang;
        public string Title;
        public bool Default;
        public bool Forced;
        public bool AttachedPic;
        public int Width;
        public int Height;
        public bool IsGraphicSub
        {
            get
            {
                string c = (Codec ?? "").ToLowerInvariant();
                return c == "hdmv_pgs_subtitle" || c == "dvd_subtitle" || c == "dvb_subtitle" || c == "xsub" || c == "dvb_teletext";
            }
        }
    }

    class ProbeInfo
    {
        public double Duration;
        public string FormatName;
        public List<ProbeTrack> Streams = new List<ProbeTrack>();
    }

    static class Ffmpeg
    {
        static string ffmpegPath;
        static string ffprobePath;
        static bool looked;

        public static string FfmpegExe { get { EnsureLooked(); return ffmpegPath; } }
        public static string FfprobeExe { get { EnsureLooked(); return ffprobePath; } }

        static void EnsureLooked()
        {
            if (looked) return;
            looked = true;
            ffmpegPath = FindBin("ffmpeg.exe");
            ffprobePath = FindBin("ffprobe.exe");
        }

        static string FindBin(string name)
        {
            List<string> cands = new List<string>();
            try
            {
                string baseDir = Path.GetDirectoryName(Application.ExecutablePath);
                cands.Add(Path.Combine(baseDir, "ffmpeg", "bin", name));
                cands.Add(Path.Combine(baseDir, "ffmpeg", name));
                cands.Add(Path.Combine(baseDir, name));
                cands.Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Filee", "engines", "ffmpeg", "bin", name));
            }
            catch { }
            foreach (string c in cands) if (File.Exists(c)) return c;
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string dir in pathEnv.Split(';'))
            {
                if (dir.Trim().Length == 0) continue;
                try { string p = Path.Combine(dir.Trim(), name); if (File.Exists(p)) return p; } catch { }
            }
            return null;
        }

        static string Q(string s) { return "\"" + s.Replace("\"", "\\\"") + "\""; }

        static string GetS(Dictionary<string, object> d, string k)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null) return Convert.ToString(v, CultureInfo.InvariantCulture);
            return null;
        }

        static int GetI(Dictionary<string, object> d, string k)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                int r;
                if (int.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), out r)) return r;
            }
            return 0;
        }

        static double GetD(Dictionary<string, object> d, string k)
        {
            object v;
            if (d != null && d.TryGetValue(k, out v) && v != null)
            {
                double r;
                if (double.TryParse(Convert.ToString(v, CultureInfo.InvariantCulture), NumberStyles.Float, CultureInfo.InvariantCulture, out r)) return r;
            }
            return 0;
        }

        static string RunCapture(string exe, string args, int timeoutMs)
        {
            using (Process p = new Process())
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, args);
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
                p.StartInfo = psi;
                StringBuilder err = new StringBuilder();
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e) { if (e.Data != null) err.AppendLine(e.Data); };
                p.Start();
                p.BeginErrorReadLine();
                string outp = p.StandardOutput.ReadToEnd();
                if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } throw new Exception("ffprobe 超时"); }
                if (p.ExitCode != 0) throw new Exception(err.ToString().Trim());
                return outp;
            }
        }

        public static ProbeInfo Probe(string path)
        {
            string exe = FfprobeExe;
            if (exe == null) throw new Exception("未找到 ffprobe.exe");
            string json = RunCapture(exe, "-v error -print_format json -show_format -show_streams " + Q(path), 30000);
            JavaScriptSerializer js = new JavaScriptSerializer();
            js.MaxJsonLength = int.MaxValue;
            Dictionary<string, object> root = js.Deserialize<Dictionary<string, object>>(json);
            ProbeInfo info = new ProbeInfo();
            object o2;
            Dictionary<string, object> fmt = null;
            if (root.TryGetValue("format", out o2)) fmt = o2 as Dictionary<string, object>;
            info.Duration = GetD(fmt, "duration");
            info.FormatName = GetS(fmt, "format_name");
            System.Collections.IEnumerable arr = null;
            if (root.TryGetValue("streams", out o2)) arr = o2 as System.Collections.IEnumerable;
            if (arr != null)
            {
                foreach (object o in arr)
                {
                    Dictionary<string, object> sd = o as Dictionary<string, object>;
                    if (sd == null) continue;
                    ProbeTrack t = new ProbeTrack();
                    t.Index = GetI(sd, "index");
                    t.Type = GetS(sd, "codec_type");
                    t.Codec = GetS(sd, "codec_name");
                    t.Profile = GetS(sd, "profile");
                    t.PixFmt = GetS(sd, "pix_fmt");
                    t.Width = GetI(sd, "width");
                    t.Height = GetI(sd, "height");
                    t.Channels = GetI(sd, "channels");
                    t.ChannelLayout = GetS(sd, "channel_layout");
                    Dictionary<string, object> tags = null, disp = null;
                    if (sd.TryGetValue("tags", out o2)) tags = o2 as Dictionary<string, object>;
                    if (sd.TryGetValue("disposition", out o2)) disp = o2 as Dictionary<string, object>;
                    t.Lang = GetS(tags, "language");
                    t.Title = GetS(tags, "title");
                    t.Default = GetI(disp, "default") != 0;
                    t.Forced = GetI(disp, "forced") != 0;
                    t.AttachedPic = GetI(disp, "attached_pic") != 0;
                    info.Streams.Add(t);
                }
            }
            return info;
        }

        public static bool VideoNeedsReencode(ProbeTrack v)
        {
            if (v == null) return false;
            bool h264 = string.Equals(v.Codec, "h264", StringComparison.OrdinalIgnoreCase);
            bool p8 = v.PixFmt == "yuv420p" || v.PixFmt == "yuvj420p";
            bool p10 = v.Profile != null && v.Profile.ToLowerInvariant().Contains("10");
            return !(h264 && p8 && !p10);
        }

        public static string Lang3(string lang)
        {
            if (string.IsNullOrEmpty(lang)) return "und";
            string l = lang.Trim().ToLowerInvariant();
            if (l == "zh" || l == "zho" || l == "chi" || l == "chs" || l == "cht" || l == "zh-cn" || l == "zh-tw" || l == "zh-hans" || l == "zh-hant") return "chi";
            if (l == "en" || l == "eng") return "eng";
            if (l == "ja" || l == "jpn") return "jpn";
            if (l == "ko" || l == "kor") return "kor";
            if (l.Length == 3) return l;
            return "und";
        }

        static string SpeedFile
        {
            get
            {
                try
                {
                    string dir = Path.GetDirectoryName(Application.ExecutablePath);
                    return Path.Combine(dir, "convert_speed.txt");
                }
                catch { return Path.Combine(Path.GetTempPath(), "MovieShare_speed.txt"); }
            }
        }

        public static double LoadSpeedFactor()
        {
            try
            {
                if (File.Exists(SpeedFile))
                {
                    string s = File.ReadAllText(SpeedFile).Trim();
                    double v;
                    if (double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out v) && v >= 1.0 && v <= 40.0) return v;
                }
            }
            catch { }
            return 7.0; // 本机 1080p 重编码基准：约 7 倍速（实测 2h36m 片 21 分钟）
        }

        public static void UpdateSpeedFactor(double durationSec, double elapsedSec, ProbeTrack video)
        {
            if (durationSec < 600 || elapsedSec < 60) return;
            try
            {
                double px = (video != null && video.Width > 0 && video.Height > 0) ? (double)video.Width * video.Height : 1920.0 * 1080.0;
                if (px < 1) px = 1920.0 * 1080.0;
                double cur = durationSec / elapsedSec;
                double baseFactor = cur * (px / (1920.0 * 1080.0));
                if (baseFactor < 1.0) baseFactor = 1.0;
                if (baseFactor > 30.0) baseFactor = 30.0;
                double old = LoadSpeedFactor();
                double merged = old * 0.5 + baseFactor * 0.5;
                File.WriteAllText(SpeedFile, merged.ToString("0.###", CultureInfo.InvariantCulture), Encoding.ASCII);
            }
            catch { }
        }

        public static double EstimateMinutes(ProbeInfo info, ProbeTrack video, bool reencode, long sizeBytes)
        {
            double dur = info != null ? info.Duration : 0;
            if (reencode)
            {
                if (dur <= 0) return 30;
                double px = (video != null && video.Width > 0 && video.Height > 0) ? (double)video.Width * video.Height : 1920.0 * 1080.0;
                if (px < 1) px = 1920.0 * 1080.0;
                double factor = LoadSpeedFactor() * (1920.0 * 1080.0 / px);
                if (factor < 0.2) factor = 0.2;
                double sec = dur / factor + 20;
                return Math.Max(0.5, sec / 60.0);
            }
            double gb = sizeBytes / 1073741824.0;
            return Math.Max(0.3, gb * 0.25 + 0.2);
        }

        public static string FormatMinutes(double minutes)
        {
            int m = (int)Math.Round(minutes);
            if (m < 1) return "不到 1 分钟";
            if (m < 60) return "约 " + m + " 分钟";
            int h = m / 60, r = m % 60;
            return r == 0 ? "约 " + h + " 小时" : "约 " + h + " 小时 " + r + " 分钟";
        }

        // 把 MKV 转为 MP4：保留所有音轨（转 AAC 立体声）；文字字幕转 mov_text；如指定 burnSub 则用 overlay 烧录进画面（视频必须重编码）
        public static void ConvertToMp4(string src, string dst, ProbeInfo info, ProbeTrack burnSub, Action<int> progress, CancellationToken token, out string note)
        {
            string exe = FfmpegExe;
            if (exe == null) throw new Exception("未找到 ffmpeg.exe");
            if (token.IsCancellationRequested) throw new OperationCanceledException("已取消转换");
            ProbeTrack video = null;
            List<ProbeTrack> audios = new List<ProbeTrack>();
            List<ProbeTrack> textSubs = new List<ProbeTrack>();
            int subOrdinal = 0, burnOrdinal = -1, subTotal = 0;
            foreach (ProbeTrack t in info.Streams)
            {
                if (t.Type == "video" && !t.AttachedPic) { if (video == null) video = t; }
                else if (t.Type == "audio") audios.Add(t);
                else if (t.Type == "subtitle")
                {
                    subTotal++;
                    if (burnSub != null && t.Index == burnSub.Index) burnOrdinal = subOrdinal;
                    subOrdinal++;
                    if (!t.IsGraphicSub) textSubs.Add(t);
                }
            }
            if (video == null) throw new Exception("MKV 中没有视频轨道");
            bool burn = burnSub != null;
            if (burn && burnOrdinal < 0) burnOrdinal = 0;
            bool reencode = VideoNeedsReencode(video) || burn;
            StringBuilder sb = new StringBuilder();
            sb.Append("-y -hide_banner -loglevel error -nostdin -progress pipe:1 -nostats ");
            sb.Append("-fflags +genpts -i ").Append(Q(src)).Append(" ");
            if (burn)
            {
                sb.Append("-filter_complex \"[0:v:0][0:s:").Append(burnOrdinal).Append("]overlay[vout]\" ");
                sb.Append("-map \"[vout]\" ");
                foreach (ProbeTrack a in audios) sb.Append("-map 0:").Append(a.Index).Append(" ");
                sb.Append("-fps_mode passthrough ");
            }
            else
            {
                sb.Append("-map 0:").Append(video.Index).Append(" ");
                foreach (ProbeTrack a in audios) sb.Append("-map 0:").Append(a.Index).Append(" ");
                foreach (ProbeTrack s in textSubs) sb.Append("-map 0:").Append(s.Index).Append(" ");
            }
            if (reencode) sb.Append(burn ? "-c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p -bf 0 " : "-c:v libx264 -preset veryfast -crf 20 -pix_fmt yuv420p ");
            else sb.Append("-c:v copy ");
            if (audios.Count > 0) sb.Append("-c:a aac -ac 2 -b:a 192k ");
            if (!burn && textSubs.Count > 0) sb.Append("-c:s mov_text ");
            for (int i = 0; i < audios.Count; i++)
            {
                ProbeTrack a = audios[i];
                sb.Append("-metadata:s:a:").Append(i).Append(" language=").Append(Lang3(a.Lang)).Append(" ");
                if (!string.IsNullOrEmpty(a.Title))
                {
                    sb.Append("-metadata:s:a:").Append(i).Append(" title=").Append(Q(a.Title)).Append(" ");
                    sb.Append("-metadata:s:a:").Append(i).Append(" handler_name=").Append(Q(a.Title)).Append(" ");
                }
                sb.Append("-disposition:a:").Append(i).Append((i == 0 || a.Default) ? " default " : " 0 ");
            }
            if (!burn)
            {
                for (int i = 0; i < textSubs.Count; i++)
                {
                    ProbeTrack s = textSubs[i];
                    sb.Append("-metadata:s:s:").Append(i).Append(" language=").Append(Lang3(s.Lang)).Append(" ");
                    if (!string.IsNullOrEmpty(s.Title))
                    {
                        sb.Append("-metadata:s:s:").Append(i).Append(" title=").Append(Q(s.Title)).Append(" ");
                        sb.Append("-metadata:s:s:").Append(i).Append(" handler_name=").Append(Q(s.Title)).Append(" ");
                    }
                    sb.Append("-disposition:s:").Append(i).Append(s.Forced ? " forced " : " 0 ");
                }
            }
            sb.Append("-map_metadata 0 -map_chapters -1 -movflags +faststart -max_muxing_queue_size 1024 ");
            sb.Append(Q(dst));

            string vname = (video.Codec ?? "?").ToUpperInvariant();
            note = reencode ? ("视频 " + vname + " 重编码为 H.264（较慢）") : "视频 H.264 直接复制（快速）";
            if (burn)
            {
                string bname = string.IsNullOrEmpty(burnSub.Title) ? Lang3(burnSub.Lang) : burnSub.Title;
                note += "，字幕「" + bname + "」已烧录进画面";
            }
            else if (subTotal - textSubs.Count > 0)
            {
                note += "；跳过 " + (subTotal - textSubs.Count) + " 条图形字幕（未选择烧录）";
            }

            StringBuilder err = new StringBuilder();
            double dur = info.Duration;
            int lastPct = -1;
            object lockObj = new object();
            using (Process p = new Process())
            using (token.Register(delegate { try { if (p.HasExited == false) p.Kill(); } catch { } }))
            {
                ProcessStartInfo psi = new ProcessStartInfo(exe, sb.ToString());
                psi.UseShellExecute = false; psi.CreateNoWindow = true;
                psi.RedirectStandardOutput = true; psi.RedirectStandardError = true;
                psi.StandardOutputEncoding = Encoding.UTF8; psi.StandardErrorEncoding = Encoding.UTF8;
                p.StartInfo = psi;
                p.OutputDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data == null) return;
                    string line = e.Data.Trim();
                    string val = null;
                    if (line.StartsWith("out_time_us=")) val = line.Substring(12);
                    else if (line.StartsWith("out_time_ms=")) val = line.Substring(12);
                    if (val == null || dur <= 0) return;
                    long us;
                    if (!long.TryParse(val, out us)) return;
                    if (us < 0) us = 0;
                    int pct = (int)Math.Min(100, us / (dur * 1000000.0) * 100);
                    if (pct != lastPct) { lastPct = pct; progress(pct); }
                };
                p.ErrorDataReceived += delegate(object s, DataReceivedEventArgs e)
                {
                    if (e.Data != null) { lock (lockObj) { if (err.Length < 8000) err.AppendLine(e.Data); } }
                };
                p.Start();
                if (token.IsCancellationRequested) { try { p.Kill(); } catch { } }
                p.BeginOutputReadLine();
                p.BeginErrorReadLine();
                p.WaitForExit();
                if (token.IsCancellationRequested) throw new OperationCanceledException("已取消转换");
                if (p.ExitCode != 0)
                {
                    string msg;
                    lock (lockObj) msg = err.ToString().Trim();
                    if (msg.Length > 600) msg = msg.Substring(msg.Length - 600);
                    throw new Exception("FFmpeg 退出码 " + p.ExitCode + (msg.Length > 0 ? "：" + msg : ""));
                }
            }
            progress(100);
        }
    }

    class ConvertConfirmDialog : Form
    {
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);
        public bool Confirmed;
        readonly Color bg = Color.FromArgb(22, 27, 38);
        readonly Color text = Color.FromArgb(237, 241, 247);
        readonly Color muted = Color.FromArgb(139, 149, 167);

        public ConvertConfirmDialog(string fileName, string[] lines, string estimate, string note)
        {
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterParent;
            ClientSize = new Size(540, 382);
            BackColor = bg;
            DoubleBuffered = true;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            Text = "开始转换影片？";
            ShowInTaskbar = false;
            KeyPreview = true;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }
            Resize += delegate
            {
                using (GraphicsPath p = RoundPanel.RoundRect(new Rectangle(0, 0, Width, Height), 16))
                {
                    Region old = Region;
                    Region = new Region(p);
                    if (old != null) old.Dispose();
                }
            };
            using (GraphicsPath p = RoundPanel.RoundRect(new Rectangle(0, 0, Width, Height), 16)) Region = new Region(p);
            MouseDown += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) { ReleaseCapture(); SendMessage(Handle, 0xA1, 0x2, 0); }
            };

            Label title = new Label();
            title.Text = "开始转换为 MP4？";
            title.Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
            title.ForeColor = text; title.BackColor = bg; title.AutoSize = true;
            title.Location = new Point(28, 20);
            title.MouseDown += delegate(object s, MouseEventArgs e)
            {
                if (e.Button == MouseButtons.Left) { ReleaseCapture(); SendMessage(Handle, 0xA1, 0x2, 0); }
            };
            Controls.Add(title);

            Label fn = new Label();
            fn.Text = fileName;
            fn.Font = new Font("Microsoft YaHei UI", 9f);
            fn.ForeColor = muted; fn.BackColor = bg; fn.AutoEllipsis = true; fn.UseMnemonic = false;
            fn.Location = new Point(28, 52); fn.Size = new Size(484, 22);
            Controls.Add(fn);

            for (int i = 0; i < lines.Length && i < 2; i++)
            {
                Label l = new Label();
                l.Text = lines[i];
                l.Font = new Font("Microsoft YaHei UI", 9.5f);
                l.ForeColor = Color.FromArgb(200, 208, 222); l.BackColor = bg; l.AutoEllipsis = true;
                l.UseMnemonic = false;
                l.Location = new Point(28, 88 + i * 26); l.Size = new Size(484, 22);
                Controls.Add(l);
            }

            RoundPanel est = new RoundPanel();
            est.FillColor = Color.FromArgb(15, 20, 30);
            est.BorderColor = Color.FromArgb(45, 55, 78);
            est.Radius = 12;
            est.BackColor = bg;
            est.Location = new Point(28, 148); est.Size = new Size(484, 80);
            Controls.Add(est);

            Label et1 = new Label();
            et1.Text = "预计转换耗时";
            et1.Font = new Font("Microsoft YaHei UI", 8.5f);
            et1.ForeColor = muted; et1.BackColor = est.FillColor; et1.AutoSize = true;
            et1.Location = new Point(18, 12);
            est.Controls.Add(et1);

            Label et2 = new Label();
            et2.Text = estimate;
            et2.Font = new Font("Microsoft YaHei UI", 17f, FontStyle.Bold);
            et2.ForeColor = Color.FromArgb(125, 220, 255); et2.BackColor = est.FillColor; et2.AutoSize = true;
            et2.Location = new Point(18, 36);
            est.Controls.Add(et2);

            Label et3 = new Label();
            et3.Text = "转换期间可随时取消";
            et3.Font = new Font("Microsoft YaHei UI", 8.5f);
            et3.ForeColor = muted; et3.BackColor = est.FillColor; et3.AutoSize = true;
            et3.Location = new Point(330, 46);
            est.Controls.Add(et3);

            Label nl = new Label();
            nl.Text = note;
            nl.Font = new Font("Microsoft YaHei UI", 8.5f);
            nl.ForeColor = muted; nl.BackColor = bg;
            nl.UseMnemonic = false;
            nl.Location = new Point(28, 242); nl.Size = new Size(484, 66);
            Controls.Add(nl);

            GhostButton cancel = new GhostButton();
            cancel.Text = "取消";
            cancel.Location = new Point(272, 324); cancel.Size = new Size(112, 40);
            cancel.Click += delegate { Confirmed = false; DialogResult = DialogResult.Cancel; Close(); };
            Controls.Add(cancel);

            GradientButton ok = new GradientButton();
            ok.Text = "开始转换";
            ok.Location = new Point(396, 324); ok.Size = new Size(116, 40);
            ok.Click += delegate { Confirmed = true; DialogResult = DialogResult.OK; Close(); };
            Controls.Add(ok);
        }

        protected override void OnKeyDown(KeyEventArgs e)
        {
            if (e.KeyCode == Keys.Escape) { Confirmed = false; DialogResult = DialogResult.Cancel; Close(); }
            else if (e.KeyCode == Keys.Enter) { Confirmed = true; DialogResult = DialogResult.OK; Close(); }
            base.OnKeyDown(e);
        }
    }

    class MainForm : Form
    {
        const int WM = 0xA1;
        [DllImport("user32.dll")] static extern bool ReleaseCapture();
        [DllImport("user32.dll")] static extern IntPtr SendMessage(IntPtr hWnd, int msg, int wParam, int lParam);

        Color bg = Color.FromArgb(14, 17, 24);
        Color card = Color.FromArgb(22, 27, 38);
        Color text = Color.FromArgb(237, 241, 247);
        Color muted = Color.FromArgb(139, 149, 167);
        Color accent = Color.FromArgb(124, 92, 255);

        MiniHttpServer server = new MiniHttpServer();
        string radminIp = "127.0.0.1";
        string moviePath = null;
        string servedPath = null;
        string currentUrl = "";
        List<TrackInfo> tracks = new List<TrackInfo>();
        List<TrackInfo> audioTracks = new List<TrackInfo>();
        List<TrackInfo> subTracks = new List<TrackInfo>();
        bool busy = false;
        bool running = false;
        bool movieValid = false;
        byte[] pendingMoov;
        long pendingOff, pendingSize;
        bool suppressToggle;
        bool needsConvert = false;
        bool autoConfirm = false;
        ProbeInfo mkvProbe = null;
        List<ProbeTrack> mkvSubs = new List<ProbeTrack>();
        string mkvSource = null;
        string convertedPath = null;
        string mkvNote = "";
        CancellationTokenSource convCts;
        GhostButton cancelBtn;
        DateTime convStart;
        ProbeTrack burnSubTrack;

        Label fileLabel, metaLabel, statusLabel, ipLabel, portLabel, netLabel, pillLabel, toggleLabel;
        ComboBox audioCombo, subCombo;
        TextBox urlBox;
        GradientButton copyBtn, applyBtn, pickBtn;
        GhostButton openBtn, fwBtn;
        ToggleSwitch toggle;
        RoundPanel linkPanel;
        ProgressBarEx progress;
        string openPath; int openA = -1, openS = -1;
        bool autoStart = false;

        public MainForm(string openPath = null, int openA = -1, int openS = -1, bool autoStart = false, bool autoConfirm = false)
        {
            this.openPath = openPath; this.openA = openA; this.openS = openS; this.autoStart = autoStart; this.autoConfirm = autoConfirm;
            FormBorderStyle = FormBorderStyle.None;
            StartPosition = FormStartPosition.CenterScreen;
            ClientSize = new Size(920, 700);
            BackColor = bg;
            DoubleBuffered = true;
            Font = new Font("Microsoft YaHei UI", 9.5f);
            Text = "VRChat 电影直链";
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            BuildUi();
            Load += delegate
            {
                radminIp = DetectRadminIp();
                ApplyRadminLabels();
                UpdatePill();
                UpdatePlaceholder();
                if (openPath != null && File.Exists(openPath))
                {
                    LoadMovie(openPath);
                    if (movieValid)
                    {
                        if (openA >= 0 && openA < audioCombo.Items.Count) audioCombo.SelectedIndex = openA;
                        if (openS >= -1 && openS + 1 < subCombo.Items.Count) subCombo.SelectedIndex = openS + 1;
                        ApplySelectionInternal(false);
                    }
                }
                if (autoStart) BeginInvoke((Action)delegate { if (!busy) toggle.Checked = true; });
            };
            Resize += delegate { UpdateRegion(); };
            UpdateRegion();
        }

        void UpdateRegion()
        {
            using (GraphicsPath p = RoundPanel.RoundRect(new Rectangle(0, 0, Width, Height), 18))
                Region = new Region(p);
        }

        void BuildUi()
        {
            // 顶部标题栏
            Panel title = new Panel();
            title.Location = new Point(0, 0); title.Size = new Size(920, 62); title.BackColor = bg;
            title.MouseDown += DragWindow;
            Controls.Add(title);

            Panel logo = new Panel();
            logo.Location = new Point(26, 15); logo.Size = new Size(34, 34); logo.BackColor = bg;
            logo.MouseDown += DragWindow;
            logo.Paint += delegate(object s, PaintEventArgs e)
            {
                Graphics g = e.Graphics;
                AppIconRenderer.Draw(g, new RectangleF(0, 0, 34, 34));
                g.ResetClip();
                e.Graphics.ResetTransform();
            };
            title.Controls.Add(logo);

            Label t1 = new Label();
            t1.Text = "VRChat 电影直链"; t1.Font = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold);
            t1.ForeColor = text; t1.BackColor = bg; t1.AutoSize = true; t1.Location = new Point(72, 10);
            t1.MouseDown += DragWindow; title.Controls.Add(t1);
            Label t2 = new Label();
            t2.Text = "Radmin 内网 · 选片即生成播放地址"; t2.Font = new Font("Microsoft YaHei UI", 8.5f);
            t2.ForeColor = muted; t2.BackColor = bg; t2.AutoSize = true; t2.Location = new Point(73, 36);
            t2.MouseDown += DragWindow; title.Controls.Add(t2);

            Label pill = new Label();
            pillLabel = pill;
            pill.Name = "pill";
            pill.Text = "● 服务未启动";
            pill.Font = new Font("Microsoft YaHei UI", 9f, FontStyle.Bold);
            pill.ForeColor = Color.FromArgb(148, 163, 184);
            pill.BackColor = Color.FromArgb(30, 37, 52);
            pill.TextAlign = ContentAlignment.MiddleCenter;
            pill.Size = new Size(128, 28); pill.Location = new Point(648, 17);
            title.Controls.Add(pill);

            Label minBtn = new Label();
            minBtn.Text = "—"; minBtn.Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
            minBtn.ForeColor = muted; minBtn.BackColor = bg; minBtn.TextAlign = ContentAlignment.MiddleCenter;
            minBtn.Size = new Size(34, 30); minBtn.Location = new Point(812, 15); minBtn.Cursor = Cursors.Hand;
            minBtn.Click += delegate { WindowState = FormWindowState.Minimized; };
            minBtn.MouseEnter += delegate { minBtn.ForeColor = text; };
            minBtn.MouseLeave += delegate { minBtn.ForeColor = muted; };
            title.Controls.Add(minBtn);

            Label closeBtn = new Label();
            closeBtn.Text = "✕"; closeBtn.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            closeBtn.ForeColor = muted; closeBtn.BackColor = bg; closeBtn.TextAlign = ContentAlignment.MiddleCenter;
            closeBtn.Size = new Size(34, 30); closeBtn.Location = new Point(856, 15); closeBtn.Cursor = Cursors.Hand;
            closeBtn.Click += delegate { Close(); };
            closeBtn.MouseEnter += delegate { closeBtn.ForeColor = Color.FromArgb(248, 113, 113); closeBtn.BackColor = Color.FromArgb(60, 28, 34); };
            closeBtn.MouseLeave += delegate { closeBtn.ForeColor = muted; closeBtn.BackColor = bg; };
            title.Controls.Add(closeBtn);

            // 卡片 1：选择影片
            RoundPanel c1 = MakeCard(72, 154);
            AddStepTitle(c1, "1", "选择影片", 22, 14);
            pickBtn = new GradientButton();
            pickBtn.Text = "选择影片文件";
            pickBtn.Location = new Point(22, 56); pickBtn.Size = new Size(158, 42);
            pickBtn.Click += delegate { PickMovie(); };
            c1.Controls.Add(pickBtn);

            fileLabel = new Label();
            fileLabel.Text = "尚未选择影片"; fileLabel.Font = new Font("Microsoft YaHei UI", 11f, FontStyle.Bold);
            fileLabel.ForeColor = text; fileLabel.BackColor = card; fileLabel.AutoEllipsis = true;
            fileLabel.Location = new Point(200, 56); fileLabel.Size = new Size(660, 24);
            fileLabel.UseMnemonic = false;
            c1.Controls.Add(fileLabel);
            metaLabel = new Label();
            metaLabel.Text = "支持 MP4 与 MKV（MKV 启动时自动转 MP4 并保留全部音轨与文字字幕）"; metaLabel.Font = new Font("Microsoft YaHei UI", 9f);
            metaLabel.ForeColor = muted; metaLabel.BackColor = card; metaLabel.AutoEllipsis = true;
            metaLabel.Location = new Point(200, 82); metaLabel.Size = new Size(660, 22);
            metaLabel.UseMnemonic = false;
            c1.Controls.Add(metaLabel);
            Controls.Add(c1);

            // 卡片 2：音轨与字幕
            RoundPanel c2 = MakeCard(238, 168);
            AddStepTitle(c2, "2", "音轨与字幕", 22, 14);
            Label al = new Label();
            al.Text = "音轨"; al.ForeColor = muted; al.BackColor = card; al.Font = new Font("Microsoft YaHei UI", 8.5f);
            al.Location = new Point(22, 48); al.AutoSize = true; c2.Controls.Add(al);
            audioCombo = MakeCombo(22, 68, 300);
            c2.Controls.Add(audioCombo);
            Label sl = new Label();
            sl.Text = "字幕"; sl.ForeColor = muted; sl.BackColor = card; sl.Font = new Font("Microsoft YaHei UI", 8.5f);
            sl.Location = new Point(340, 48); sl.AutoSize = true; c2.Controls.Add(sl);
            subCombo = MakeCombo(340, 68, 300);
            subCombo.SelectedIndexChanged += delegate { OnSubSelectionChanged(); };
            c2.Controls.Add(subCombo);
            applyBtn = new GradientButton();
            applyBtn.Text = "应用音轨与字幕";
            applyBtn.Location = new Point(660, 62); applyBtn.Size = new Size(172, 42);
            applyBtn.Enabled = false;
            applyBtn.Click += delegate { ApplySelectionInternal(true); };
            c2.Controls.Add(applyBtn);
            Label hint2 = new Label();
            hint2.Text = "「默认」用第一条音轨、不烧录字幕；MKV 选字幕会在转换时烧录进画面（VRChat 不显示软字幕），选音轨即时生效。";
            hint2.ForeColor = muted; hint2.BackColor = card; hint2.Font = new Font("Microsoft YaHei UI", 8.5f);
            hint2.Location = new Point(22, 122); hint2.Size = new Size(810, 22); hint2.AutoEllipsis = true;
            c2.Controls.Add(hint2);
            Controls.Add(c2);

            // 卡片 3：播放链接
            RoundPanel c3 = MakeCard(420, 222);
            AddStepTitle(c3, "3", "播放链接", 22, 14);
            cancelBtn = new GhostButton();
            cancelBtn.Text = "取消转换";
            cancelBtn.Danger = true;
            cancelBtn.ForeColor = Color.FromArgb(248, 150, 150);
            cancelBtn.Location = new Point(726, 8); cancelBtn.Size = new Size(116, 30);
            cancelBtn.Visible = false;
            cancelBtn.Click += delegate { CancelConversion(); };
            c3.Controls.Add(cancelBtn);
            linkPanel = new RoundPanel();
            linkPanel.FillColor = Color.FromArgb(15, 20, 30);
            linkPanel.BorderColor = Color.FromArgb(45, 55, 78);
            linkPanel.Radius = 12;
            linkPanel.BackColor = card;
            linkPanel.Location = new Point(22, 54); linkPanel.Size = new Size(500, 46);
            c3.Controls.Add(linkPanel);
            urlBox = new TextBox();
            urlBox.BorderStyle = BorderStyle.None;
            urlBox.BackColor = Color.FromArgb(15, 20, 30);
            urlBox.ForeColor = muted;
            urlBox.Font = new Font("Consolas", 10f);
            urlBox.ReadOnly = true;
            urlBox.Text = "服务未启动 · 点击底部开关启动";
            urlBox.Location = new Point(16, 14); urlBox.Size = new Size(468, 22);
            urlBox.Click += delegate { urlBox.SelectAll(); };
            linkPanel.Controls.Add(urlBox);

            copyBtn = new GradientButton();
            copyBtn.Text = "复制链接";
            copyBtn.Location = new Point(534, 54); copyBtn.Size = new Size(118, 46);
            copyBtn.Enabled = false;
            copyBtn.Click += delegate { CopyUrl(true); };
            c3.Controls.Add(copyBtn);
            openBtn = new GhostButton();
            openBtn.Text = "在浏览器打开测试";
            openBtn.Location = new Point(664, 54); openBtn.Size = new Size(178, 46);
            openBtn.Enabled = false;
            openBtn.Click += delegate { if (currentUrl.Length > 0) try { System.Diagnostics.Process.Start(currentUrl); } catch { } };
            c3.Controls.Add(openBtn);

            Label hint3 = new Label();
            hint3.Text = "① 好友必须和你连接同一个 Radmin 网络（放行整个 26.x 网段）   ② VRChat 设置里打开 Allow Untrusted URLs，并用私有实例（Friends+/Invite）";
            hint3.ForeColor = muted; hint3.BackColor = card; hint3.Font = new Font("Microsoft YaHei UI", 8.5f);
            hint3.Location = new Point(22, 114); hint3.Size = new Size(810, 20); hint3.AutoEllipsis = true;
            c3.Controls.Add(hint3);
            Label hint4 = new Label();
            hint4.Text = "③ 如果好友打不开，点右下角「放行防火墙」并在 UAC 弹窗点“是”，或在 Windows 防火墙提示里允许本程序。";
            hint4.ForeColor = muted; hint4.BackColor = card; hint4.Font = new Font("Microsoft YaHei UI", 8.5f);
            hint4.Location = new Point(22, 136); hint4.Size = new Size(810, 20); hint4.AutoEllipsis = true;
            c3.Controls.Add(hint4);

            progress = new ProgressBarEx();
            progress.Location = new Point(22, 166); progress.Size = new Size(810, 6);
            c3.Controls.Add(progress);
            statusLabel = new Label();
            statusLabel.Text = "选片并确认音轨/字幕后，点击底部开关启动服务";
            statusLabel.ForeColor = muted; statusLabel.BackColor = card; statusLabel.Font = new Font("Microsoft YaHei UI", 8.5f);
            statusLabel.Location = new Point(22, 180); statusLabel.Size = new Size(810, 22); statusLabel.AutoEllipsis = true;
            statusLabel.UseMnemonic = false;
            c3.Controls.Add(statusLabel);
            Controls.Add(c3);

            // 底栏
            Panel bottom = new Panel();
            bottom.Location = new Point(0, 652); bottom.Size = new Size(920, 48); bottom.BackColor = bg;
            Controls.Add(bottom);

            toggle = new ToggleSwitch();
            toggle.Location = new Point(28, 11); toggle.Size = new Size(50, 26);
            toggle.BackColor = bg;
            toggle.CheckedChanged += delegate { if (!suppressToggle) SetRunning(toggle.Checked); };
            bottom.Controls.Add(toggle);

            toggleLabel = new Label();
            toggleLabel.Text = "启动服务"; toggleLabel.ForeColor = text; toggleLabel.BackColor = bg;
            toggleLabel.Font = new Font("Microsoft YaHei UI", 9.5f, FontStyle.Bold);
            toggleLabel.AutoSize = true; toggleLabel.Location = new Point(88, 14); toggleLabel.Cursor = Cursors.Hand;
            toggleLabel.Click += delegate { if (toggle.Enabled) toggle.Checked = !toggle.Checked; };
            bottom.Controls.Add(toggleLabel);

            ipLabel = new Label();
            ipLabel.Text = "Radmin IP: 检测中…"; ipLabel.ForeColor = Color.FromArgb(190, 200, 216); ipLabel.BackColor = bg; ipLabel.Font = new Font("Microsoft YaHei UI", 9f);
            ipLabel.Location = new Point(196, 14); ipLabel.AutoSize = true; bottom.Controls.Add(ipLabel);
            portLabel = new Label();
            portLabel.Text = "端口: -"; portLabel.ForeColor = muted; portLabel.BackColor = bg; portLabel.Font = new Font("Microsoft YaHei UI", 9f);
            portLabel.Location = new Point(410, 14); portLabel.AutoSize = true; bottom.Controls.Add(portLabel);
            netLabel = new Label();
            netLabel.Text = "访问范围: 本机 + 26.x"; netLabel.ForeColor = muted; netLabel.BackColor = bg; netLabel.Font = new Font("Microsoft YaHei UI", 9f);
            netLabel.Location = new Point(512, 14); netLabel.AutoSize = true; bottom.Controls.Add(netLabel);
            fwBtn = new GhostButton();
            fwBtn.Text = "放行防火墙（管理员）";
            fwBtn.Location = new Point(716, 8); fwBtn.Size = new Size(176, 32);
            fwBtn.Enabled = false;
            fwBtn.Click += delegate { OpenFirewall(); };
            bottom.Controls.Add(fwBtn);
        }

        void DragWindow(object sender, MouseEventArgs e)
        {
            if (e.Button == MouseButtons.Left)
            {
                ReleaseCapture();
                SendMessage(Handle, WM, 0x2, 0);
            }
        }

        RoundPanel MakeCard(int y, int h)
        {
            RoundPanel p = new RoundPanel();
            p.Location = new Point(28, y); p.Size = new Size(864, h);
            p.FillColor = card; p.BorderColor = Color.FromArgb(35, 42, 58); p.Radius = 18;
            p.BackColor = card;
            return p;
        }

        void AddStepTitle(RoundPanel panel, string num, string title, int x, int y)
        {
            Label n = new Label();
            n.Text = num; n.Font = new Font("Microsoft YaHei UI", 10f, FontStyle.Bold);
            n.ForeColor = Color.White; n.BackColor = accent; n.TextAlign = ContentAlignment.MiddleCenter;
            n.Size = new Size(24, 24); n.Location = new Point(x, y);
            panel.Controls.Add(n);
            Label t = new Label();
            t.Text = title; t.Font = new Font("Microsoft YaHei UI", 10.5f, FontStyle.Bold);
            t.ForeColor = text; t.BackColor = card; t.AutoSize = true;
            t.Location = new Point(x + 34, y + 2);
            panel.Controls.Add(t);
        }

        ComboBox MakeCombo(int x, int y, int w)
        {
            ComboBox c = new ComboBox();
            c.DropDownStyle = ComboBoxStyle.DropDownList;
            c.FlatStyle = FlatStyle.Flat;
            c.DrawMode = DrawMode.OwnerDrawFixed;
            c.ItemHeight = 26;
            c.Font = new Font("Microsoft YaHei UI", 9.5f);
            c.BackColor = Color.FromArgb(15, 20, 30);
            c.ForeColor = text;
            c.Location = new Point(x, y);
            c.Size = new Size(w, 34);
            c.IntegralHeight = false;
            c.DropDownHeight = 210;
            c.DrawItem += delegate(object s, DrawItemEventArgs e)
            {
                if (e.Index < 0) return;
                using (SolidBrush b = new SolidBrush(Color.FromArgb(15, 20, 30))) e.Graphics.FillRectangle(b, e.Bounds);
                string txt = c.Items[e.Index].ToString();
                TextRenderer.DrawText(e.Graphics, txt, c.Font, new Rectangle(e.Bounds.X + 10, e.Bounds.Y, e.Bounds.Width - 12, e.Bounds.Height), Color.FromArgb(237, 241, 247), TextFormatFlags.VerticalCenter | TextFormatFlags.Left | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix);
            };
            c.SelectedIndexChanged += delegate { if (!busy) UpdateApplyState(); };
            return c;
        }

        string LangName(string code)
        {
            switch (code)
            {
                case "eng": return "英语";
                case "zho": case "chi": return "中文";
                case "jpn": return "日语";
                case "kor": return "韩语";
                case "und": return "未标注";
                default: return code;
            }
        }

        string TrackLabel(TrackInfo t)
        {
            string s = LangName(t.Lang);
            if (!string.IsNullOrEmpty(t.Name)) s += " · " + t.Name;
            if (!string.IsNullOrEmpty(t.Note)) s += "（" + t.Note + "）";
            return s;
        }

        void PickMovie()
        {
            if (busy) return;
            using (OpenFileDialog d = new OpenFileDialog())
            {
                d.Title = "选择要分享的影片（MP4 / MKV，MKV 会自动转换）";
                d.Filter = "视频文件 (*.mp4;*.mkv)|*.mp4;*.mkv|MP4 视频 (*.mp4)|*.mp4|MKV 视频 (*.mkv)|*.mkv|所有文件 (*.*)|*.*";
                string init = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
                if (!Directory.Exists(init)) init = Path.GetDirectoryName(Application.ExecutablePath);
                if (moviePath != null) init = Path.GetDirectoryName(moviePath);
                if (Directory.Exists(init)) d.InitialDirectory = init;
                if (d.ShowDialog() != DialogResult.OK) return;
                LoadMovie(d.FileName);
            }
        }

        void LoadMovie(string path)
        {
            servedPath = null;
            movieValid = false;
            needsConvert = false;
            mkvProbe = null; mkvSource = null; convertedPath = null; mkvNote = "";
            mkvSubs.Clear(); burnSubTrack = null;
            pendingMoov = null; pendingOff = 0; pendingSize = 0;
            copyBtn.Enabled = false; openBtn.Enabled = false;
            progress.Visible = false;
            audioTracks.Clear(); subTracks.Clear(); tracks.Clear();
            audioCombo.Items.Clear(); subCombo.Items.Clear();
            audioCombo.Enabled = false; subCombo.Enabled = false;
            applyBtn.Enabled = false;
            moviePath = path;
            fileLabel.Text = Path.GetFileName(path);
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (ext == ".mkv") { LoadMkv(path); return; }
            if (ext == ".webm" || ext == ".avi" || ext == ".ts" || ext == ".m2ts" || ext == ".mov" || ext == ".flv" || ext == ".wmv" || ext == ".rmvb")
            {
                ShowUnsupported("暂不支持「" + ext.TrimStart('.').ToUpperInvariant() + "」容器。目前支持 MP4 与 MKV（MKV 自动转为 MP4）。");
                return;
            }
            LoadMp4(path, -1, -1, false, false);
        }

        void LoadMp4(string path, int preferA, int preferS, bool fromMkv, bool cacheHit)
        {
            moviePath = path;
            servedPath = null;
            movieValid = false;
            needsConvert = false;
            pendingMoov = null; pendingOff = 0; pendingSize = 0;
            audioTracks.Clear(); subTracks.Clear(); tracks.Clear();
            audioCombo.Items.Clear(); subCombo.Items.Clear();
            audioCombo.Enabled = false; subCombo.Enabled = false;
            applyBtn.Enabled = false;
            FileInfo fi = new FileInfo(path);
            double gb = fi.Length / 1073741824.0;
            try { tracks = Mp4.ParseTracks(path); } catch { tracks = new List<TrackInfo>(); }
            string videoCodec = "";
            foreach (TrackInfo t in tracks)
            {
                if (t.Handler == "soun") audioTracks.Add(t);
                else if (t.Handler == "text" || t.Handler == "sbtl") subTracks.Add(t);
                else if (t.Handler == "vide") { if (videoCodec.Length == 0) videoCodec = t.Codec; }
            }
            if (videoCodec.Length == 0)
            {
                ShowUnsupported("没有找到 MP4 视频轨道：文件不是标准 MP4 或已损坏。");
                return;
            }
            movieValid = true;
            metaLabel.ForeColor = muted;
            FillTrackCombos(preferA, preferS);
            string info = gb >= 1 ? gb.ToString("0.00") + " GB" : (fi.Length / 1048576.0).ToString("0") + " MB";
            info += "  ·  " + audioTracks.Count + " 条音轨  ·  " + subTracks.Count + " 条字幕轨";
            if (fromMkv) info += "  ·  已由 MKV 转换";
            if (videoCodec != "avc1")
            {
                string cname = videoCodec == "hvc1" || videoCodec == "hev1" ? "HEVC/H.265" : videoCodec == "vp09" ? "VP9" : videoCodec == "av01" ? "AV1" : videoCodec;
                info += "  ·  视频编码 " + cname + "（VRChat 对 H.264 兼容最好，可能黑屏）";
                metaLabel.ForeColor = Color.FromArgb(251, 191, 36);
            }
            metaLabel.Text = info;
            ApplySelectionInternal(false);
            if (fromMkv && cacheHit)
            {
                statusLabel.ForeColor = muted;
                statusLabel.Text = "已复用之前转换好的 MP4；点击底部开关启动服务。";
            }
        }

        void FillTrackCombos(int preferA, int preferS)
        {
            audioCombo.Items.Clear();
            if (audioTracks.Count == 0)
            {
                audioCombo.Items.Add("默认"); audioCombo.SelectedIndex = 0; audioCombo.Enabled = false;
            }
            else if (audioTracks.Count == 1)
            {
                audioCombo.Items.Add("默认（" + TrackLabel(audioTracks[0]) + "）");
                audioCombo.SelectedIndex = 0; audioCombo.Enabled = false;
            }
            else
            {
                audioCombo.Items.Add("默认（" + TrackLabel(audioTracks[0]) + "）");
                for (int i = 1; i < audioTracks.Count; i++) audioCombo.Items.Add(TrackLabel(audioTracks[i]));
                audioCombo.SelectedIndex = 0; audioCombo.Enabled = true;
            }
            subCombo.Items.Clear();
            if (subTracks.Count == 0)
            {
                subCombo.Items.Add("默认"); subCombo.SelectedIndex = 0; subCombo.Enabled = false;
            }
            else
            {
                subCombo.Items.Add("默认");
                for (int i = 0; i < subTracks.Count; i++) subCombo.Items.Add(TrackLabel(subTracks[i]));
                subCombo.SelectedIndex = 0; subCombo.Enabled = true;
            }
            if (preferA > 0 && preferA < audioCombo.Items.Count) audioCombo.SelectedIndex = preferA;
            if (preferS > 0 && preferS < subCombo.Items.Count) subCombo.SelectedIndex = preferS;
        }

        string AudioDesc(ProbeTrack st)
        {
            string c = (st.Codec ?? "").ToUpperInvariant();
            string ch = st.Channels == 1 ? "单声道" : st.Channels == 2 ? "立体声" : st.Channels > 2 ? st.Channels + " 声道" : "";
            return ch.Length > 0 ? c + " " + ch : c;
        }

        void OnSubSelectionChanged()
        {
            if (busy || !needsConvert || moviePath == null || !movieValid) return;
            int idx = subCombo.SelectedIndex;
            if (idx > 0 && idx - 1 < mkvSubs.Count)
            {
                ProbeTrack st = mkvSubs[idx - 1];
                string bname = string.IsNullOrEmpty(st.Title) ? Ffmpeg.Lang3(st.Lang) : st.Title;
                string kind = st.IsGraphicSub ? "图形字幕" : "文字字幕";
                statusLabel.ForeColor = Color.FromArgb(125, 220, 255);
                statusLabel.Text = "已选字幕「" + bname + "」（" + kind + "）：启动转换时会烧录进视频画面。";
            }
            else
            {
                statusLabel.ForeColor = muted;
                statusLabel.Text = "默认不烧录字幕；文字字幕会保留为软字幕（VRChat 不显示），图形字幕会被跳过。";
            }
        }

        string MkvCachePath(string src, int burnedSubIndex)
        {
            string stem = Path.Combine(Path.GetDirectoryName(src), Path.GetFileNameWithoutExtension(src));
            return burnedSubIndex >= 0 ? stem + ".vrchat.s" + burnedSubIndex + ".mp4" : stem + ".vrchat.mp4";
        }

        bool CacheValid(string src, string cache)
        {
            try
            {
                FileInfo cf = new FileInfo(cache);
                return cf.Exists && cf.Length > 100000 && cf.LastWriteTimeUtc >= File.GetLastWriteTimeUtc(src);
            }
            catch { return false; }
        }

        void LoadMkv(string path)
        {
            FileInfo fi = new FileInfo(path);
            double gb = fi.Length / 1073741824.0;
            string sizeText = gb >= 1 ? gb.ToString("0.00") + " GB" : (fi.Length / 1048576.0).ToString("0") + " MB";
            if (Ffmpeg.FfmpegExe == null || Ffmpeg.FfprobeExe == null)
            {
                ShowUnsupported("未找到 FFmpeg（应位于程序目录 ffmpeg\\bin\\ffmpeg.exe），无法把 MKV 转为 MP4。");
                return;
            }
            ProbeInfo info;
            try { info = Ffmpeg.Probe(path); }
            catch (Exception ex) { ShowUnsupported("MKV 解析失败：" + ex.Message); return; }
            ProbeTrack video = null;
            foreach (ProbeTrack st in info.Streams)
            {
                if (st.Type == "video" && !st.AttachedPic && video == null) video = st;
                else if (st.Type == "audio")
                {
                    TrackInfo ti = new TrackInfo();
                    ti.Handler = "soun";
                    ti.Lang = Ffmpeg.Lang3(st.Lang);
                    ti.Name = string.IsNullOrEmpty(st.Title) ? AudioDesc(st) : st.Title;
                    ti.Codec = st.Codec;
                    audioTracks.Add(ti);
                }
                else if (st.Type == "subtitle")
                {
                    mkvSubs.Add(st);
                    TrackInfo ti = new TrackInfo();
                    ti.Handler = "text";
                    ti.Lang = Ffmpeg.Lang3(st.Lang);
                    ti.Name = string.IsNullOrEmpty(st.Title) ? (st.IsGraphicSub ? "图形字幕" : "文字字幕") : st.Title;
                    ti.Codec = st.Codec;
                    ti.Note = st.IsGraphicSub ? "烧录·图形" : "烧录·文字";
                    subTracks.Add(ti);
                }
            }
            if (video == null) { ShowUnsupported("这个 MKV 里没有找到视频轨道。"); return; }
            if (running)
            {
                suppressToggle = true; toggle.Checked = false; suppressToggle = false;
                SetRunning(false);
            }
            mkvSource = path;
            mkvProbe = info;
            movieValid = true;
            needsConvert = true;
            progress.Visible = false;
            FillTrackCombos(-1, -1);
            bool reencode = Ffmpeg.VideoNeedsReencode(video);
            mkvNote = reencode ? "视频 " + (video.Codec ?? "").ToUpperInvariant() + " 需重编码为 H.264（较慢）" : "视频 H.264 可直接复制（快速）";
            string vname = (video.Codec ?? "?").ToUpperInvariant() + (string.IsNullOrEmpty(video.PixFmt) ? "" : " " + video.PixFmt);
            metaLabel.ForeColor = reencode ? Color.FromArgb(251, 191, 36) : Color.FromArgb(125, 220, 255);
            metaLabel.Text = sizeText + " · MKV " + audioTracks.Count + " 音轨 / " + subTracks.Count + " 字幕 · " + vname + " · 启动后转 MP4（" + (reencode ? "需重编码，较慢" : "直接复制，很快") + "）";
            statusLabel.ForeColor = muted;
            statusLabel.Text = "MKV 已识别：所有字幕轨都已列出；选某条字幕会在转换时烧录进画面（VRChat 不显示软字幕）。";
            UpdateApplyState();
        }

        void ShowUnsupported(string msg)
        {
            movieValid = false;
            needsConvert = false;
            mkvProbe = null; convertedPath = null; mkvSource = null;
            progress.Visible = false;
            pendingMoov = null; pendingOff = 0; pendingSize = 0;
            servedPath = null;
            audioCombo.Items.Clear(); audioCombo.Items.Add("默认"); audioCombo.SelectedIndex = 0; audioCombo.Enabled = false;
            subCombo.Items.Clear(); subCombo.Items.Add("默认"); subCombo.SelectedIndex = 0; subCombo.Enabled = false;
            metaLabel.ForeColor = Color.FromArgb(248, 113, 113);
            metaLabel.Text = msg;
            server.SetSource(null, null, 0, 0);
            applyBtn.Enabled = false;
            UpdatePlaceholder();
            statusLabel.ForeColor = Color.FromArgb(248, 113, 113);
            statusLabel.Text = msg;
        }

        void UpdateApplyState()
        {
            if (busy || needsConvert) { applyBtn.Enabled = false; return; }
            applyBtn.Enabled = movieValid && ((audioTracks.Count > 1) || (subTracks.Count > 0));
        }

        void ApplySelectionInternal(bool userAction)
        {
            if (moviePath == null || busy || !movieValid) return;
            if (needsConvert)
            {
                statusLabel.ForeColor = muted;
                statusLabel.Text = "已记录选择；点击底部开关启动服务时会先把 MKV 转换为 MP4。";
                return;
            }
            int a = audioTracks.Count > 1 ? Math.Max(0, audioCombo.SelectedIndex) : 0;
            int s = (subTracks.Count > 0 && subCombo.SelectedIndex > 0) ? subCombo.SelectedIndex - 1 : -1;
            int keepA = audioTracks.Count > 1 ? a : -1;
            bool needFilter = (audioTracks.Count > 1) || (s >= 0);
            try
            {
                if (!needFilter)
                {
                    pendingMoov = null; pendingOff = 0; pendingSize = 0;
                    servedPath = moviePath;
                    server.SetSource(moviePath, null, 0, 0);
                }
                else
                {
                    long moff;
                    byte[] moov = Mp4.BuildFilteredMoov(moviePath, keepA, s, out moff);
                    pendingMoov = moov; pendingOff = moff; pendingSize = moov.Length;
                    servedPath = moviePath;
                    server.SetSource(moviePath, moov, moff, moov.Length);
                }
                if (running)
                {
                    if (radminIp == "127.0.0.1")
                    {
                        UpdatePlaceholder();
                        statusLabel.ForeColor = Color.FromArgb(251, 191, 36);
                        statusLabel.Text = "配置已保存，但未检测到 Radmin IP（26.x）。连接 Radmin 后关闭再打开底部开关。";
                    }
                    else
                    {
                        UpdateLink(userAction);
                        statusLabel.ForeColor = Color.FromArgb(52, 211, 153);
                        statusLabel.Text = userAction ? "已应用配置并复制链接（地址不变，好友重新加载即可）。" : "服务已就绪，链接已生成并复制到剪贴板。";
                    }
                }
                else
                {
                    UpdatePlaceholder();
                    statusLabel.ForeColor = userAction ? Color.FromArgb(52, 211, 153) : muted;
                    statusLabel.Text = userAction ? "配置已应用，点击底部开关启动服务后生成链接。" : "配置完成，点击底部开关启动服务。";
                }
            }
            catch (Exception ex)
            {
                statusLabel.ForeColor = Color.FromArgb(248, 113, 113);
                statusLabel.Text = "配置失败：" + ex.Message;
            }
            UpdateApplyState();
        }

        void SetBusy(bool b, string msg)
        {
            pickBtn.Enabled = !b;
            copyBtn.Enabled = !b && currentUrl.Length > 0;
            openBtn.Enabled = !b && currentUrl.Length > 0;
            audioCombo.Enabled = !b && movieValid && audioTracks.Count > 1;
            subCombo.Enabled = !b && movieValid && subTracks.Count > 0;
            toggle.Enabled = !b;
            toggleLabel.ForeColor = !b ? text : Color.FromArgb(100, 108, 124);
            fwBtn.Enabled = !b && running;
            cancelBtn.Visible = b;
            cancelBtn.Enabled = b;
            UpdateApplyState();
            if (b && msg != null) { statusLabel.ForeColor = muted; statusLabel.Text = msg; }
        }

        void SetServed(string path)
        {
            servedPath = path;
            pendingMoov = null; pendingOff = 0; pendingSize = 0;
            server.SetSource(path, null, 0, 0);
        }

        void UpdateLink(bool copy)
        {
            if (!running || servedPath == null || server.Port <= 0) { UpdatePlaceholder(); return; }
            string name = Uri.EscapeDataString(Path.GetFileName(servedPath));
            currentUrl = "http://" + radminIp + ":" + server.Port + "/" + name;
            urlBox.ForeColor = Color.FromArgb(125, 220, 255);
            urlBox.Text = currentUrl;
            copyBtn.Enabled = true; openBtn.Enabled = true;
            if (copy) CopyUrl(false);
        }

        void UpdatePlaceholder()
        {
            currentUrl = "";
            urlBox.ForeColor = muted;
            if (!running) urlBox.Text = "服务未启动 · 点击底部开关启动";
            else if (!movieValid) urlBox.Text = "服务已启动 · 请选择 MP4 / MKV 影片";
            else if (radminIp == "127.0.0.1") urlBox.Text = "未检测到 Radmin IP（26.x），请连接后重启服务";
            else urlBox.Text = "正在生成链接…";
            copyBtn.Enabled = false; openBtn.Enabled = false;
        }

        void CopyUrl(bool notify)
        {
            if (currentUrl.Length == 0) return;
            for (int i = 0; i < 6; i++)
            {
                try
                {
                    Clipboard.SetText(currentUrl);
                    if (notify)
                    {
                        statusLabel.ForeColor = Color.FromArgb(52, 211, 153);
                        statusLabel.Text = "链接已复制到剪贴板，可以直接粘贴到 VRChat。";
                    }
                    break;
                }
                catch { Thread.Sleep(40); }
            }
        }

        void ApplyRadminLabels()
        {
            if (radminIp == "127.0.0.1")
            {
                ipLabel.Text = "Radmin IP: 未检测到";
                netLabel.Text = "未检测到 Radmin（26.x）"; netLabel.ForeColor = Color.FromArgb(251, 191, 36);
            }
            else
            {
                ipLabel.Text = "Radmin IP: " + radminIp;
                netLabel.Text = "访问范围: 本机 + 26.x"; netLabel.ForeColor = muted;
            }
        }

        void UpdatePill()
        {
            if (!running)
            {
                pillLabel.Text = "● 服务未启动";
                pillLabel.ForeColor = Color.FromArgb(148, 163, 184);
                pillLabel.BackColor = Color.FromArgb(30, 37, 52);
            }
            else if (radminIp == "127.0.0.1")
            {
                pillLabel.Text = "● 未连接 Radmin";
                pillLabel.ForeColor = Color.FromArgb(251, 191, 36);
                pillLabel.BackColor = Color.FromArgb(50, 40, 18);
            }
            else
            {
                pillLabel.Text = "● 服务运行中";
                pillLabel.ForeColor = Color.FromArgb(52, 211, 153);
                pillLabel.BackColor = Color.FromArgb(20, 46, 40);
            }
        }

        void StartServing()
        {
            radminIp = DetectRadminIp();
            ApplyRadminLabels();
            try { server.Start(); }
            catch (Exception ex)
            {
                running = false;
                suppressToggle = true; toggle.Checked = false; suppressToggle = false;
                UpdatePill();
                statusLabel.ForeColor = Color.FromArgb(248, 113, 113);
                statusLabel.Text = "端口启动失败：" + ex.Message;
                return;
            }
            running = true;
            portLabel.Text = "端口: " + server.Port;
            if (!busy) SetBusy(false, null);
            UpdatePill();
            if (!movieValid)
            {
                server.SetSource(null, null, 0, 0);
                UpdatePlaceholder();
                statusLabel.ForeColor = muted;
                statusLabel.Text = "服务已启动，请选择 MP4 或 MKV 影片。";
            }
            else
            {
                ApplySelectionInternal(false);
            }
        }

        string FormatDuration(double sec)
        {
            if (sec <= 0) return "未知";
            int s = (int)Math.Round(sec);
            int h = s / 3600, m = (s % 3600) / 60;
            return h > 0 ? h + " 小时 " + m + " 分钟" : Math.Max(1, m) + " 分钟";
        }

        static void DeleteWithRetry(string path)
        {
            for (int i = 0; i < 10; i++)
            {
                try { if (File.Exists(path)) File.Delete(path); return; }
                catch { Thread.Sleep(300); }
            }
        }

        void CancelConversion()
        {
            if (!busy || convCts == null) return;
            try { convCts.Cancel(); } catch { }
            cancelBtn.Enabled = false;
            statusLabel.ForeColor = Color.FromArgb(251, 191, 36);
            statusLabel.Text = "正在取消转换（终止 FFmpeg 并清理临时文件）…";
        }

        void StartConversionFlow(ProbeTrack burn)
        {
            if (busy || !needsConvert || mkvSource == null || mkvProbe == null) return;
            ProbeTrack video = null;
            int audN = 0, subN = 0;
            foreach (ProbeTrack st in mkvProbe.Streams)
            {
                if (st.Type == "video" && !st.AttachedPic && video == null) video = st;
                else if (st.Type == "audio") audN++;
                else if (st.Type == "subtitle") subN++;
            }
            bool reencode = Ffmpeg.VideoNeedsReencode(video) || burn != null;
            FileInfo fi = new FileInfo(mkvSource);
            double minutes = Ffmpeg.EstimateMinutes(mkvProbe, video, reencode, fi.Length);
            string estText = Ffmpeg.FormatMinutes(minutes);
            string resText = video != null && video.Width > 0 ? video.Width + "×" + video.Height : "未知分辨率";
            string vcodec = video != null ? (video.Codec ?? "").ToUpperInvariant() : "?";
            if (video != null && !string.IsNullOrEmpty(video.PixFmt) && video.PixFmt.Contains("10")) vcodec += " 10-bit";
            string line1 = "视频：" + vcodec + " · " + resText + " · 片长 " + FormatDuration(mkvProbe.Duration) + "  ·  " + audN + " 条音轨、" + subN + " 条字幕";
            string line2;
            if (burn != null)
            {
                string bname = string.IsNullOrEmpty(burn.Title) ? Ffmpeg.Lang3(burn.Lang) : burn.Title;
                line2 = "音轨全保留为 AAC 立体声；字幕「" + bname + "」烧录进画面。";
            }
            else
            {
                line2 = "音轨全保留为 AAC 立体声；不烧录字幕（VRChat 不显示软字幕）。";
            }
            double outGb = fi.Length / 1073741824.0 * 0.55;
            string note = (reencode ? "视频需重编码" : "视频直接复制") + "，输出约 " + outGb.ToString("0.0") + " GB，写入源视频同目录。\n开始后其他按钮会变灰锁定，可随时点右上角「取消转换」中止并清理临时文件。";
            if (autoConfirm)
            {
                BeginConversion(burn);
                return;
            }
            using (ConvertConfirmDialog dlg = new ConvertConfirmDialog(Path.GetFileName(mkvSource), new string[] { line1, line2 }, estText, note))
            {
                DialogResult r = dlg.ShowDialog(this);
                if (r == DialogResult.OK && dlg.Confirmed)
                {
                    BeginConversion(burn);
                }
                else
                {
                    suppressToggle = true; toggle.Checked = false; suppressToggle = false;
                    statusLabel.ForeColor = muted;
                    statusLabel.Text = "已取消，未开始转换。点击底部开关可重新确认并开始。";
                }
            }
        }

        void BeginConversion(ProbeTrack burn)
        {
            if (busy || !needsConvert || mkvSource == null) return;
            string src = mkvSource;
            string dst = convertedPath ?? MkvCachePath(src, burn != null ? burn.Index : -1);
            ProbeInfo info = mkvProbe;
            int selA = audioCombo.SelectedIndex;
            int passS = burn != null ? -1 : 0;
            int audN = 0;
            ProbeTrack video = null;
            foreach (ProbeTrack st in info.Streams)
            {
                if (st.Type == "video" && !st.AttachedPic && video == null) video = st;
                else if (st.Type == "audio") audN++;
            }
            bool reencode = Ffmpeg.VideoNeedsReencode(video) || burn != null;
            double durSec = info.Duration;
            convCts = new CancellationTokenSource();
            CancellationToken token = convCts.Token;
            convStart = DateTime.Now;
            busy = true;
            string burnLabel = burn == null ? "不烧录字幕" : "烧录字幕「" + (string.IsNullOrEmpty(burn.Title) ? Ffmpeg.Lang3(burn.Lang) : burn.Title) + "」";
            SetBusy(true, "正在把 MKV 转为 MP4，请稍候（其他按钮已锁定，可用右上角「取消转换」中止）…");
            progress.Visible = true; progress.Value = 0;
            cancelBtn.Visible = true; cancelBtn.Enabled = true;
            statusLabel.ForeColor = Color.FromArgb(125, 220, 255);
            statusLabel.Text = "MKV → MP4 准备中：" + mkvNote + " · " + burnLabel;
            Thread t = new Thread(delegate()
            {
                string tmp = dst + ".part.mp4";
                try
                {
                    DeleteWithRetry(tmp);
                    string note;
                    int lastPct = -1;
                    Ffmpeg.ConvertToMp4(src, tmp, info, burn, delegate(int pct)
                    {
                        if (token.IsCancellationRequested) return;
                        if (pct == lastPct) return;
                        lastPct = pct;
                        try
                        {
                            BeginInvoke((Action)delegate
                            {
                                if (!busy || token.IsCancellationRequested) return;
                                progress.Visible = true; progress.Value = Math.Max(0, Math.Min(100, pct));
                                statusLabel.ForeColor = Color.FromArgb(125, 220, 255);
                                statusLabel.Text = "正在转换 MKV → MP4 " + pct + "%  ·  " + audN + " 条音轨 · " + burnLabel;
                            });
                        }
                        catch { }
                    }, token, out note);
                    if (token.IsCancellationRequested) throw new OperationCanceledException();
                    try { if (File.Exists(dst)) File.Delete(dst); } catch { }
                    File.Move(tmp, dst);
                    double elapsed = (DateTime.Now - convStart).TotalSeconds;
                    if (reencode) Ffmpeg.UpdateSpeedFactor(durSec, elapsed, video);
                    BeginInvoke((Action)delegate
                    {
                        busy = false;
                        if (convCts != null) { convCts.Dispose(); convCts = null; }
                        progress.Visible = false;
                        needsConvert = false;
                        convertedPath = dst;
                        mkvNote = note;
                        burnSubTrack = burn;
                        LoadMp4(dst, selA, passS, true, false);
                        if (burn != null)
                        {
                            string bname = string.IsNullOrEmpty(burn.Title) ? Ffmpeg.Lang3(burn.Lang) : burn.Title;
                            metaLabel.Text += "  ·  已烧录字幕「" + bname + "」";
                        }
                        SetBusy(false, null);
                        statusLabel.ForeColor = Color.FromArgb(52, 211, 153);
                        statusLabel.Text = "转换完成（" + note + "，用时 " + Ffmpeg.FormatMinutes(elapsed / 60.0).Replace("约 ", "") + "），正在启动服务…";
                        StartServing();
                    });
                }
                catch (OperationCanceledException)
                {
                    DeleteWithRetry(tmp);
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            busy = false;
                            if (convCts != null) { convCts.Dispose(); convCts = null; }
                            progress.Visible = false;
                            server.Stop();
                            running = false;
                            portLabel.Text = "端口: -";
                            suppressToggle = true; toggle.Checked = false; suppressToggle = false;
                            SetBusy(false, null);
                            UpdatePill();
                            UpdatePlaceholder();
                            statusLabel.ForeColor = Color.FromArgb(251, 191, 36);
                            statusLabel.Text = "已取消转换，服务已关闭；未完成的临时文件已删除。";
                        });
                    }
                    catch { }
                }
                catch (Exception ex)
                {
                    DeleteWithRetry(tmp);
                    try
                    {
                        BeginInvoke((Action)delegate
                        {
                            busy = false;
                            if (convCts != null) { convCts.Dispose(); convCts = null; }
                            progress.Visible = false;
                            SetBusy(false, null);
                            server.Stop();
                            running = false;
                            portLabel.Text = "端口: -";
                            suppressToggle = true; toggle.Checked = false; suppressToggle = false;
                            UpdatePill();
                            UpdatePlaceholder();
                            statusLabel.ForeColor = Color.FromArgb(248, 113, 113);
                            statusLabel.Text = "转换失败：" + ex.Message;
                        });
                    }
                    catch { }
                }
            });
            t.IsBackground = true;
            t.Start();
        }

        void SetRunning(bool on)
        {
            if (busy) return;
            if (on == running)
            {
                if (toggle.Checked != running) { suppressToggle = true; toggle.Checked = running; suppressToggle = false; }
                return;
            }
            if (on)
            {
                if (needsConvert)
                {
                    if (mkvSource == null) return;
                    int selS = subCombo.SelectedIndex;
                    ProbeTrack burn = (selS > 0 && selS - 1 < mkvSubs.Count) ? mkvSubs[selS - 1] : null;
                    string dst = MkvCachePath(mkvSource, burn != null ? burn.Index : -1);
                    convertedPath = dst;
                    if (CacheValid(mkvSource, dst))
                    {
                        int selA = audioCombo.SelectedIndex;
                        needsConvert = false;
                        burnSubTrack = burn;
                        LoadMp4(dst, selA, burn != null ? -1 : 0, true, true);
                        StartServing();
                        return;
                    }
                    StartConversionFlow(burn);
                    return;
                }
                StartServing();
                return;
            }
            server.Stop();
            running = false;
            portLabel.Text = "端口: -";
            SetBusy(false, null);
            UpdatePill();
            UpdatePlaceholder();
            statusLabel.ForeColor = muted;
            statusLabel.Text = "服务已停止，旧链接已失效。";
        }

        static string DetectRadminIp()
        {
            try
            {
                foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (ni.OperationalStatus != OperationalStatus.Up) continue;
                    foreach (UnicastIPAddressInformation ua in ni.GetIPProperties().UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily == AddressFamily.InterNetwork)
                        {
                            string ip = ua.Address.ToString();
                            if (ip.StartsWith("26.")) return ip;
                        }
                    }
                }
            }
            catch { }
            return "127.0.0.1";
        }

        void OpenFirewall()
        {
            if (!running || server.Port <= 0)
            {
                statusLabel.ForeColor = Color.FromArgb(251, 191, 36);
                statusLabel.Text = "请先点击底部开关启动服务，再放行防火墙。";
                return;
            }
            try
            {
                System.Diagnostics.ProcessStartInfo psi = new System.Diagnostics.ProcessStartInfo("netsh",
                    "advfirewall firewall add rule name=\"MovieShare\" dir=in action=allow protocol=TCP localport=" + server.Port);
                psi.UseShellExecute = true;
                psi.Verb = "runas";
                psi.WindowStyle = System.Diagnostics.ProcessWindowStyle.Hidden;
                System.Diagnostics.Process.Start(psi);
                statusLabel.ForeColor = muted;
                statusLabel.Text = "已请求管理员权限添加防火墙规则（端口 " + server.Port + "）。";
            }
            catch
            {
                statusLabel.ForeColor = Color.FromArgb(248, 113, 113);
                statusLabel.Text = "未获得管理员权限，防火墙规则未添加。";
            }
        }
    }
}
