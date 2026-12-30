// GhostMpServer: local replay-powered ghost opponent service for osu!mania.
// No network access, no osu! API key, no UID, no database writes.
// Build (Windows .NET Framework 4.x):
//   csc.exe /nologo /target:winexe /optimize+ /r:SharpCompress.dll ... /out:GhostMpServer.exe Program.cs
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using SharpCompress.Compressors.LZMA;

namespace ManiaGhostMp
{
    internal sealed class ScoreRecord
    {
        public string BeatmapMd5;
        public string BeatmapGroupMd5;
        public string Player;
        public string ReplayMd5;
        public int Count300;
        public int Count100;
        public int Count50;
        public int CountGeki;
        public int CountKatu;
        public int CountMiss;
        public int Score;
        public int MaxCombo;
        public bool PerfectCombo;
        public int Mods;
        public long ReplayTicks;
        public long PlayedAtMs;
        public long OnlineScoreId;
        public int Notes;
        public double Accuracy;
        public string PlayedAtIso;
        public string ModsName;
    }

    internal sealed class Snapshot
    {
        public string DbPath;
        public long Length;
        public DateTime ModifiedUtc;
        public int Version;
        public int GroupCount;
        public int ManiaScoreCount;
        public int AllScoreCount;
        public DateTime LoadedAtUtc;
        public Dictionary<string, List<ScoreRecord>> ByMd5;
    }

    internal sealed class BeatmapNote
    {
        public double Time;
        public double EndTime;
        public int Lane;
        public bool IsHold;
    }

    internal sealed class OsuBeatmap
    {
        public string Md5;
        public string FilePath;
        public int KeyCount;
        public double OverallDifficulty;
        public List<BeatmapNote> Notes;
    }

    internal sealed class GhostCurve
    {
        public string CurveType;
        public List<int> ScoreCurve;
        public List<double> AccuracyCurve;
        public double SimulatedFinalAccuracy;
    }

    internal sealed class GhostItem
    {
        public ScoreRecord Record;
        public GhostCurve Curve;
    }

    internal sealed class JudgementEvent
    {
        public double Time;
        public double NoteTime;
        public int Lane;
        public int Grade;
    }

    internal sealed class HitWindows
    {
        public double Perfect;
        public double Great;
        public double Good;
        public double Ok;
        public double Meh;
        public double Miss;

        public static HitWindows FromOd(double od)
        {
            HitWindows w = new HitWindows();
            w.Perfect = 16.5;
            w.Great = 64.5 - 3.0 * od;
            w.Good = 97.5 - 3.0 * od;
            w.Ok = 127.5 - 3.0 * od;
            w.Meh = 151.5 - 3.0 * od;
            w.Miss = 188.5 - 3.0 * od;
            return w;
        }
    }

    internal static class Program
    {
        private const string ServerVersion = "1.0.0";
        private const long UnixEpochTicks = 621355968000000000L;
        private const int TargetPracticeMod = 8388608;
        private const int PlayableMods = 1;

        private static readonly object DbLock = new object();
        private static readonly object LogLock = new object();

        private static string _baseDir;
        private static string _configPath;
        private static string _logPath;
        private static string _configOsuDir = "";
        private static string _argOsuDir = "";
        private static int _port = 24052;
        private static int _argPort;

        private static Snapshot _snapshot;
        private static readonly Dictionary<string, OsuBeatmap> BeatmapCache = new Dictionary<string, OsuBeatmap>(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, GhostCurve> CurveCache = new Dictionary<string, GhostCurve>(StringComparer.OrdinalIgnoreCase);
        private static readonly object GhostCacheLock = new object();
        private static string _lastError = "";
        private static string _lastLoggedError = "";
        private static DateTime _lastErrorLogUtc = DateTime.MinValue;
        private static DateTime _lastDetectAttemptUtc = DateTime.MinValue;
        private static string _lastDetectedOsuDir = "";

        private static int Main(string[] args)
        {
            _baseDir = AppDomain.CurrentDomain.BaseDirectory;
            _configPath = Path.Combine(_baseDir, "config.ini");
            _logPath = Path.Combine(_baseDir, "ghost-server.log");

            string configOverride = null;
            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i] ?? "";
                if (arg == "--osu-dir" && i + 1 < args.Length)
                {
                    _argOsuDir = Unquote(args[++i]);
                }
                else if (arg == "--port" && i + 1 < args.Length)
                {
                    int.TryParse(args[++i], out _argPort);
                }
                else if (arg == "--config" && i + 1 < args.Length)
                {
                    configOverride = args[++i];
                }
            }
            if (!string.IsNullOrEmpty(configOverride)) _configPath = configOverride;

            LoadConfig();
            if (!string.IsNullOrEmpty(_argOsuDir)) _configOsuDir = _argOsuDir;
            if (_argPort > 0) _port = _argPort;
            NormalizeOsuDir();

            RotateLogIfNeeded();
            Log("starting GhostMpServer " + ServerVersion + " on 127.0.0.1:" + _port +
                ", osuDir=" + (_configOsuDir.Length > 0 ? _configOsuDir : "(auto-detect running osu!)"));

            TcpListener listener = null;
            try
            {
                listener = new TcpListener(IPAddress.Loopback, _port);
                listener.Start();
                Log("listening");
            }
            catch (Exception ex)
            {
                Log("failed to listen: " + ex.Message);
                Environment.ExitCode = 1;
                return 1;
            }

            while (true)
            {
                try
                {
                    TcpClient client = listener.AcceptTcpClient();
                    ThreadPool.QueueUserWorkItem(HandleClient, client);
                }
                catch (Exception ex)
                {
                    Log("accept failed: " + ex.Message);
                    Thread.Sleep(250);
                }
            }
        }

        private static void LoadConfig()
        {
            if (!File.Exists(_configPath)) return;
            try
            {
                foreach (string rawLine in File.ReadAllLines(_configPath))
                {
                    string line = (rawLine ?? "").Trim();
                    if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal) || line.StartsWith(";", StringComparison.Ordinal)) continue;
                    int eq = line.IndexOf('=');
                    if (eq <= 0) continue;
                    string key = line.Substring(0, eq).Trim().ToLowerInvariant();
                    string value = Unquote(line.Substring(eq + 1).Trim());
                    if (key == "osudir")
                    {
                        if (string.Equals(value, "auto", StringComparison.OrdinalIgnoreCase)) value = "";
                        _configOsuDir = value;
                    }
                    else if (key == "port")
                    {
                        int parsed;
                        if (int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed) && parsed > 0 && parsed < 65536)
                            _port = parsed;
                    }
                }
            }
            catch (Exception ex)
            {
                Log("config read failed: " + ex.Message);
            }
        }

        private static void NormalizeOsuDir()
        {
            _configOsuDir = Unquote(_configOsuDir ?? "").Trim();
            if (_configOsuDir.EndsWith("scores.db", StringComparison.OrdinalIgnoreCase))
                _configOsuDir = Path.GetDirectoryName(_configOsuDir) ?? "";
        }

        private static string Unquote(string value)
        {
            string v = (value ?? "").Trim();
            if (v.Length >= 2 && v[0] == '"' && v[v.Length - 1] == '"')
                v = v.Substring(1, v.Length - 2).Replace("\\\"", "\"");
            return v;
        }

        private static void RotateLogIfNeeded()
        {
            try
            {
                FileInfo fi = new FileInfo(_logPath);
                if (fi.Exists && fi.Length > 2 * 1024 * 1024)
                {
                    string old = _logPath + ".old";
                    if (File.Exists(old)) File.Delete(old);
                    File.Move(_logPath, old);
                }
            }
            catch { }
        }

        private static void Log(string message)
        {
            lock (LogLock)
            {
                try
                {
                    string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + message + Environment.NewLine;
                    File.AppendAllText(_logPath, line, new UTF8Encoding(false));
                }
                catch { }
            }
        }

        private static void LogErrorThrottled(string message)
        {
            DateTime now = DateTime.UtcNow;
            if (message == _lastLoggedError && (now - _lastErrorLogUtc).TotalSeconds < 10) return;
            _lastLoggedError = message;
            _lastErrorLogUtc = now;
            Log("database error: " + message);
        }

        private static string DetectOsuDir()
        {
            try
            {
                Process[] processes = Process.GetProcessesByName("osu!");
                foreach (Process p in processes)
                {
                    try
                    {
                        string exe = p.MainModule != null ? p.MainModule.FileName : "";
                        string dir = string.IsNullOrEmpty(exe) ? "" : Path.GetDirectoryName(exe);
                        if (!string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir, "scores.db"))) return dir;
                    }
                    catch { }
                    finally { p.Dispose(); }
                }
            }
            catch (Exception ex)
            {
                LogErrorThrottled("osu! auto-detect failed: " + ex.Message);
            }
            return "";
        }

        private static string ResolveOsuDir()
        {
            if (!string.IsNullOrEmpty(_configOsuDir))
            {
                string db = Path.Combine(_configOsuDir, "scores.db");
                if (File.Exists(db)) return _configOsuDir;
            }

            // If osu! is not running yet, retry auto-detection at most once per second.
            // Reuse the last successful auto-detection. Returning "" here when a
            // second request arrives within the throttle window made that request
            // see an empty score list (ghosts appeared, then vanished).
            if (!string.IsNullOrEmpty(_lastDetectedOsuDir) &&
                File.Exists(Path.Combine(_lastDetectedOsuDir, "scores.db")))
                return _lastDetectedOsuDir;

            if ((DateTime.UtcNow - _lastDetectAttemptUtc).TotalMilliseconds < 1000 && string.IsNullOrEmpty(_configOsuDir))
                return "";
            _lastDetectAttemptUtc = DateTime.UtcNow;
            string detected = DetectOsuDir();
            if (!string.IsNullOrEmpty(detected))
            {
                _lastDetectedOsuDir = detected;
                Log("auto-detected osu! folder: " + detected);
                return detected;
            }
            return "";
        }

        private static byte[] ReadAllBytesShared(string path)
        {
            using (FileStream fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (MemoryStream ms = new MemoryStream())
            {
                byte[] buffer = new byte[65536];
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0) ms.Write(buffer, 0, read);
                return ms.ToArray();
            }
        }

        private static ulong ReadUleb128(BinaryReader reader)
        {
            ulong result = 0;
            int shift = 0;
            while (true)
            {
                byte b = reader.ReadByte();
                if (shift > 63) throw new InvalidDataException("invalid ULEB128 length");
                result |= ((ulong)(b & 0x7F)) << shift;
                if ((b & 0x80) == 0) break;
                shift += 7;
            }
            return result;
        }

        private static string ReadOsuString(BinaryReader reader)
        {
            byte marker = reader.ReadByte();
            if (marker == 0) return "";
            if (marker != 0x0B) throw new InvalidDataException("invalid osu! string marker " + marker);
            ulong length = ReadUleb128(reader);
            if (length > int.MaxValue || length > (ulong)(reader.BaseStream.Length - reader.BaseStream.Position))
                throw new InvalidDataException("invalid osu! string length");
            byte[] bytes = reader.ReadBytes((int)length);
            return Encoding.UTF8.GetString(bytes);
        }

        private static string ModsToName(int modsValue)
        {
            uint mods = unchecked((uint)modsValue);
            if (mods == 0) return "NM";
            List<string> names = new List<string>();
            bool nc = (mods & 512u) != 0;
            bool dt = (mods & 64u) != 0;
            bool pf = (mods & 16384u) != 0;
            bool sd = (mods & 32u) != 0;
            if ((mods & 1u) != 0) names.Add("NF");
            if ((mods & 2u) != 0) names.Add("EZ");
            if ((mods & 8u) != 0) names.Add("HD");
            if ((mods & 16u) != 0) names.Add("HR");
            if (sd && !pf) names.Add("SD");
            if (nc) names.Add("NC");
            else if (dt) names.Add("DT");
            if ((mods & 256u) != 0) names.Add("HT");
            if ((mods & 1024u) != 0) names.Add("FL");
            if ((mods & 4096u) != 0) names.Add("SO");
            if ((mods & 8192u) != 0) names.Add("AP");
            if (pf) names.Add("PF");
            if ((mods & 536870912u) != 0) names.Add("V2");
            if ((mods & 1073741824u) != 0) names.Add("MR");
            if ((mods & 32768u) != 0) names.Add("4K");
            if ((mods & 65536u) != 0) names.Add("5K");
            if ((mods & 131072u) != 0) names.Add("6K");
            if ((mods & 262144u) != 0) names.Add("7K");
            if ((mods & 524288u) != 0) names.Add("8K");
            if ((mods & 16777216u) != 0) names.Add("9K");
            if ((mods & 67108864u) != 0) names.Add("1K");
            if ((mods & 268435456u) != 0) names.Add("2K");
            if ((mods & 134217728u) != 0) names.Add("3K");
            return names.Count == 0 ? "NM" : string.Join(" ", names.ToArray());
        }

        private static string IsoFromTicks(long ticks)
        {
            try
            {
                if (ticks < DateTime.MinValue.Ticks || ticks > DateTime.MaxValue.Ticks) return "";
                DateTime dt = new DateTime(ticks, DateTimeKind.Utc);
                return dt.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
            }
            catch { return ""; }
        }

        private static Snapshot LoadSnapshot(string dbPath)
        {
            FileInfo fi = new FileInfo(dbPath);
            byte[] bytes = ReadAllBytesShared(dbPath);
            Snapshot result = new Snapshot();
            result.DbPath = dbPath;
            result.Length = fi.Length;
            result.ModifiedUtc = fi.LastWriteTimeUtc;
            result.LoadedAtUtc = DateTime.UtcNow;
            result.ByMd5 = new Dictionary<string, List<ScoreRecord>>(StringComparer.OrdinalIgnoreCase);

            using (BinaryReader reader = new BinaryReader(new MemoryStream(bytes), Encoding.UTF8))
            {
                result.Version = reader.ReadInt32();
                if (result.Version < 20250107)
                    throw new NotSupportedException("Unsupported scores.db version " + result.Version + " (need 20250107 or newer).");
                int groupCount = reader.ReadInt32();
                if (groupCount < 0) throw new InvalidDataException("negative beatmap group count");
                result.GroupCount = groupCount;

                for (int g = 0; g < groupCount; g++)
                {
                    string groupMd5 = ReadOsuString(reader);
                    int scoreCount = reader.ReadInt32();
                    if (scoreCount < 0) throw new InvalidDataException("negative score count");

                    for (int s = 0; s < scoreCount; s++)
                    {
                        int gameplayMode = reader.ReadByte();
                        int scoreVersion = reader.ReadInt32();
                        string beatmapMd5 = ReadOsuString(reader);
                        string player = ReadOsuString(reader);
                        string replayMd5 = ReadOsuString(reader);
                        int c300 = reader.ReadUInt16();
                        int c100 = reader.ReadUInt16();
                        int c50 = reader.ReadUInt16();
                        int cGeki = reader.ReadUInt16();
                        int cKatu = reader.ReadUInt16();
                        int cMiss = reader.ReadUInt16();
                        int totalScore = reader.ReadInt32();
                        int maxCombo = reader.ReadUInt16();
                        bool perfectCombo = reader.ReadBoolean();
                        int mods = reader.ReadInt32();
                        ReadOsuString(reader); // reserved empty string
                        long replayTicks = reader.ReadInt64();
                        reader.ReadInt32(); // reserved int32, normally -1
                        long onlineScoreId = reader.ReadInt64();
                        if ((mods & TargetPracticeMod) != 0) reader.ReadDouble();

                        result.AllScoreCount++;
                        if (gameplayMode != 3) continue; // mania only

                        ScoreRecord rec = new ScoreRecord();
                        rec.BeatmapMd5 = (beatmapMd5 ?? "").Trim().ToLowerInvariant();
                        rec.BeatmapGroupMd5 = (groupMd5 ?? "").Trim().ToLowerInvariant();
                        rec.Player = player ?? "";
                        rec.ReplayMd5 = replayMd5 ?? "";
                        rec.Count300 = c300;
                        rec.Count100 = c100;
                        rec.Count50 = c50;
                        rec.CountGeki = cGeki;
                        rec.CountKatu = cKatu;
                        rec.CountMiss = cMiss;
                        rec.Score = totalScore;
                        rec.MaxCombo = maxCombo;
                        rec.PerfectCombo = perfectCombo;
                        rec.Mods = mods;
                        rec.ReplayTicks = replayTicks;
                        rec.OnlineScoreId = onlineScoreId;
                        rec.Notes = c300 + c100 + c50 + cGeki + cKatu + cMiss;
                        if (replayTicks > UnixEpochTicks) rec.PlayedAtMs = (replayTicks - UnixEpochTicks) / 10000L;
                        rec.PlayedAtIso = IsoFromTicks(replayTicks);
                        rec.ModsName = ModsToName(mods);
                        int judged = rec.Notes;
                        if (judged > 0)
                        {
                            // Same accuracy convention as osu!stable/tosu: ScoreV1 treats
                            // MAX (geki) and 300 as equal; ScoreV2 gives MAX a 305 weight.
                            double perfectWeight = (mods & 536870912) != 0 ? 305.0 : 300.0;
                            double weighted = perfectWeight * cGeki + 300.0 * c300 + 200.0 * cKatu + 100.0 * c100 + 50.0 * c50;
                            rec.Accuracy = weighted / (perfectWeight * judged) * 100.0;
                        }
                        else rec.Accuracy = 0.0;

                        string key = rec.BeatmapMd5.Length > 0 ? rec.BeatmapMd5 : rec.BeatmapGroupMd5;
                        List<ScoreRecord> list;
                        if (!result.ByMd5.TryGetValue(key, out list))
                        {
                            list = new List<ScoreRecord>();
                            result.ByMd5[key] = list;
                        }
                        list.Add(rec);
                        result.ManiaScoreCount++;
                    }
                }
            }
            return result;
        }

        private static void EnsureSnapshotLocked()
        {
            string dir = ResolveOsuDir();
            if (string.IsNullOrEmpty(dir))
                throw new FileNotFoundException("scores.db not found. Set osuDir in server/config.ini or start osu!.");
            string dbPath = Path.Combine(dir, "scores.db");
            FileInfo fi = new FileInfo(dbPath);
            if (!fi.Exists) throw new FileNotFoundException("scores.db not found: " + dbPath);

            if (_snapshot != null && string.Equals(_snapshot.DbPath, dbPath, StringComparison.OrdinalIgnoreCase) &&
                _snapshot.Length == fi.Length && _snapshot.ModifiedUtc == fi.LastWriteTimeUtc)
            {
                _lastError = "";
                return;
            }

            try
            {
                Snapshot next = LoadSnapshot(dbPath);
                _snapshot = next;
                _lastError = "";
                Log("loaded " + next.ManiaScoreCount + " mania scores (" + next.AllScoreCount + " total) from " +
                    next.GroupCount + " groups, version " + next.Version + ", " + dbPath);
            }
            catch (Exception ex)
            {
                _lastError = ex.Message;
                LogErrorThrottled(ex.Message);
                throw;
            }
        }

        private static string JsonString(string value)
        {
            if (value == null) return "null";
            StringBuilder sb = new StringBuilder(value.Length + 2);
            sb.Append('"');
            foreach (char c in value)
            {
                switch (c)
                {
                    case '"': sb.Append("\\\""); break;
                    case '\\': sb.Append("\\\\"); break;
                    case '\b': sb.Append("\\b"); break;
                    case '\f': sb.Append("\\f"); break;
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < 32) sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        else sb.Append(c);
                        break;
                }
            }
            sb.Append('"');
            return sb.ToString();
        }

        private static string ErrorJson(string message)
        {
            return "{\"ok\":false,\"error\":" + JsonString(message ?? "unknown error") + "}";
        }

        private static string ScoreJson(ScoreRecord r)
        {
            StringBuilder sb = new StringBuilder(512);
            sb.Append('{');
            sb.Append("\"beatmapMd5\":").Append(JsonString(r.BeatmapMd5));
            sb.Append(",\"player\":").Append(JsonString(r.Player));
            sb.Append(",\"score\":").Append(r.Score.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"accuracy\":").Append(Math.Round(r.Accuracy, 2).ToString("0.00", CultureInfo.InvariantCulture));
            sb.Append(",\"maxCombo\":").Append(r.MaxCombo.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"notes\":").Append(r.Notes.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"mods\":").Append(r.Mods.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"modsName\":").Append(JsonString(r.ModsName));
            sb.Append(",\"playedAt\":").Append(JsonString(r.PlayedAtIso));
            sb.Append(",\"playedAtMs\":").Append(r.PlayedAtMs.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"onlineScoreId\":").Append(JsonString(r.OnlineScoreId.ToString(CultureInfo.InvariantCulture)));
            sb.Append(",\"perfectCombo\":").Append(r.PerfectCombo ? "true" : "false");
            sb.Append(",\"hits\":{");
            sb.Append("\"geki\":").Append(r.CountGeki.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"300\":").Append(r.Count300.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"katu\":").Append(r.CountKatu.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"100\":").Append(r.Count100.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"50\":").Append(r.Count50.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"0\":").Append(r.CountMiss.ToString(CultureInfo.InvariantCulture));
            sb.Append("}}");
            return sb.ToString();
        }

        private static int CompareScores(ScoreRecord a, ScoreRecord b)
        {
            int byScore = b.Score.CompareTo(a.Score);
            if (byScore != 0) return byScore;
            return b.PlayedAtMs.CompareTo(a.PlayedAtMs);
        }

        private static Dictionary<string, string> ParseQuery(string query)
        {
            Dictionary<string, string> result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(query)) return result;
            foreach (string pair in query.Split('&'))
            {
                if (pair.Length == 0) continue;
                int eq = pair.IndexOf('=');
                string rawKey = eq >= 0 ? pair.Substring(0, eq) : pair;
                string rawValue = eq >= 0 ? pair.Substring(eq + 1) : "";
                try
                {
                    string key = Uri.UnescapeDataString(rawKey.Replace('+', ' '));
                    string value = Uri.UnescapeDataString(rawValue.Replace('+', ' '));
                    result[key] = value;
                }
                catch { }
            }
            return result;
        }

        private static bool IsMd5Hex(string value)
        {
            if (value == null || value.Length != 32) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) return false;
            }
            return true;
        }

        private static OsuBeatmap GetOsuBeatmap(string osuDir, string osuFileRelative, string md5)
        {
            string cacheKey = osuDir + "|" + osuFileRelative;
            lock (GhostCacheLock)
            {
                OsuBeatmap cached;
                if (BeatmapCache.TryGetValue(cacheKey, out cached) &&
                    string.Equals(cached.Md5, md5, StringComparison.OrdinalIgnoreCase))
                    return cached;
            }

            string songsRoot = Path.GetFullPath(Path.Combine(osuDir, "Songs"));
            string relative = (osuFileRelative ?? "").Replace('/', Path.DirectorySeparatorChar).Trim();
            if (relative.Length == 0) throw new InvalidOperationException("missing osuFile");
            string fullPath = Path.IsPathRooted(relative) ? Path.GetFullPath(relative) : Path.GetFullPath(Path.Combine(songsRoot, relative));
            string songsPrefix = songsRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!fullPath.StartsWith(songsPrefix, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("osuFile must be inside the osu! Songs folder");
            if (!File.Exists(fullPath)) throw new FileNotFoundException("beatmap file not found: " + fullPath);

            byte[] fileBytes = ReadAllBytesShared(fullPath);
            string actualMd5;
            using (MD5 md5Algo = MD5.Create())
            {
                actualMd5 = BitConverter.ToString(md5Algo.ComputeHash(fileBytes)).Replace("-", "").ToLowerInvariant();
            }
            if (!string.Equals(actualMd5, md5, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("beatmap file MD5 does not match current map");

            OsuBeatmap map = new OsuBeatmap();
            map.Md5 = actualMd5;
            map.FilePath = fullPath;
            map.OverallDifficulty = 5.0;
            map.Notes = new List<BeatmapNote>();
            int keyCount = 0;
            int mode = -1;
            bool inDifficulty = false;
            bool inHitObjects = false;
            bool inGeneral = false;
            using (StreamReader reader = new StreamReader(new MemoryStream(fileBytes), Encoding.UTF8, true))
            {
                string rawLine;
                while ((rawLine = reader.ReadLine()) != null)
                {
                    string line = rawLine.Trim();
                    if (line.Length == 0) continue;
                    if (line[0] == '[')
                    {
                        inGeneral = line == "[General]";
                        inDifficulty = line == "[Difficulty]";
                        inHitObjects = line == "[HitObjects]";
                        continue;
                    }
                    if (inGeneral)
                    {
                        if (line.StartsWith("Mode:", StringComparison.OrdinalIgnoreCase))
                        {
                            int.TryParse(line.Substring(5).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out mode);
                        }
                        continue;
                    }
                    if (inDifficulty)
                    {
                        if (line.StartsWith("CircleSize:", StringComparison.OrdinalIgnoreCase))
                        {
                            double cs;
                            if (double.TryParse(line.Substring(11).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out cs))
                                keyCount = (int)Math.Round(cs);
                        }
                        else if (line.StartsWith("OverallDifficulty:", StringComparison.OrdinalIgnoreCase))
                        {
                            double od;
                            if (double.TryParse(line.Substring(18).Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out od))
                                map.OverallDifficulty = od;
                        }
                        continue;
                    }
                    if (!inHitObjects) continue;

                    string[] parts = line.Split(',');
                    if (parts.Length < 4) continue;
                    int x, time, type;
                    if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out x)) continue;
                    if (!int.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out time)) continue;
                    if (!int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out type)) continue;
                    int endTime = time;
                    if ((type & 128) != 0 && parts.Length >= 6)
                    {
                        string endPart = parts[5];
                        int colon = endPart.IndexOf(':');
                        if (colon >= 0) endPart = endPart.Substring(0, colon);
                        int parsedEnd;
                        if (int.TryParse(endPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsedEnd)) endTime = parsedEnd;
                    }
                    BeatmapNote note = new BeatmapNote();
                    note.Time = time;
                    note.EndTime = endTime;
                    note.IsHold = (type & 128) != 0;
                    note.Lane = x;
                    map.Notes.Add(note);
                }
            }

            if (mode != 3) throw new InvalidOperationException("beatmap is not osu!mania");
            if (keyCount <= 0 || keyCount > 10) throw new InvalidOperationException("invalid mania key count " + keyCount);
            map.KeyCount = keyCount;
            if (map.Notes.Count == 0) throw new InvalidOperationException("beatmap has no hit objects");

            foreach (BeatmapNote note in map.Notes)
            {
                int lane = (int)Math.Floor((note.Lane * (double)keyCount) / 512.0);
                if (lane < 0) lane = 0;
                if (lane >= keyCount) lane = keyCount - 1;
                note.Lane = lane;
            }
            map.Notes.Sort(delegate(BeatmapNote a, BeatmapNote b)
            {
                int byTime = a.Time.CompareTo(b.Time);
                if (byTime != 0) return byTime;
                return a.Lane.CompareTo(b.Lane);
            });

            lock (GhostCacheLock)
            {
                if (BeatmapCache.Count > 32) BeatmapCache.Clear();
                BeatmapCache[cacheKey] = map;
            }
            Log("parsed beatmap " + md5 + ": " + map.Notes.Count + " notes, " + keyCount + "K, OD " +
                map.OverallDifficulty.ToString("0.###", CultureInfo.InvariantCulture));
            return map;
        }

        private static void ReadReplayPresses(string replayPath, int keyCount, List<double>[] presses, List<double>[] releases)
        {
            byte[] data = ReadAllBytesShared(replayPath);
            using (BinaryReader reader = new BinaryReader(new MemoryStream(data), Encoding.UTF8))
            {
                reader.ReadByte(); // gameplay mode
                reader.ReadInt32(); // replay version
                ReadOsuString(reader); // beatmap md5
                ReadOsuString(reader); // player name
                ReadOsuString(reader); // replay md5
                for (int i = 0; i < 6; i++) reader.ReadUInt16(); // 300/100/50/geki/katu/miss
                reader.ReadInt32(); // score
                reader.ReadUInt16(); // max combo
                reader.ReadBoolean(); // perfect combo
                reader.ReadInt32(); // mods
                ReadOsuString(reader); // life bar graph
                reader.ReadInt64(); // replay timestamp
                int compressedLength = reader.ReadInt32();
                if (compressedLength <= 13 || compressedLength > data.Length - reader.BaseStream.Position)
                    throw new InvalidDataException("invalid replay data length");
                byte[] compressed = reader.ReadBytes(compressedLength);
                byte[] properties = new byte[5];
                Buffer.BlockCopy(compressed, 0, properties, 0, 5);
                long outputSize = BitConverter.ToInt64(compressed, 5);
                if (outputSize <= 0 || outputSize > 64L * 1024L * 1024L)
                    throw new InvalidDataException("invalid replay output size");

                string replayText;
                using (MemoryStream input = new MemoryStream(compressed, 13, compressedLength - 13, false))
                using (LzmaStream lzma = new LzmaStream(properties, input, compressedLength - 13, outputSize))
                using (MemoryStream output = new MemoryStream((int)outputSize))
                {
                    byte[] buffer = new byte[8192];
                    int read;
                    while ((read = lzma.Read(buffer, 0, buffer.Length)) > 0) output.Write(buffer, 0, read);
                    replayText = Encoding.UTF8.GetString(output.ToArray());
                }

                double currentTime = 0.0;
                int previousKeys = 0;
                string[] frames = replayText.Split(',');
                for (int f = 0; f < frames.Length; f++)
                {
                    string frame = frames[f];
                    if (frame.Length == 0) continue;
                    string[] fields = frame.Split('|');
                    if (fields.Length != 4) continue;
                    double delta, speed;
                    int keys;
                    long extra;
                    if (!double.TryParse(fields[0], NumberStyles.Float, CultureInfo.InvariantCulture, out delta)) continue;
                    if (!double.TryParse(fields[2], NumberStyles.Float, CultureInfo.InvariantCulture, out speed)) continue;
                    if (!int.TryParse(fields[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out keys))
                    {
                        double keysDouble;
                        if (!double.TryParse(fields[1], NumberStyles.Float, CultureInfo.InvariantCulture, out keysDouble)) continue;
                        keys = (int)keysDouble;
                    }
                    long.TryParse(fields[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out extra);
                    if (delta == -12345 && extra != 0) break;
                    currentTime += delta;
                    // The first two records are cursor initialisation entries (|256|-500|).
                    if (Math.Abs(speed) > 100) continue;

                    for (int lane = 0; lane < keyCount; lane++)
                    {
                        int bit = 1 << lane;
                        bool down = (keys & bit) != 0;
                        bool wasDown = (previousKeys & bit) != 0;
                        if (down && !wasDown) presses[lane].Add(currentTime);
                        else if (!down && wasDown) releases[lane].Add(currentTime);
                    }
                    previousKeys = keys;
                }
            }
        }

        private static int ClassifyHit(double delta, HitWindows windows)
        {
            if (delta <= windows.Perfect) return 0; // PERFECT / MAX
            if (delta <= windows.Great) return 1;   // GREAT / 300
            if (delta <= windows.Good) return 2;    // GOOD / 200
            if (delta <= windows.Ok) return 3;      // OK / 100
            if (delta <= windows.Meh) return 4;     // MEH / 50
            return 5;                               // MISS
        }

        private static GhostCurve BuildLinearCurve(ScoreRecord rec, int totalNotes)
        {
            GhostCurve curve = new GhostCurve();
            curve.CurveType = "linear";
            curve.ScoreCurve = new List<int>(totalNotes + 1);
            curve.AccuracyCurve = new List<double>(totalNotes + 1);
            curve.SimulatedFinalAccuracy = rec.Accuracy;
            for (int i = 0; i <= totalNotes; i++)
            {
                double ratio = totalNotes > 0 ? (double)i / totalNotes : 1.0;
                curve.ScoreCurve.Add((int)Math.Round(rec.Score * ratio));
                curve.AccuracyCurve.Add(Math.Round(rec.Accuracy * ratio, 2));
            }
            if (curve.ScoreCurve.Count > 0) curve.ScoreCurve[totalNotes] = rec.Score;
            if (curve.AccuracyCurve.Count > 0) curve.AccuracyCurve[totalNotes] = rec.Accuracy;
            return curve;
        }

        private static GhostCurve BuildReplayCurve(ScoreRecord rec, string md5, string osuDir, OsuBeatmap map, HitWindows windows)
        {
            int totalNotes = map.Notes.Count;
            long fileTime = rec.ReplayTicks - 504911232000000000L;
            string replayPath = Path.Combine(osuDir, "Data", "r", md5 + "-" + fileTime.ToString(CultureInfo.InvariantCulture) + ".osr");
            if (!File.Exists(replayPath))
                throw new FileNotFoundException("replay file not found: " + replayPath);

            List<double>[] presses = new List<double>[map.KeyCount];
            List<double>[] releases = new List<double>[map.KeyCount];
            for (int lane = 0; lane < map.KeyCount; lane++)
            {
                presses[lane] = new List<double>();
                releases[lane] = new List<double>();
            }
            ReadReplayPresses(replayPath, map.KeyCount, presses, releases);

            List<JudgementEvent> events = new List<JudgementEvent>(totalNotes);
            for (int lane = 0; lane < map.KeyCount; lane++)
            {
                List<BeatmapNote> laneNotes = new List<BeatmapNote>();
                for (int i = 0; i < map.Notes.Count; i++)
                    if (map.Notes[i].Lane == lane) laneNotes.Add(map.Notes[i]);
                List<double> lanePresses = presses[lane];
                List<double> laneReleases = releases[lane];
                int pressIndex = 0;
                int releaseIndex = 0;
                for (int n = 0; n < laneNotes.Count; n++)
                {
                    BeatmapNote note = laneNotes[n];

                    // Drop taps that happened before this note's hit window.
                    while (pressIndex < lanePresses.Count && lanePresses[pressIndex] < note.Time - windows.Miss)
                        pressIndex++;

                    if (pressIndex >= lanePresses.Count || lanePresses[pressIndex] > note.Time + windows.Miss)
                    {
                        // No press for the head of this note: miss. Any pending press is too
                        // late for this note, so keep it for the next note in this lane.
                        JudgementEvent miss = new JudgementEvent();
                        miss.Time = note.Time + windows.Miss;
                        miss.NoteTime = note.Time;
                        miss.Lane = lane;
                        miss.Grade = 5;
                        events.Add(miss);
                        continue;
                    }

                    double pressTime = lanePresses[pressIndex];
                    pressIndex++;
                    int headGrade = ClassifyHit(Math.Abs(pressTime - note.Time), windows);

                    if (!note.IsHold)
                    {
                        JudgementEvent hit = new JudgementEvent();
                        hit.Time = pressTime;
                        hit.NoteTime = note.Time;
                        hit.Lane = lane;
                        hit.Grade = headGrade;
                        events.Add(hit);
                        continue;
                    }

                    // Hold note: judge the release near EndTime as well; the final grade is
                    // the worse of head and tail, as in osu!mania.
                    while (releaseIndex < laneReleases.Count && laneReleases[releaseIndex] <= pressTime)
                        releaseIndex++;
                    double endTime = note.EndTime > note.Time ? note.EndTime : note.Time;
                    double completionTime;
                    int tailGrade;
                    if (releaseIndex >= laneReleases.Count)
                    {
                        // Still held when the replay ends: count as held through the end.
                        completionTime = endTime;
                        tailGrade = 0;
                    }
                    else
                    {
                        double releaseTime = laneReleases[releaseIndex];
                        releaseIndex++;
                        if (releaseTime >= endTime)
                        {
                            // Releasing at or after the end is not penalised in osu!stable.
                            completionTime = endTime;
                            tailGrade = 0;
                        }
                        else
                        {
                            // Early release: graded by how early it was; too early is a miss.
                            tailGrade = ClassifyHit(endTime - releaseTime, windows);
                            completionTime = releaseTime;
                        }
                    }
                    JudgementEvent hold = new JudgementEvent();
                    hold.Time = completionTime;
                    hold.NoteTime = note.Time;
                    hold.Lane = lane;
                    hold.Grade = Math.Max(headGrade, tailGrade);
                    events.Add(hold);
                }
            }
            if (events.Count != totalNotes)
                throw new InvalidDataException("simulation produced " + events.Count + " judgements for " + totalNotes + " notes");
            events.Sort(delegate(JudgementEvent a, JudgementEvent b)
            {
                int byTime = a.Time.CompareTo(b.Time);
                if (byTime != 0) return byTime;
                int byNote = a.NoteTime.CompareTo(b.NoteTime);
                if (byNote != 0) return byNote;
                return a.Lane.CompareTo(b.Lane);
            });

            int[] hitValue = new int[] { 320, 300, 200, 100, 50, 0 };
            int[] hitBonusValue = new int[] { 32, 32, 16, 8, 4, 0 };
            int[] hitBonus = new int[] { 2, 1, 0, 0, 0, 0 };
            int[] hitPunishment = new int[] { 0, 0, 8, 24, 44, int.MaxValue };
            double perfectWeight = (rec.Mods & 536870912) != 0 ? 305.0 : 300.0;
            double baseScoreUnit = 1000000.0 * 0.5 / totalNotes;
            double bonus = 100.0;
            double simulatedScore = 0.0;
            double weightSum = 0.0;
            double[] simulatedScores = new double[totalNotes + 1];
            double[] simulatedAccuracy = new double[totalNotes + 1];
            for (int i = 0; i < events.Count; i++)
            {
                int grade = events[i].Grade;
                if (grade == 5) bonus = 0.0;
                else
                {
                    int punishment = hitPunishment[grade];
                    bonus = Math.Min(100.0, Math.Max(0.0, bonus + hitBonus[grade] - punishment));
                }
                simulatedScore += baseScoreUnit * (hitValue[grade] / 320.0);
                simulatedScore += baseScoreUnit * (hitBonusValue[grade] * Math.Sqrt(bonus) / 320.0);
                if (grade == 0) weightSum += perfectWeight;
                else if (grade == 1) weightSum += 300.0;
                else if (grade == 2) weightSum += 200.0;
                else if (grade == 3) weightSum += 100.0;
                else if (grade == 4) weightSum += 50.0;
                simulatedScores[i + 1] = simulatedScore;
                simulatedAccuracy[i + 1] = Math.Min(100.0, weightSum * 100.0 / (perfectWeight * (i + 1)));
            }

            double ratio = simulatedScore > 0.0 ? rec.Score / simulatedScore : 0.0;
            double simulatedFinalAccuracy = simulatedAccuracy[totalNotes];
            // The reconstructed run can differ slightly from the recorded result (holds and
            // rate mods are approximated). Scale the whole accuracy curve so its last point
            // equals the recorded accuracy in scores.db while keeping the in-run shape.
            double accuracyScale = simulatedFinalAccuracy > 0.0001 ? rec.Accuracy / simulatedFinalAccuracy : 1.0;
            if (accuracyScale <= 0.0) accuracyScale = 1.0;
            GhostCurve curve = new GhostCurve();
            curve.CurveType = "replay";
            curve.SimulatedFinalAccuracy = Math.Round(simulatedAccuracy[totalNotes], 2);
            curve.ScoreCurve = new List<int>(totalNotes + 1);
            curve.AccuracyCurve = new List<double>(totalNotes + 1);
            int previous = 0;
            for (int i = 0; i <= totalNotes; i++)
            {
                int scaled = (int)Math.Round(simulatedScores[i] * ratio);
                if (scaled < previous) scaled = previous;
                if (scaled > rec.Score) scaled = rec.Score;
                if (scaled < 0) scaled = 0;
                previous = scaled;
                curve.ScoreCurve.Add(scaled);
                curve.AccuracyCurve.Add(Math.Round(Math.Max(0.0, Math.Min(100.0, simulatedAccuracy[i] * accuracyScale)), 2));
            }
            curve.ScoreCurve[totalNotes] = rec.Score;
            curve.AccuracyCurve[totalNotes] = rec.Accuracy;
            return curve;
        }

        private static GhostCurve GetGhostCurve(ScoreRecord rec, string md5, string osuDir, OsuBeatmap map, HitWindows windows)
        {
            string curveKey = md5 + "|" + rec.ReplayTicks.ToString(CultureInfo.InvariantCulture) + "|" +
                rec.Score.ToString(CultureInfo.InvariantCulture) + "|" + rec.Mods.ToString(CultureInfo.InvariantCulture) + "|" +
                rec.Accuracy.ToString("0.00", CultureInfo.InvariantCulture);
            lock (GhostCacheLock)
            {
                GhostCurve cached;
                if (CurveCache.TryGetValue(curveKey, out cached)) return cached;
            }

            GhostCurve curve;
            try
            {
                curve = BuildReplayCurve(rec, md5, osuDir, map, windows);
            }
            catch (Exception ex)
            {
                LogErrorThrottled("replay fallback " + md5 + " " + rec.Player + ": " + ex.Message);
                curve = BuildLinearCurve(rec, map.Notes.Count);
            }
            lock (GhostCacheLock)
            {
                if (CurveCache.Count > 512) CurveCache.Clear();
                CurveCache[curveKey] = curve;
            }
            return curve;
        }

        private static void AppendGhostJson(StringBuilder sb, GhostItem item)
        {
            ScoreRecord r = item.Record;
            GhostCurve c = item.Curve;
            sb.Append('{');
            sb.Append("\"id\":").Append(JsonString(r.BeatmapMd5 + ":" + r.ReplayTicks.ToString(CultureInfo.InvariantCulture)));
            sb.Append(",\"player\":").Append(JsonString(r.Player));
            sb.Append(",\"score\":").Append(r.Score.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"accuracy\":").Append(Math.Round(r.Accuracy, 2).ToString("0.00", CultureInfo.InvariantCulture));
            sb.Append(",\"maxCombo\":").Append(r.MaxCombo.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"notes\":").Append(r.Notes.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"mods\":").Append(r.Mods.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"modsName\":").Append(JsonString(r.ModsName));
            sb.Append(",\"playedAt\":").Append(JsonString(r.PlayedAtIso));
            sb.Append(",\"playedAtMs\":").Append(r.PlayedAtMs.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"onlineScoreId\":").Append(JsonString(r.OnlineScoreId.ToString(CultureInfo.InvariantCulture)));
            sb.Append(",\"perfectCombo\":").Append(r.PerfectCombo ? "true" : "false");
            sb.Append(",\"hits\":{");
            sb.Append("\"geki\":").Append(r.CountGeki.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"300\":").Append(r.Count300.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"katu\":").Append(r.CountKatu.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"100\":").Append(r.Count100.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"50\":").Append(r.Count50.ToString(CultureInfo.InvariantCulture));
            sb.Append(",\"0\":").Append(r.CountMiss.ToString(CultureInfo.InvariantCulture));
            sb.Append("},\"curveType\":").Append(JsonString(c.CurveType));
            sb.Append(",\"scoreCurve\":[");
            for (int i = 0; i < c.ScoreCurve.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(c.ScoreCurve[i].ToString(CultureInfo.InvariantCulture));
            }
            sb.Append("],\"accuracyCurve\":[");
            for (int i = 0; i < c.AccuracyCurve.Count; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(c.AccuracyCurve[i].ToString("0.00", CultureInfo.InvariantCulture));
            }
            sb.Append("]}");
        }

        private static void HandleGhosts(NetworkStream stream, Dictionary<string, string> query, bool headOnly)
        {
            string md5Raw;
            if (!query.TryGetValue("md5", out md5Raw))
            {
                WriteJson(stream, 400, ErrorJson("missing md5"), headOnly);
                return;
            }
            string md5 = (md5Raw ?? "").Trim().ToLowerInvariant();
            if (!IsMd5Hex(md5))
            {
                WriteJson(stream, 400, ErrorJson("md5 must be 32 hex characters"), headOnly);
                return;
            }
            string osuFile;
            if (!query.TryGetValue("osu", out osuFile) || string.IsNullOrEmpty((osuFile ?? "").Trim()))
            {
                WriteJson(stream, 400, ErrorJson("missing osu beatmap path"), headOnly);
                return;
            }

            int limit = 10;
            string limitRaw;
            if (query.TryGetValue("limit", out limitRaw))
            {
                int parsed;
                if (int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) limit = parsed;
            }
            if (limit < 1) limit = 1;
            if (limit > 16) limit = 16;

            HitWindows explicitWindows = null;
            string hwRaw;
            if (query.TryGetValue("hw", out hwRaw) && !string.IsNullOrEmpty(hwRaw))
            {
                string[] pieces = hwRaw.Split(',');
                if (pieces.Length == 6)
                {
                    double[] values = new double[6];
                    bool valid = true;
                    for (int i = 0; i < 6; i++)
                    {
                        if (!double.TryParse(pieces[i], NumberStyles.Float, CultureInfo.InvariantCulture, out values[i]) ||
                            values[i] <= 0.0) { valid = false; break; }
                    }
                    if (valid && values[0] <= values[1] && values[1] <= values[2] &&
                        values[2] <= values[3] && values[3] <= values[4] && values[4] <= values[5])
                    {
                        explicitWindows = new HitWindows();
                        explicitWindows.Perfect = values[0];
                        explicitWindows.Great = values[1];
                        explicitWindows.Good = values[2];
                        explicitWindows.Ok = values[3];
                        explicitWindows.Meh = values[4];
                        explicitWindows.Miss = values[5];
                    }
                }
            }

            Snapshot snap = null;
            string error = "";
            int totalForMap = 0;
            List<ScoreRecord> selected = new List<ScoreRecord>();
            lock (DbLock)
            {
                try
                {
                    EnsureSnapshotLocked();
                    snap = _snapshot;
                    if (snap != null)
                    {
                        List<ScoreRecord> all;
                        if (snap.ByMd5.TryGetValue(md5, out all))
                        {
                            totalForMap = all.Count;
                            List<ScoreRecord> sorted = new List<ScoreRecord>(all);
                            sorted.Sort(CompareScores);
                            int take = Math.Min(limit, sorted.Count);
                            for (int i = 0; i < take; i++) selected.Add(sorted[i]);
                        }
                    }
                }
                catch (Exception ex)
                {
                    error = ex.Message;
                    snap = _snapshot;
                }
            }
            if (snap == null || error.Length > 0)
            {
                WriteJson(stream, 200, ErrorJson(error.Length > 0 ? error : "scores.db is not available"), headOnly);
                return;
            }
            if (selected.Count == 0)
            {
                // No prior local scores on this map: return a valid empty response.
                StringBuilder empty = new StringBuilder(256);
                empty.Append("{\"ok\":true,\"md5\":").Append(JsonString(md5));
                empty.Append(",\"total\":0,\"returned\":0,\"ghosts\":[]}");
                WriteJson(stream, 200, empty.ToString(), headOnly);
                return;
            }

            string osuDir = Path.GetDirectoryName(snap.DbPath) ?? "";
            lock (GhostCacheLock)
            {
                try
                {
                    OsuBeatmap map = GetOsuBeatmap(osuDir, osuFile, md5);
                    HitWindows windows = explicitWindows ?? HitWindows.FromOd(map.OverallDifficulty);
                    List<GhostItem> items = new List<GhostItem>();
                    for (int i = 0; i < selected.Count; i++)
                    {
                        GhostItem item = new GhostItem();
                        item.Record = selected[i];
                        item.Curve = GetGhostCurve(selected[i], md5, osuDir, map, windows);
                        items.Add(item);
                    }

                    StringBuilder sb = new StringBuilder(16384);
                    sb.Append('{');
                    sb.Append("\"ok\":true");
                    sb.Append(",\"md5\":").Append(JsonString(md5));
                    sb.Append(",\"osuFile\":").Append(JsonString(osuFile));
                    sb.Append(",\"total\":").Append(totalForMap.ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"returned\":").Append(items.Count.ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"totalNotes\":").Append(map.Notes.Count.ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"keyCount\":").Append(map.KeyCount.ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"overallDifficulty\":").Append(map.OverallDifficulty.ToString("0.###", CultureInfo.InvariantCulture));
                    sb.Append(",\"windows\":{");
                    sb.Append("\"perfect\":").Append(windows.Perfect.ToString("0.###", CultureInfo.InvariantCulture));
                    sb.Append(",\"great\":").Append(windows.Great.ToString("0.###", CultureInfo.InvariantCulture));
                    sb.Append(",\"good\":").Append(windows.Good.ToString("0.###", CultureInfo.InvariantCulture));
                    sb.Append(",\"ok\":").Append(windows.Ok.ToString("0.###", CultureInfo.InvariantCulture));
                    sb.Append(",\"meh\":").Append(windows.Meh.ToString("0.###", CultureInfo.InvariantCulture));
                    sb.Append(",\"miss\":").Append(windows.Miss.ToString("0.###", CultureInfo.InvariantCulture));
                    sb.Append("},\"ghosts\":[");
                    for (int i = 0; i < items.Count; i++)
                    {
                        if (i > 0) sb.Append(',');
                        AppendGhostJson(sb, items[i]);
                    }
                    sb.Append("]}");
                    WriteJson(stream, 200, sb.ToString(), headOnly);
                }
                catch (Exception ex)
                {
                    LogErrorThrottled("ghost build failed: " + ex.Message);
                    WriteJson(stream, 200, ErrorJson(ex.Message), headOnly);
                }
            }
        }

        private static string BuildHealthJson()
        {
            string error = "";
            string dir = _configOsuDir ?? "";
            lock (DbLock)
            {
                try { EnsureSnapshotLocked(); }
                catch (Exception ex) { error = ex.Message; }
                Snapshot snap = _snapshot;
                if (snap != null) dir = Path.GetDirectoryName(snap.DbPath) ?? dir;
                StringBuilder sb = new StringBuilder(512);
                sb.Append('{');
                sb.Append("\"ok\":true");
                sb.Append(",\"service\":\"osu-ghost-mp\"");
                sb.Append(",\"version\":").Append(JsonString(ServerVersion));
                sb.Append(",\"port\":").Append(_port.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"osuDir\":").Append(JsonString(dir));
                sb.Append(",\"scoresDb\":").Append(JsonString(snap != null ? snap.DbPath : (dir.Length > 0 ? Path.Combine(dir, "scores.db") : "")));
                sb.Append(",\"dbReady\":").Append(snap != null ? "true" : "false");
                sb.Append(",\"dbVersion\":").Append(snap != null ? snap.Version.ToString(CultureInfo.InvariantCulture) : "0");
                sb.Append(",\"groups\":").Append(snap != null ? snap.GroupCount.ToString(CultureInfo.InvariantCulture) : "0");
                sb.Append(",\"scoreCount\":").Append(snap != null ? snap.ManiaScoreCount.ToString(CultureInfo.InvariantCulture) : "0");
                sb.Append(",\"allScoreCount\":").Append(snap != null ? snap.AllScoreCount.ToString(CultureInfo.InvariantCulture) : "0");
                sb.Append(",\"loadedAt\":").Append(snap != null ? JsonString(snap.LoadedAtUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)) : "null");
                lock (GhostCacheLock)
                {
                    sb.Append(",\"beatmapCache\":").Append(BeatmapCache.Count.ToString(CultureInfo.InvariantCulture));
                    sb.Append(",\"curveCache\":").Append(CurveCache.Count.ToString(CultureInfo.InvariantCulture));
                }
                sb.Append(",\"lastError\":").Append(JsonString(error));
                sb.Append('}');
                return sb.ToString();
            }
        }

        private static void WriteResponse(NetworkStream stream, int status, string contentType, byte[] body, bool headOnly)
        {
            string reason = status == 200 ? "OK" : status == 204 ? "No Content" : status == 400 ? "Bad Request" :
                status == 404 ? "Not Found" : status == 405 ? "Method Not Allowed" : status == 500 ? "Internal Server Error" : "OK";
            StringBuilder sb = new StringBuilder(256);
            sb.Append("HTTP/1.1 ").Append(status.ToString(CultureInfo.InvariantCulture)).Append(' ').Append(reason).Append("\r\n");
            if (status != 204)
            {
                sb.Append("Content-Type: ").Append(contentType).Append("\r\n");
                sb.Append("Content-Length: ").Append(body.Length.ToString(CultureInfo.InvariantCulture)).Append("\r\n");
            }
            sb.Append("Access-Control-Allow-Origin: *\r\n");
            sb.Append("Access-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n");
            sb.Append("Access-Control-Allow-Headers: *\r\n");
            sb.Append("Cache-Control: no-store\r\n");
            sb.Append("Connection: close\r\n\r\n");
            byte[] headerBytes = Encoding.ASCII.GetBytes(sb.ToString());
            stream.Write(headerBytes, 0, headerBytes.Length);
            if (status != 204 && !headOnly && body.Length > 0) stream.Write(body, 0, body.Length);
            stream.Flush();
        }

        private static void WriteJson(NetworkStream stream, int status, string json, bool headOnly)
        {
            WriteResponse(stream, status, "application/json; charset=utf-8", Encoding.UTF8.GetBytes(json), headOnly);
        }

        private static void HandleHistory(NetworkStream stream, Dictionary<string, string> query, bool headOnly)
        {
            string md5Raw;
            if (!query.TryGetValue("md5", out md5Raw))
            {
                WriteJson(stream, 400, ErrorJson("missing md5"), headOnly);
                return;
            }
            string md5 = (md5Raw ?? "").Trim().ToLowerInvariant();
            bool valid = md5.Length == 32;
            if (valid)
            {
                for (int i = 0; i < md5.Length; i++)
                {
                    char c = md5[i];
                    if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'))) { valid = false; break; }
                }
            }
            if (!valid)
            {
                WriteJson(stream, 400, ErrorJson("md5 must be 32 hex characters"), headOnly);
                return;
            }

            int limit = 50;
            string limitRaw;
            if (query.TryGetValue("limit", out limitRaw))
            {
                int parsed;
                if (int.TryParse(limitRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out parsed)) limit = parsed;
            }
            if (limit < 1) limit = 1;
            if (limit > 100) limit = 100;

            string player = "";
            query.TryGetValue("player", out player);
            player = (player ?? "").Trim();

            string error = "";
            Snapshot snap = null;
            lock (DbLock)
            {
                try { EnsureSnapshotLocked(); snap = _snapshot; }
                catch (Exception ex)
                {
                    error = ex.Message;
                    if (_snapshot != null) snap = _snapshot;
                }

                if (snap == null)
                {
                    WriteJson(stream, 200, ErrorJson(error.Length > 0 ? error : "scores.db is not available"), headOnly);
                    return;
                }

                List<ScoreRecord> all;
                if (!snap.ByMd5.TryGetValue(md5, out all)) all = new List<ScoreRecord>();
                List<ScoreRecord> filtered = new List<ScoreRecord>();
                for (int i = 0; i < all.Count; i++)
                {
                    if (player.Length == 0 || string.Equals((all[i].Player ?? "").Trim(), player, StringComparison.OrdinalIgnoreCase))
                        filtered.Add(all[i]);
                }
                all = new List<ScoreRecord>(all);
                filtered.Sort(CompareScores);
                all.Sort(CompareScores);

                StringBuilder sb = new StringBuilder(4096);
                sb.Append('{');
                sb.Append("\"ok\":true");
                sb.Append(",\"md5\":").Append(JsonString(md5));
                sb.Append(",\"player\":").Append(JsonString(player));
                sb.Append(",\"limit\":").Append(limit.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"total\":").Append(filtered.Count.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"localTotal\":").Append(all.Count.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"dbVersion\":").Append(snap.Version.ToString(CultureInfo.InvariantCulture));
                sb.Append(",\"dbModifiedAt\":").Append(JsonString(snap.ModifiedUtc.ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)));
                sb.Append(",\"warning\":").Append(JsonString(error));
                sb.Append(",\"scores\":[");
                int count = Math.Min(limit, filtered.Count);
                for (int i = 0; i < count; i++)
                {
                    if (i > 0) sb.Append(',');
                    sb.Append(ScoreJson(filtered[i]));
                }
                sb.Append("]}");
                WriteJson(stream, 200, sb.ToString(), headOnly);
            }
        }

        private static void HandleClient(object state)
        {
            TcpClient client = (TcpClient)state;
            try
            {
                client.ReceiveTimeout = 5000;
                client.SendTimeout = 5000;
                using (client)
                using (NetworkStream stream = client.GetStream())
                {
                    stream.ReadTimeout = 5000;
                    stream.WriteTimeout = 5000;
                    StreamReader reader = new StreamReader(stream, Encoding.ASCII, false, 1024, true);
                    string requestLine = reader.ReadLine();
                    if (string.IsNullOrEmpty(requestLine)) return;
                    int blankLines = 0;
                    while (blankLines < 100)
                    {
                        string header = reader.ReadLine();
                        if (string.IsNullOrEmpty(header)) break;
                        blankLines++;
                    }

                    string[] parts = requestLine.Split(' ');
                    if (parts.Length < 2)
                    {
                        WriteJson(stream, 400, ErrorJson("bad request"), false);
                        return;
                    }
                    string method = parts[0].ToUpperInvariant();
                    string target = parts[1];
                    if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    {
                        try { Uri u = new Uri(target); target = u.PathAndQuery; } catch { }
                    }
                    string path = target;
                    string queryString = "";
                    int q = target.IndexOf('?');
                    if (q >= 0)
                    {
                        path = target.Substring(0, q);
                        queryString = target.Substring(q + 1);
                    }

                    if (method == "OPTIONS")
                    {
                        WriteResponse(stream, 204, "", new byte[0], false);
                        return;
                    }
                    bool headOnly = method == "HEAD";
                    if (method != "GET" && !headOnly)
                    {
                        WriteJson(stream, 405, ErrorJson("method not allowed"), false);
                        return;
                    }

                    Dictionary<string, string> query = ParseQuery(queryString);
                    if (path == "/api/health")
                    {
                        WriteJson(stream, 200, BuildHealthJson(), headOnly);
                    }
                    else if (path == "/api/ghosts")
                    {
                        HandleGhosts(stream, query, headOnly);
                    }
                    else if (path == "/api/history")
                    {
                        HandleHistory(stream, query, headOnly);
                    }
                    else
                    {
                        WriteJson(stream, 404, ErrorJson("not found"), headOnly);
                    }
                }
            }
            catch (IOException) { }
            catch (SocketException) { }
            catch (Exception ex)
            {
                LogErrorThrottled("request failed: " + ex.Message);
                try { client.Close(); } catch { }
            }
        }
    }
}
