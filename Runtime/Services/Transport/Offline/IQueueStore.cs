#if !(UNITY_WEBGL && !UNITY_EDITOR)
using System;
using System.Collections.Generic;

namespace AbxrLib.Runtime.Services.Transport.Offline
{
    /// <summary>
    /// Where the durable queue keeps its sessions (offline RFC D13). <see cref="FileQueueStore"/> is the store on every
    /// platform with a disk. Sessions are named by their key; each has a summary (JSON) and three record streams. A
    /// stream lives in one generation at a time: compaction copies its unsent records to the next generation, and the
    /// summary says which one is current. A position is opaque but increases within a generation, which is only ever
    /// appended to (the file store uses byte offsets). Every call can throw on an I/O failure, and an append that throws
    /// wrote nothing the caller hasn't been told about.
    /// Main thread only.
    /// </summary>
    internal interface IQueueStore
    {
        /// <summary>
        /// Every stored session's key and summary JSON, after the store's own recovery from a write the app was killed in.
        /// The JSON is null when the summary couldn't be read, and empty when only its backup is left.
        /// </summary>
        List<(string key, string json)> ReadSummaries();

        /// <summary>The summary a session had before its last summary write, or null when there's none or it can't be read.</summary>
        string ReadBackupSummary(string key);

        /// <summary>Deletes records and backups that belong to no stored session.</summary>
        void DeleteOrphans();

        /// <summary>Complete records stored in a stream's generation after a position.</summary>
        int CountAfter(string key, QueueFile file, int generation, long after);

        /// <summary>
        /// Appends records (one JSON line each, per stream) to each stream's current generation. committed is called for
        /// each stream once its records are stored, with the bytes they added.
        /// </summary>
        void Append(string key, int[] generations, IReadOnlyList<string>[] lines, Action<QueueFile, long> committed);

        /// <summary>
        /// Forces a stream generation's records to the device, so a power cut can't take them. A generation with no file
        /// is skipped. Safe to call from any thread: the queue makes its periodic syncs off the main thread.
        /// </summary>
        void Sync(string key, QueueFile file, int generation);

        /// <summary>Up to max records of a stream's generation after a position, each with its own position, oldest first.</summary>
        List<(string line, long position)> Read(string key, QueueFile file, int generation, long after, int max);

        /// <summary>The generations of a stream that have records stored, oldest first.</summary>
        List<int> Generations(string key, QueueFile file);

        /// <summary>
        /// Copies a stream's records after a position into another generation, replacing anything there, and forces them
        /// to the device. Returns the bytes copied; on failure deletes what it wrote and throws.
        /// </summary>
        long CopyTail(string key, QueueFile file, int fromGeneration, long after, int toGeneration);

        /// <summary>
        /// Writes a session's summary, keeping the one it replaces as the backup. durable forces it to the device first
        /// (sealing, compaction). Returns the change in bytes stored.
        /// </summary>
        long WriteSummary(string key, string json, bool durable);

        /// <summary>Deletes one generation of a stream (compaction, and the disk budget drops telemetry first). Returns the bytes freed.</summary>
        long DeleteStream(string key, QueueFile file, int generation);

        /// <summary>Deletes a session, its records and its backup summary. Returns the bytes freed.</summary>
        long DeleteSession(string key);

        /// <summary>Bytes a stream's generation holds.</summary>
        long StreamSize(string key, QueueFile file, int generation);

        /// <summary>Bytes a session's summary and its backup hold.</summary>
        long SummarySize(string key);

        /// <summary>Bytes every file of a session holds (summary, backup and every stream generation), without reading them.</summary>
        long SessionSize(string key);

        /// <summary>When a session's summary was last written (UTC), or null when that can't be told.</summary>
        DateTime? SummaryWrittenAt(string key);
    }
}
#endif
