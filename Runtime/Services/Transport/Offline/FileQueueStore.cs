#if !(UNITY_WEBGL && !UNITY_EDITOR)
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using AbxrLib.Runtime.Core;
using Newtonsoft.Json.Linq;

namespace AbxrLib.Runtime.Services.Transport.Offline
{
    /// <summary>
    /// The durable queue's store on every platform with a disk (offline RFC D13): per session a summary file plus three
    /// append-only JSON-lines files under one folder. Positions are byte offsets, so a line's position is the offset just
    /// past it. A last line with no newline (torn by a kill) isn't read. Replacing a summary keeps the one before as a
    /// backup (s-key.json.bak), since a power cut can leave a summary write that wasn't forced to the device empty. A
    /// stream's generation 0 is s-key.records.jsonl, and generation n is s-key.records.n.jsonl.
    /// </summary>
    internal sealed class FileQueueStore : IQueueStore
    {
        /// <summary>
        /// Most bytes one read returns, so a large chunk size (dataEntriesPerSendAttempt goes up to 1,000) can't build an
        /// oversized request. A record bigger than this is still read on its own.
        /// </summary>
        internal const long MaxReadBytes = 1024 * 1024;
        private const string SummaryPrefix = "s-";
        private const string BackupSuffix = ".bak";

        private readonly string _root;

        internal FileQueueStore(string root) => _root = root ?? throw new ArgumentNullException(nameof(root));

        internal string Root => _root;

        public List<(string key, string json)> ReadSummaries()
        {
            Directory.CreateDirectory(_root);
            RecoverSummaryWrites();
            var result = new List<(string, string)>();
            foreach (var path in Directory.GetFiles(_root, SummaryPrefix + "*.json"))
            {
                if (!path.EndsWith(".json", StringComparison.Ordinal)) continue;
                string key = Path.GetFileNameWithoutExtension(path).Substring(SummaryPrefix.Length);
                string json;
                try { json = File.ReadAllText(path); }
                catch (Exception ex)
                {
                    Logcat.Warning($"Couldn't read an offline session summary: {ex.Message}");
                    json = null;
                }
                result.Add((key, json));
            }
            // A summary lost mid-replace with only its backup left: listed with an empty summary, so Load uses the backup.
            foreach (var path in Directory.GetFiles(_root, SummaryPrefix + "*.json" + BackupSuffix))
            {
                string key = KeyOf(path);
                if (!File.Exists(SummaryPath(key))) result.Add((key, ""));
            }
            return result;
        }

        public string ReadBackupSummary(string key)
        {
            try
            {
                string path = BackupPath(key);
                return File.Exists(path) ? File.ReadAllText(path) : null;
            }
            catch (Exception ex)
            {
                Logcat.Warning($"Couldn't read an offline session's backup summary: {ex.Message}");
                return null;
            }
        }

        public void DeleteOrphans()
        {
            foreach (var path in Directory.GetFiles(_root, SummaryPrefix + "*.jsonl"))
            {
                string key = KeyOf(path);
                if (!File.Exists(SummaryPath(key)) && !File.Exists(BackupPath(key))) TryDelete(path);
            }
            // A backup with no summary and no records has nothing left to recover.
            foreach (var path in Directory.GetFiles(_root, SummaryPrefix + "*.json" + BackupSuffix))
            {
                string key = KeyOf(path);
                if (!File.Exists(SummaryPath(key)) && Directory.GetFiles(_root, SummaryPrefix + key + ".*.jsonl").Length == 0) TryDelete(path);
            }
        }

        public int CountAfter(string key, QueueFile file, int generation, long after) => CountLines(StreamPath(key, file, generation), after);

        public void Append(string key, int[] generations, IReadOnlyList<string>[] lines, Action<QueueFile, long> committed)
        {
            Directory.CreateDirectory(_root);
            foreach (QueueFile f in Enum.GetValues(typeof(QueueFile)))
            {
                var fileLines = lines[(int)f];
                if (fileLines == null || fileLines.Count == 0) continue;
                var text = new StringBuilder();
                foreach (var line in fileLines) text.Append(line).Append('\n');
                byte[] bytes = Encoding.UTF8.GetBytes(text.ToString());
                using (var fs = new FileStream(StreamPath(key, f, generations[(int)f]), FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
                {
                    long before = fs.Length;
                    // Flushed here: FileStream buffers small writes, so a full disk would otherwise throw from Dispose,
                    // past the truncate.
                    try { fs.Write(bytes, 0, bytes.Length); fs.Flush(); }
                    catch
                    {
                        // The records are written again next tick: a partial write left behind would add lines no count
                        // knows about.
                        try { fs.SetLength(before); } catch (IOException) { }
                        throw;
                    }
                }
                committed(f, bytes.Length);
            }
        }

        public void Sync(string key, QueueFile file, int generation)
        {
            try
            {
                // Opened to write: flushing a handle opened only to read fails on Windows and in Mono, and FileStream.Flush
                // doesn't report it. Shared with every access, so the main thread's appends, reads and deletes aren't refused
                // while a worker holds it.
                using (var fs = new FileStream(StreamPath(key, file, generation), FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
                    fs.Flush(true);
            }
            catch (FileNotFoundException) { /* deleted since: nothing left to keep */ }
            catch (DirectoryNotFoundException) { }
        }

        public List<(string line, long position)> Read(string key, QueueFile file, int generation, long after, int max) =>
            ReadLines(StreamPath(key, file, generation), after, max, MaxReadBytes);

        public List<int> Generations(string key, QueueFile file)
        {
            var result = new List<int>();
            if (!Directory.Exists(_root)) return result;
            string stem = SummaryPrefix + key + "." + NameOf(file);
            foreach (var path in Directory.GetFiles(_root, stem + "*" + StreamExtension))
            {
                string rest = Path.GetFileName(path).Substring(stem.Length);
                if (rest == StreamExtension) result.Add(0);
                else if (rest.Length > StreamExtension.Length + 1 && rest[0] == '.'
                         && int.TryParse(rest.Substring(1, rest.Length - 1 - StreamExtension.Length), NumberStyles.None, CultureInfo.InvariantCulture, out int g)
                         && g > 0)
                    result.Add(g);
            }
            result.Sort();
            return result;
        }

        public long CopyTail(string key, QueueFile file, int fromGeneration, long after, int toGeneration)
        {
            string to = StreamPath(key, file, toGeneration);
            try
            {
                using (var source = new FileStream(StreamPath(key, file, fromGeneration), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var target = new FileStream(to, FileMode.Create, FileAccess.Write, FileShare.Read))
                {
                    source.Position = Math.Min(after, source.Length);
                    source.CopyTo(target);
                    // On the device before a summary names it, so a power cut can't leave the summary pointing at a file
                    // that never got its records.
                    target.Flush(true);
                    return target.Length;
                }
            }
            catch
            {
                TryDelete(to);
                throw;
            }
        }

        public long WriteSummary(string key, string json, bool durable)
        {
            string path = SummaryPath(key);
            string backup = BackupPath(key);
            string tmp = path + ".tmp";
            try
            {
                Directory.CreateDirectory(_root);
                long before = FileLength(path) + FileLength(backup);
                // A sealed summary goes to the device before the rename, so a power cut can't leave it empty.
                using (var stream = new FileStream(tmp, FileMode.Create, FileAccess.Write))
                {
                    byte[] bytes = new UTF8Encoding(false).GetBytes(json);
                    stream.Write(bytes, 0, bytes.Length);
                    if (durable) stream.Flush(true);
                }
                if (FileLength(path) == 0)
                {
                    // Missing, or left empty by a power cut: no use as a backup, so the one already kept stays.
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                }
                else
                {
                    // The summary being replaced becomes the backup. A summary that can't be replaced stays stale, and a
                    // stale count can make Load delete the session, so any failure falls back to two moves.
                    try { File.Replace(tmp, path, backup); }
                    catch (Exception)
                    {
                        if (File.Exists(backup)) File.Delete(backup);
                        File.Move(path, backup);
                        File.Move(tmp, path);
                    }
                }
                return FileLength(path) + FileLength(backup) - before;
            }
            catch
            {
                // With the summary already deleted by the fallback, the temp file is the only copy: Load recovers it.
                if (File.Exists(path)) TryDelete(tmp);
                throw;
            }
        }

        public long DeleteStream(string key, QueueFile file, int generation) => DeleteFile(StreamPath(key, file, generation));

        public long DeleteSession(string key)
        {
            long freed = 0;
            if (Directory.Exists(_root))
                foreach (var path in Directory.GetFiles(_root, SummaryPrefix + key + ".*" + StreamExtension)) freed += DeleteFile(path);
            freed += DeleteFile(SummaryPath(key));
            freed += DeleteFile(BackupPath(key));
            // A summary write that failed halfway leaves its temp file as the only copy, and the next Load would make it
            // the summary again.
            TryDelete(SummaryPath(key) + ".tmp");
            return freed;
        }

        public long StreamSize(string key, QueueFile file, int generation) => FileLength(StreamPath(key, file, generation));

        public long SummarySize(string key) => FileLength(SummaryPath(key)) + FileLength(BackupPath(key));

        public long SessionSize(string key)
        {
            long bytes = SummarySize(key);
            if (Directory.Exists(_root))
                foreach (var path in Directory.GetFiles(_root, SummaryPrefix + key + ".*" + StreamExtension)) bytes += FileLength(path);
            return bytes;
        }

        public DateTime? SummaryWrittenAt(string key)
        {
            try
            {
                string path = SummaryPath(key);
                return File.Exists(path) ? File.GetLastWriteTimeUtc(path) : (DateTime?)null;
            }
            catch (Exception) { return null; }
        }

        // ── Files ────────────────────────────────────────────────

        private string SummaryPath(string key) => Path.Combine(_root, SummaryPrefix + key + ".json");

        private string BackupPath(string key) => SummaryPath(key) + BackupSuffix;

        /// <summary>The session key in any of its file names (s-key.json, s-key.records.jsonl, ...). Keys hold no dots.</summary>
        private static string KeyOf(string path)
        {
            string name = Path.GetFileName(path);
            return name.Substring(SummaryPrefix.Length, name.IndexOf('.') - SummaryPrefix.Length);
        }

        private const string StreamExtension = ".jsonl";

        private static string NameOf(QueueFile f) => f.ToString().ToLowerInvariant();

        internal string StreamPath(string key, QueueFile f, int generation) =>
            Path.Combine(_root, SummaryPrefix + key + "." + NameOf(f) + (generation == 0 ? "" : "." + generation.ToString(CultureInfo.InvariantCulture)) + StreamExtension);

        /// <summary>Deletes a file and returns the bytes it held, or 0 when it's still there.</summary>
        private static long DeleteFile(string path)
        {
            long length = FileLength(path);
            TryDelete(path);
            return File.Exists(path) ? 0 : length;
        }

        private static long FileLength(string path)
        {
            try { return File.Exists(path) ? new FileInfo(path).Length : 0; }
            catch { return 0; }
        }

        private static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); }
            catch (Exception ex) { Logcat.Debug($"Couldn't delete {path}: {ex.Message}"); }
        }

        /// <summary>
        /// A summary write the app was killed in: a temp file whose summary is missing was mid-rename (the delete-and-move
        /// fallback), so it's the only copy and becomes the summary if it reads. Any other temp file is stale.
        /// </summary>
        private void RecoverSummaryWrites()
        {
            foreach (var tmp in Directory.GetFiles(_root, SummaryPrefix + "*.json.tmp"))
            {
                string path = tmp.Substring(0, tmp.Length - ".tmp".Length);
                try
                {
                    if (!File.Exists(path))
                    {
                        JObject.Parse(File.ReadAllText(tmp));
                        File.Move(tmp, path);
                        continue;
                    }
                }
                catch (Exception) { /* unreadable: deleted below */ }
                TryDelete(tmp);
            }
        }

        /// <summary>Complete (newline-terminated) lines from offset to the end of the file.</summary>
        internal static int CountLines(string path, long offset)
        {
            if (!File.Exists(path)) return 0;
            int lines = 0;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (offset >= fs.Length) return 0;
                fs.Position = offset;
                var buffer = new byte[16 * 1024];
                int read;
                while ((read = fs.Read(buffer, 0, buffer.Length)) > 0)
                    for (int i = 0; i < read; i++)
                        if (buffer[i] == (byte)'\n') lines++;
            }
            return lines;
        }

        /// <summary>
        /// Up to max complete lines from offset, each with the byte offset just past it, holding no more than maxBytes
        /// (newlines included). The first line is returned even when it's larger, so a read always makes progress. A last
        /// line with no newline (torn by a kill, or still being written) isn't returned.
        /// </summary>
        internal static List<(string line, long end)> ReadLines(string path, long offset, int max, long maxBytes = MaxReadBytes)
        {
            var result = new List<(string, long)>();
            if (max <= 0 || !File.Exists(path)) return result;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            {
                if (offset >= fs.Length) return result;
                fs.Position = offset;
                var buffer = new byte[16 * 1024];
                var line = new MemoryStream();
                long pos = offset;
                bool full = false;
                int read;
                while (!full && result.Count < max && (read = fs.Read(buffer, 0, buffer.Length)) > 0)
                {
                    for (int i = 0; i < read && result.Count < max; i++)
                    {
                        // The line being read would take the result past maxBytes, and there's already one to return.
                        if (result.Count > 0 && pos + 1 - offset > maxBytes) { full = true; break; }
                        pos++;
                        if (buffer[i] != (byte)'\n') { line.WriteByte(buffer[i]); continue; }
                        result.Add((Encoding.UTF8.GetString(line.GetBuffer(), 0, (int)line.Length), pos));
                        line.SetLength(0);
                    }
                }
            }
            return result;
        }
    }
}
#endif
