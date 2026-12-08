#if !(UNITY_WEBGL && !UNITY_EDITOR)
using System;
using System.Collections.Generic;

namespace AbxrLib.Runtime.Services.Transport.Offline
{
    /// <summary>
    /// Where the durable queue keeps its sessions (offline RFC D13). <see cref="FileQueueStore"/> is the store on every
    /// platform with a disk. Sessions are named by their key; each has a summary (JSON) and three record streams.
    /// A position is opaque but increases within a stream (the file store uses byte offsets). Every call can throw on an
    /// I/O failure, and an append that throws wrote nothing the caller hasn't been told about.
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

        /// <summary>Complete records stored in a stream after a position.</summary>
        int CountAfter(string key, QueueFile file, long after);

        /// <summary>
        /// Appends records (one JSON line each, per stream). committed is called for each stream once its records are
        /// stored, with the bytes they added.
        /// </summary>
        void Append(string key, IReadOnlyList<string>[] lines, Action<QueueFile, long> committed);

        /// <summary>Up to max records after a position, each with its own position, oldest first.</summary>
        List<(string line, long position)> Read(string key, QueueFile file, long after, int max);

        /// <summary>
        /// Writes a session's summary, keeping the one it replaces as the backup. durable forces it to the device first
        /// (sealing, compaction). Returns the change in bytes stored.
        /// </summary>
        long WriteSummary(string key, string json, bool durable);

        /// <summary>Empties a stream the backend has answered for in full (live compaction). Returns the bytes freed; throws when it couldn't.</summary>
        long Truncate(string key, QueueFile file);

        /// <summary>Deletes one stream of a session (the disk budget drops telemetry first). Returns the bytes freed.</summary>
        long DeleteStream(string key, QueueFile file);

        /// <summary>Deletes a session, its records and its backup summary. Returns the bytes freed.</summary>
        long DeleteSession(string key);

        /// <summary>Bytes a stream holds.</summary>
        long StreamSize(string key, QueueFile file);

        /// <summary>Bytes a session's summary and its backup hold.</summary>
        long SummarySize(string key);
    }
}
#endif
