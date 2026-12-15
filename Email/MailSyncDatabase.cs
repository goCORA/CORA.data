using CORA.Core.Security;
using LiteDB;

namespace CORA.Data.Email;

/// <summary>
/// LiteDB-backed <see cref="IMailSyncStore"/> implementation, following the same
/// pattern as <see cref="ContactDatabase"/>. Tracks POP3 message UIDLs per account
/// and folder so that subsequent syncs only download headers for new messages,
/// and remembers local read state (POP3 has no server-side flags).
/// Singleton — the database file/collections are created on first use. The backing
/// file is encrypted at rest via <see cref="EncryptedLiteDbFile"/>.
/// </summary>
public class MailSyncDatabase : IMailSyncStore, ILocalMailArchive, IFlushableStore, IDisposable
{
    private const string SummariesCollection = "MailSummaries";
    private const string BodiesCollection = "MessageBodies";
    private const string DeletedCollection = "DeletedUidls";
    private const string CustomFoldersCollection = "CustomFolders";

    private readonly EncryptedLiteDbFile _file;
    private readonly ILiteCollection<MailSummaryDoc> _summaries;
    private readonly ILiteCollection<DeletedUidlDoc> _deletedUidls;
    private readonly ILiteCollection<MessageBodyDoc> _bodies;
    private readonly ILiteCollection<FolderInfoDoc> _folders;
    private readonly ILiteCollection<CustomFolderDoc> _customFolders;
    private readonly ILiteCollection<RescuedMessageDoc> _rescued;
    private readonly string _attachmentsRoot;
    private readonly string _bodiesRoot;
    // Tracks (accountKey, folder) pairs already checked for duplicate uids this process,
    // so the full-collection repair scan runs at most once per folder per app run instead
    // of on every message load (GetMessagesAsync/GetCachedSummariesAsync are called far
    // more often than a repair could ever be needed). ConcurrentDictionary since repairs
    // can be triggered concurrently from GetMessagesAsync and SyncFolderAsync.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _repairedFolders = new(StringComparer.OrdinalIgnoreCase);

    /// <param name="bodiesRoot">Where message text in its own files goes; by default <see cref="StoreFiles.BodiesDirectory"/> beside the attachments folder.</param>
    public MailSyncDatabase(string path, string attachmentsRoot, string? bodiesRoot = null)
    {
        _bodiesRoot = bodiesRoot
            ?? Path.Combine(Path.GetDirectoryName(Path.GetFullPath(attachmentsRoot)) ?? ".", StoreFiles.BodiesDirectory);
        _file = EncryptedLiteDbFile.Open(path);
        if (_file.WasMigrated)
        {
            // Opened with a retired key (a restored backup): the message files beside it are under
            // that key too, so they're rewritten under this device's key in the background
            // (ReencryptMessageFilesAsync, design step 7). Saved at once: the open has already
            // rewritten the database itself, so a later start can't tell any more.
            WriteMeta(MetaFilesReencryptPending, true);
            _file.Flush();
        }

        // Once all bodies have been compressed (see CompressExistingBodies), the next start gives
        // the space they used back. Must run before any collection is taken from the database.
        var compactBackup = path + ".before-compact.bak";
        if (ReadMeta(MetaCompactPending))
        {
            try
            {
                // Safety copy of the (still encrypted) file as it was, kept until the next start
                // has opened the compacted store successfully. Wiping all data deletes it too
                // (it is named after the store file).
                if (File.Exists(path))
                    File.Copy(path, compactBackup, overwrite: true);
                var compactClock = System.Diagnostics.Stopwatch.StartNew();
                var (before, after) = _file.Compact();
                System.Diagnostics.Debug.WriteLine($"[MailSync] compacted {before / 1048576.0:F1} MB -> {after / 1048576.0:F1} MB in {compactClock.ElapsedMilliseconds} ms");
                WriteMeta(MetaCompactPending, false);
            }
            catch (Exception ex)
            {
                // The database is unchanged; it simply stays larger. Try again next start.
                System.Diagnostics.Debug.WriteLine($"[MailSync] compaction failed: {ex.Message}");
            }
        }
        else if (File.Exists(compactBackup))
        {
            // The compacted store opened fine on a later start: the safety copy is no longer needed.
            try { File.Delete(compactBackup); } catch (Exception) { }
        }

        _summaries = _file.Database.GetCollection<MailSummaryDoc>("MailSummaries");
        _summaries.EnsureIndex(s => s.AccountKey);
        _summaries.EnsureIndex(s => s.FolderName);
        _summaries.EnsureIndex(s => s.NewestFirstKey);

        _deletedUidls = _file.Database.GetCollection<DeletedUidlDoc>("DeletedUidls");
        _deletedUidls.EnsureIndex(d => d.AccountKey);

        _bodies = _file.Database.GetCollection<MessageBodyDoc>("MessageBodies");
        _bodies.EnsureIndex(b => b.AccountKey);

        _folders = _file.Database.GetCollection<FolderInfoDoc>("FolderInfos");
        _folders.EnsureIndex(f => f.AccountKey);

        _customFolders = _file.Database.GetCollection<CustomFolderDoc>("CustomFolders");
        _customFolders.EnsureIndex(f => f.AccountKey);

        _rescued = _file.Database.GetCollection<RescuedMessageDoc>("RescuedMessages");
        _rescued.EnsureIndex(r => r.AccountKey);

        _attachmentsRoot = attachmentsRoot;
        Directory.CreateDirectory(_attachmentsRoot);

        if (!ReadMeta(MetaBodiesCompressed))
            _ = Task.Run(CompressExistingBodies);

#if DEBUG
        _ = Task.Run(() => LogSizeBreakdown(path));
#endif
    }

#if DEBUG
    /// <summary>
    /// Debug builds only: writes what the mail cache file is made of to the Output window
    /// (filter on "[DbSize]"), per collection and per account/folder, to decide how to shrink it.
    /// </summary>
    private void LogSizeBreakdown(string path)
    {
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var fileBytes = File.Exists(path) ? new FileInfo(path).Length : 0;
            System.Diagnostics.Debug.WriteLine($"[DbSize] file on disk: {fileBytes / 1048576.0:F1} MB");

            long total = 0;
            foreach (var name in _file.Database.GetCollectionNames().OrderBy(n => n))
            {
                long bytes = 0, count = 0;
                foreach (var doc in _file.Database.GetCollection(name).FindAll())
                {
                    bytes += BsonSerializer.Serialize(doc).Length;
                    count++;
                }
                total += bytes;
                System.Diagnostics.Debug.WriteLine($"[DbSize] {name}: {count} docs, {bytes / 1048576.0:F1} MB");
            }
            System.Diagnostics.Debug.WriteLine($"[DbSize] all documents: {total / 1048576.0:F1} MB (the rest of the file is indexes and free space)");
            long inFiles = 0, inFilesBytes = 0;
            foreach (var doc in _bodies.Find(b => b.BodyFile != null))
            {
                inFiles++;
                inFilesBytes += doc.BodyBytes;
            }
            System.Diagnostics.Debug.WriteLine($"[DbSize] message text in its own files: {inFiles} messages, {inFilesBytes / 1048576.0:F1} MB (outside this file)");

            // Bodies by account/folder, biggest first, and how much of them is HTML.
            var byFolder = new Dictionary<string, (long Count, long Bytes, long Html, long Text)>();
            foreach (var doc in _file.Database.GetCollection("MessageBodies").FindAll())
            {
                var key = $"{doc["AccountKey"].AsString} / {doc["FolderName"].AsString}";
                var html = doc["HtmlBody"].IsString ? doc["HtmlBody"].AsString.Length : 0;
                var text = doc["TextBody"].IsString ? doc["TextBody"].AsString.Length : 0;
                byFolder.TryGetValue(key, out var v);
                byFolder[key] = (v.Count + 1, v.Bytes + BsonSerializer.Serialize(doc).Length, v.Html + html, v.Text + text);
            }
            foreach (var (key, v) in byFolder.OrderByDescending(kv => kv.Value.Bytes).Take(25))
                System.Diagnostics.Debug.WriteLine(
                    $"[DbSize] bodies {key}: {v.Count} messages, {v.Bytes / 1048576.0:F1} MB (HTML {v.Html / 1048576.0:F1} M chars, text {v.Text / 1048576.0:F1} M chars)");

            System.Diagnostics.Debug.WriteLine($"[DbSize] done in {started.ElapsedMilliseconds} ms");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DbSize] failed: {ex.Message}");
        }
    }
#endif

    public void Dispose() => _file.Dispose();

    // --- Body compression --------------------------------------------------------------------
    // Message bodies (mostly HTML) were by far the largest part of this store, and the whole
    // store is re-encrypted and rewritten on every save. They are now kept Brotli-compressed in
    // HtmlBodyZ/TextBodyZ (typically a fifth to a tenth of the size); compression happens before
    // the store is encrypted, so nothing on disk is less protected. Older rows that still hold
    // plain HtmlBody/TextBody are read as they are and converted once in the background.

    private const string MetaBodiesCompressed = "BodiesCompressed";
    private const string MetaCompactPending = "CompactPending";

    private bool ReadMeta(string key)
    {
        var doc = _file.Database.GetCollection("Meta").FindById(key);
        return doc is not null && doc["Value"].IsBoolean && doc["Value"].AsBoolean;
    }

    private void WriteMeta(string key, bool value) =>
        _file.Database.GetCollection("Meta").Upsert(new BsonDocument { ["_id"] = key, ["Value"] = value });

    internal static byte[]? PackText(string? text)
    {
        if (text is null)
            return null;
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        using var output = new MemoryStream(bytes.Length / 4 + 16);
        using (var brotli = new System.IO.Compression.BrotliStream(output, System.IO.Compression.CompressionLevel.Optimal, leaveOpen: true))
            brotli.Write(bytes, 0, bytes.Length);
        return output.ToArray();
    }

    internal static string? UnpackText(byte[]? packed, string? legacy)
    {
        if (packed is null)
            return legacy;
        try
        {
            using var input = new MemoryStream(packed);
            using var brotli = new System.IO.Compression.BrotliStream(input, System.IO.Compression.CompressionMode.Decompress);
            using var output = new MemoryStream(packed.Length * 4);
            brotli.CopyTo(output);
            return System.Text.Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
        }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException)
        {
            // A damaged entry must not stop the message from opening at all: show what we have.
            System.Diagnostics.Debug.WriteLine($"[MailSync] could not decompress a stored body: {ex.Message}");
            return legacy;
        }
    }

    /// <summary>
    /// One-time background conversion of bodies stored before compression existed. Each row is
    /// re-read and updated on its own (Update, never Upsert), so a row that was moved or deleted
    /// meanwhile is simply skipped. When done, the next start compacts the store.
    /// </summary>
    private void CompressExistingBodies()
    {
        try
        {
            var started = System.Diagnostics.Stopwatch.StartNew();
            var ids = _bodies.Query()
                .Where(b => b.HtmlBody != null || b.TextBody != null)
                .Select(b => b.Id)
                .ToList();

            foreach (var id in ids)
            {
                var doc = _bodies.FindById(id);
                if (doc is null || (doc.HtmlBody is null && doc.TextBody is null))
                    continue;
                doc.HtmlBodyZ ??= PackText(doc.HtmlBody);
                doc.TextBodyZ ??= PackText(doc.TextBody);
                doc.HtmlBody = null;
                doc.TextBody = null;
                _bodies.Update(doc);
            }

            WriteMeta(MetaBodiesCompressed, true);
            if (ids.Count > 0)
                WriteMeta(MetaCompactPending, true);
            System.Diagnostics.Debug.WriteLine($"[MailSync] compressed {ids.Count} stored bodies in {started.ElapsedMilliseconds} ms; space is given back at the next start");
        }
        catch (Exception ex)
        {
            // Unconverted rows still read fine; the conversion is retried at the next start.
            System.Diagnostics.Debug.WriteLine($"[MailSync] body compression failed: {ex.Message}");
        }
    }

    void IFlushableStore.Flush() => _file.Flush();
    void IFlushableStore.SuppressFlush() => _file.SuppressFlush();

    public Task<List<MailMessageIdentity>> GetMessageIdentitiesAsync(
        string accountKey, CancellationToken cancellationToken = default) =>
        Task.Run(() => _summaries.Find(s => s.AccountKey == accountKey)
            .Where(s => !string.IsNullOrEmpty(s.MessageId))
            .Select(s => new MailMessageIdentity { FolderName = s.FolderName, Uid = s.Uid, MessageId = s.MessageId })
            .ToList(), cancellationToken);

    public Task FillMissingToAsync(
        string accountKey, string folderFullName, IReadOnlyDictionary<string, string> toByUidl,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            foreach (var (uidl, to) in toByUidl)
            {
                if (string.IsNullOrWhiteSpace(to))
                    continue;
                var doc = _summaries.FindById(MakeKey(accountKey, folderFullName, uidl));
                if (doc is null || !string.IsNullOrWhiteSpace(doc.To))
                    continue;
                doc.To = to;
                UpdateSummary(doc);
            }
        }, cancellationToken);

    public Task MarkLocalOnlyAsync(
        string accountKey, string folderFullName, IEnumerable<string> uidls,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            foreach (var uidl in uidls)
            {
                var doc = _summaries.FindById(MakeKey(accountKey, folderFullName, uidl));
                if (doc is null || doc.IsLocalOnly)
                    continue;
                doc.IsLocalOnly = true;
                UpdateSummary(doc);
            }
        }, cancellationToken);

    private static string MakeKey(string accountKey, string folderFullName, string uidl) =>
        string.Join("|", accountKey, folderFullName, uidl);

    // One folder's rows, read through the _id index ("account|folder|uidl"). Finding them by
    // AccountKey and FolderName used one of those indexes and then loaded every row of the whole
    // account (or every account's rows of that folder name) to pick out the folder: about 400 ms
    // for the first page of a big mailbox, and every saved body on each background-fill plan
    // (Joe 2026-11-28). The check after the index keeps a folder whose name starts like this one
    // followed by "|" out. Case-insensitive, like LiteDB's own comparisons.
    private static string FolderPrefix(string accountKey, string folderFullName) =>
        MakeKey(accountKey, folderFullName, string.Empty);

    private static bool InFolder(string rowAccount, string rowFolder, string accountKey, string folderFullName) =>
        string.Equals(rowAccount, accountKey, StringComparison.OrdinalIgnoreCase)
        && string.Equals(rowFolder, folderFullName, StringComparison.OrdinalIgnoreCase);

    private IEnumerable<MailSummaryDoc> SummariesIn(string accountKey, string folderFullName) =>
        _summaries.Find(Query.StartsWith("_id", FolderPrefix(accountKey, folderFullName)))
            .Where(s => InFolder(s.AccountKey, s.FolderName, accountKey, folderFullName));

    private IEnumerable<MessageBodyDoc> BodiesIn(string accountKey, string folderFullName) =>
        _bodies.Find(Query.StartsWith("_id", FolderPrefix(accountKey, folderFullName)))
            .Where(b => InFolder(b.AccountKey, b.FolderName, accountKey, folderFullName));

    private IEnumerable<DeletedUidlDoc> DeletedIn(string accountKey, string folderFullName) =>
        _deletedUidls.Find(Query.StartsWith("_id", FolderPrefix(accountKey, folderFullName)))
            .Where(d => InFolder(d.AccountKey, d.FolderName, accountKey, folderFullName));

    /// <summary>How many messages are cached in a folder, counted on the _id index.</summary>
    public Task<int> CountCachedAsync(string accountKey, string folderFullName, CancellationToken cancellationToken = default) =>
        Task.Run(() => _summaries.Count(Query.StartsWith("_id", FolderPrefix(accountKey, folderFullName))), cancellationToken);

    /// <summary>
    /// Repairs Trash rows written by an older, buggy version of <see cref="MoveToTrashAsync"/>
    /// that cleared Uidl to string.Empty instead of keeping it in sync with the row's id.
    /// The id was still built as "accountKey|folder|&lt;guid&gt;" at move time, so the guid can
    /// be recovered from the id itself and written back as the row's Uidl. No-ops for rows
    /// that already have a Uidl.
    /// </summary>
    private string RepairUidlIfEmpty(MailSummaryDoc doc)
    {
        if (!string.IsNullOrEmpty(doc.Uidl))
            return doc.Uidl;

        var idx = doc.Id.LastIndexOf('|');
        if (idx < 0 || idx == doc.Id.Length - 1)
            return doc.Uidl;

        var recovered = doc.Id[(idx + 1)..];
        if (string.IsNullOrEmpty(recovered))
            return doc.Uidl;

        doc.Uidl = recovered;
        UpdateSummary(doc);

        // The body row shares the same id, so its Uidl needs the same repair for consistency
        // (GetBodyAsync itself only needs the id, but keep the field truthful).
        var bodyDoc = _bodies.FindById(doc.Id);
        if (bodyDoc is not null && string.IsNullOrEmpty(bodyDoc.Uidl))
        {
            bodyDoc.Uidl = recovered;
            _bodies.Update(bodyDoc);
        }

        return recovered;
    }

    public Task<HashSet<string>> GetKnownUidlsAsync(
        string accountKey, string folderFullName, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var result = new HashSet<string>();

            foreach (var s in SummariesIn(accountKey, folderFullName))
                result.Add(s.Uidl);

            foreach (var d in DeletedIn(accountKey, folderFullName))
                result.Add(d.Uidl);

            return result;
        }, cancellationToken);

    public Task<HashSet<string>> GetUidlsMissingBodyAsync(
        string accountKey, string folderFullName, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var summaryUidls = SummariesIn(accountKey, folderFullName)
                .Select(s => s.Uidl)
                .ToHashSet();

            // Only the ids, read from the _id index ("account|folder|uidl"): reading the body rows
            // themselves (every saved body, compressed text and all) on each plan of the background
            // fill was what made Android stutter (Joe 2026-11-28).
            var prefix = FolderPrefix(accountKey, folderFullName);
            var bodyUidls = _bodies.Query()
                .Where(Query.StartsWith("_id", prefix))
                .Select(b => b.Id)
                .ToEnumerable()
                .Select(id => id[prefix.Length..])
                .ToHashSet();

            summaryUidls.ExceptWith(bodyUidls);
            return summaryUidls;
        }, cancellationToken);

    public Task UpsertAsync(
        string accountKey, string folderFullName, IEnumerable<StoredMailSummary> summaries,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            foreach (var summary in summaries)
            {
                var id = MakeKey(accountKey, folderFullName, summary.Uidl);
                var existing = _summaries.FindById(id);
                var isRead = existing?.IsRead ?? summary.IsRead;
                var isImportant = existing?.IsImportant ?? summary.IsImportant;

                UpsertSummary(new MailSummaryDoc
                {
                    Id = id,
                    AccountKey = accountKey,
                    FolderName = folderFullName,
                    Uidl = summary.Uidl,
                    Uid = summary.Uid,
                    From = summary.From,
                    To = Coalesce(summary.To, existing?.To),
                    Subject = summary.Subject,
                    Date = summary.Date,
                    IsRead = isRead,
                    HasAttachments = summary.HasAttachments,
                    IsLocalOnly = existing?.IsLocalOnly ?? summary.IsLocalOnly,
                    IsImportant = isImportant,

                    // Prefer freshly-captured headers, but never let a summary that lacks them
                    // wipe values already stored - that keeps a later backfill idempotent and
                    // protects rows whose headers were captured by a different code path.
                    MessageId = Coalesce(summary.MessageId, existing?.MessageId),
                    InReplyTo = Coalesce(summary.InReplyTo, existing?.InReplyTo),
                    References = Coalesce(summary.References, existing?.References),
                });
            }
        }, cancellationToken);

    private static string SortKeyOf(MailSummaryDoc doc) =>
        MakeKey(doc.AccountKey, doc.FolderName,
            (long.MaxValue - doc.Date.UtcTicks).ToString("D19", System.Globalization.CultureInfo.InvariantCulture));

    // Every write of a summary goes through these two, so its sort key always matches its folder and date.
    private void UpsertSummary(MailSummaryDoc doc)
    {
        doc.NewestFirstKey = SortKeyOf(doc);
        _summaries.Upsert(doc);
    }

    private void UpdateSummary(MailSummaryDoc doc)
    {
        doc.NewestFirstKey = SortKeyOf(doc);
        _summaries.Update(doc);
    }

    private StoredMailSummary ToStored(MailSummaryDoc s) => new()
    {
        Uidl = RepairUidlIfEmpty(s),
        Uid = s.Uid,
        From = s.From,
        To = s.To ?? string.Empty,
        Subject = s.Subject,
        Date = s.Date,
        IsRead = s.IsRead,
        HasAttachments = s.HasAttachments,
        IsLocalOnly = s.IsLocalOnly,
        IsImportant = s.IsImportant,
        MessageId = s.MessageId ?? string.Empty,
        InReplyTo = s.InReplyTo ?? string.Empty,
        References = s.References ?? string.Empty,
    };

    /// <summary>
    /// One page of a folder, newest first, read from the sort-key index: the first page of a
    /// 2,050-message Inbox read all 2,050 rows (Joe 2026-11-28). When some rows of the folder
    /// have no sort key yet (written before it existed), the whole folder is read once and their
    /// keys are written. Trash goes through <see cref="GetCachedSummariesAsync"/> for its repair.
    /// </summary>
    public async Task<List<StoredMailSummary>> GetCachedPageAsync(
        string accountKey, string folderFullName, int skip, int take, CancellationToken cancellationToken = default)
    {
        if (string.Equals(folderFullName, "Trash", StringComparison.OrdinalIgnoreCase))
            return (await GetCachedSummariesAsync(accountKey, folderFullName, cancellationToken).ConfigureAwait(false))
                .Skip(skip).Take(take).ToList();

        return await Task.Run(() =>
        {
            var prefix = FolderPrefix(accountKey, folderFullName);
            var rows = _summaries.Count(Query.StartsWith("_id", prefix));
            var keyed = _summaries.Count(Query.StartsWith(nameof(MailSummaryDoc.NewestFirstKey), prefix));
            if (keyed == rows)
            {
                var page = _summaries.Query()
                    .Where(Query.StartsWith(nameof(MailSummaryDoc.NewestFirstKey), prefix))
                    .OrderBy(s => s.NewestFirstKey)
                    .Skip(skip)
                    .Limit(take)
                    .ToList()
                    .Where(s => InFolder(s.AccountKey, s.FolderName, accountKey, folderFullName))
                    .ToList();
                // Never a short page: if the index gave fewer than the folder holds, read it all below.
                if (page.Count >= Math.Min(take, Math.Max(0, rows - skip)))
                    return page.Select(ToStored).ToList();
                System.Diagnostics.Debug.WriteLine(
                    $"[MailCache] {folderFullName}: the index gave {page.Count} of {Math.Min(take, rows - skip)} rows; reading the whole folder");
            }

            var all = SummariesIn(accountKey, folderFullName).ToList();
            foreach (var doc in all.Where(d => d.NewestFirstKey != SortKeyOf(d)))
                UpdateSummary(doc);
            return all.OrderByDescending(s => s.Date).Skip(skip).Take(take).Select(ToStored).ToList();
        }, cancellationToken).ConfigureAwait(false);
    }

    public Task<List<StoredMailSummary>> GetCachedSummariesAsync(
        string accountKey, string folderFullName, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var docs = SummariesIn(accountKey, folderFullName)
                .OrderByDescending(s => s.Date)
                .ToList();

            // Trash rows written before MoveToTrashAsync started reassigning Uid can still
            // carry the Uid they had in their original folder, which may collide with another
            // message moved there from a different folder/position. Since Uid is the only key
            // used to address a message within a folder elsewhere in the app, a collision means
            // acting on one Trash message (e.g. permanent delete) can silently affect the wrong
            // one instead. Repair any duplicates found on read by reassigning fresh Uids.
            // Only do this once per folder per process: it's a full-collection scan+rewrite,
            // and once repaired a folder cannot develop new duplicates just by being read.
            if (string.Equals(folderFullName, "Trash", StringComparison.OrdinalIgnoreCase)
                && _repairedFolders.TryAdd(MakeKey(accountKey, folderFullName, "__trash-dupe-check__"), 0))
                RepairDuplicateUids(accountKey, folderFullName, docs);

            return docs.Select(ToStored).ToList();
        }, cancellationToken);

    /// <summary>
    /// Returns <paramref name="incoming"/> when it has a value, otherwise falls back to what is
    /// already stored. Used for threading headers so a sync path that does not capture them
    /// leaves existing values intact instead of blanking them.
    /// </summary>
    private static string Coalesce(string? incoming, string? existing) =>
        !string.IsNullOrWhiteSpace(incoming) ? incoming
        : !string.IsNullOrWhiteSpace(existing) ? existing
        : string.Empty;

    /// <summary>Reassigns a fresh, unique Uid to every summary after the first found with a given Uid.</summary>
    private void RepairDuplicateUids(string accountKey, string folderFullName, List<MailSummaryDoc> docs)
    {
        var seenUids = new HashSet<uint>();
        foreach (var doc in docs)
        {
            if (seenUids.Add(doc.Uid))
                continue;

            doc.Uid = NextUid(accountKey, folderFullName);
            seenUids.Add(doc.Uid);
            UpdateSummary(doc);
        }
    }

    /// <summary>
    /// POP3-only maintenance: repairs a folder whose summaries have colliding uids, e.g. from
    /// before uids were reserved uniquely (see <see cref="ReserveUidAsync"/>) instead of being
    /// derived from a positional server index that could clash with an already-cached message.
    /// Callers must only invoke this for POP3 accounts/folders — IMAP uids are the server's own
    /// stable identifiers and must never be reassigned.
    /// </summary>
    public Task RepairDuplicateUidsAsync(
        string accountKey, string folderFullName, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            // This is a full-collection scan; once a folder has been checked in this process
            // it cannot develop new uid duplicates just from normal reads/syncs, so skip repeat
            // scans on every message load/sync to avoid unnecessary LiteDB work.
            if (!_repairedFolders.TryAdd(MakeKey(accountKey, folderFullName, "__dupe-check__"), 0))
                return;

            var docs = SummariesIn(accountKey, folderFullName).ToList();
            RepairDuplicateUids(accountKey, folderFullName, docs);
        }, cancellationToken);

    public Task SetReadStateAsync(
        string accountKey, string folderFullName, string uidl, bool isRead,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            // Try the fast primary-key lookup first, then fall back to a field query
            // so a key-construction mismatch never silently leaves the entry unchanged.
            var id = MakeKey(accountKey, folderFullName, uidl);
            var doc = _summaries.FindById(id)
                   ?? _summaries.FindOne(s =>
                          s.AccountKey == accountKey &&
                          s.FolderName == folderFullName &&
                          s.Uidl == uidl);

            if (doc is null)
            {
                // Fall back to matching by uid (numeric) in case the uidl string format
                // differs between sync and update (e.g. IMAP uid stored as "123" vs uint).
                if (uint.TryParse(uidl, out var numericUid))
                    doc = _summaries.FindOne(s =>
                              s.AccountKey == accountKey &&
                              s.FolderName == folderFullName &&
                              s.Uid == numericUid);
            }

            if (doc is null)
                return;

            doc.IsRead = isRead;
            UpdateSummary(doc);
        }, cancellationToken);

    public Task SetImportantAsync(
        string accountKey, string folderFullName, string uidl, bool isImportant,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var id = MakeKey(accountKey, folderFullName, uidl);
            var doc = _summaries.FindById(id)
                   ?? _summaries.FindOne(s =>
                          s.AccountKey == accountKey &&
                          s.FolderName == folderFullName &&
                          s.Uidl == uidl);

            if (doc is null)
            {
                if (uint.TryParse(uidl, out var numericUid))
                    doc = _summaries.FindOne(s =>
                              s.AccountKey == accountKey &&
                              s.FolderName == folderFullName &&
                              s.Uid == numericUid);
            }

            if (doc is null)
                return;

            doc.IsImportant = isImportant;
            UpdateSummary(doc);
        }, cancellationToken);

    public Task<string?> GetUidlForUidAsync(
        string accountKey, string folderFullName, uint uid, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
            SummariesIn(accountKey, folderFullName)
                .Where(s => s.Uid == uid)
                .Select(s => (string?)RepairUidlIfEmpty(s))
                .FirstOrDefault(), cancellationToken);

    public Task DeleteAsync(
        string accountKey, string folderFullName, string uidl, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var id = MakeKey(accountKey, folderFullName, uidl);

            var body = _bodies.FindById(id);
            var cachePaths = body?.Attachments.Select(a => a.CachePath).Where(p => !string.IsNullOrEmpty(p)).Select(ResolveCachePath).ToList()
                              ?? [];

            _summaries.Delete(id);
            _bodies.Delete(id);
            if (body?.BodyFile is { } bodyFile)
                DeleteBodyFile(bodyFile);

            _deletedUidls.Upsert(new DeletedUidlDoc
            {
                Id = id,
                AccountKey = accountKey,
                FolderName = folderFullName,
                Uidl = uidl,
            });

            foreach (var path in cachePaths)
            {
                try
                {
                    if (File.Exists(path))
                        File.Delete(path);
                }
                catch
                {
                    // Best-effort cleanup; a stray cache file is not worth failing the delete over.
                }
            }
        }, cancellationToken);

    public Task MoveSyncedMessageAsync(
        string accountKey, string sourceFolderFullName, string sourceUidl,
        string destinationFolderFullName, uint destinationUid, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var sourceId = MakeKey(accountKey, sourceFolderFullName, sourceUidl);
            var destUidl = destinationUid.ToString();
            var destId = MakeKey(accountKey, destinationFolderFullName, destUidl);

            var summary = _summaries.FindById(sourceId);
            if (summary is not null)
            {
                _summaries.Delete(sourceId);
                summary.Id = destId;
                summary.FolderName = destinationFolderFullName;
                summary.Uid = destinationUid;
                summary.Uidl = destUidl;
                summary.IsLocalOnly = false;
                UpsertSummary(summary);
            }

            var body = _bodies.FindById(sourceId);
            if (body is not null)
            {
                _bodies.Delete(sourceId);
                body.Id = destId;
                body.FolderName = destinationFolderFullName;
                body.Uidl = destUidl;
                _bodies.Upsert(body);
            }

            // The destination row is a real server message now; never let a stale tombstone hide it.
            _deletedUidls.Delete(destId);

            // Same as DeleteAsync: the source folder must not re-add the message on its next sync.
            _deletedUidls.Upsert(new DeletedUidlDoc
            {
                Id = sourceId,
                AccountKey = accountKey,
                FolderName = sourceFolderFullName,
                Uidl = sourceUidl,
            });
        }, cancellationToken);

    public Task MoveLocalMessageAsync(
        string accountKey, string sourceFolderFullName, string destinationFolderFullName, string uidl,
        CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var sourceId = MakeKey(accountKey, sourceFolderFullName, uidl);
            var destId = MakeKey(accountKey, destinationFolderFullName, uidl);

            var summary = _summaries.FindById(sourceId);
            if (summary is not null)
            {
                _summaries.Delete(sourceId);
                summary.Id = destId;
                summary.FolderName = destinationFolderFullName;
                // Assign a fresh Uid that is unique within the destination folder so
                // the moved message can be addressed/read correctly from there.
                summary.Uid = NextUid(accountKey, destinationFolderFullName);
                // Mark this row as locally-moved (not synced from the server), so a
                // subsequent server sync of the destination folder never treats its
                // (possibly non-server) Uidl as an orphan and moves it straight back
                // to Trash - see SyncFolderAsync's orphan-pruning in MailKitEmailService.
                summary.IsLocalOnly = true;
                UpsertSummary(summary);
            }

            var body = _bodies.FindById(sourceId);
            if (body is not null)
            {
                _bodies.Delete(sourceId);
                body.Id = destId;
                body.FolderName = destinationFolderFullName;
                _bodies.Upsert(body);
            }

            // Record a tombstone in the source folder so a background sync of that folder
            // never re-adds the message we just moved away from it.
            _deletedUidls.Upsert(new DeletedUidlDoc
            {
                Id = sourceId,
                AccountKey = accountKey,
                FolderName = sourceFolderFullName,
                Uidl = uidl,
            });
        }, cancellationToken);

    // Tracks the highest Uid handed out so far per (accountKey, folderFullName) this
    // process, seeded lazily from the DB's current max on first use. NextUid must not
    // rely solely on querying _summaries for the current max: callers (e.g. SyncFolderAsync)
    // reserve a uid for each new message *before* the whole batch is upserted at the end of
    // the sync loop, so every reservation within the same sync would otherwise see the same
    // stale DB max and hand out the same (colliding) uid to every new message in the batch.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, uint> _uidCounters = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Returns a Uid guaranteed not to already be in use by any summary in the given account/folder.</summary>
    private uint NextUid(string accountKey, string folderFullName)
    {
        var counterKey = MakeKey(accountKey, folderFullName, "__uid-counter__");
        return _uidCounters.AddOrUpdate(
            counterKey,
            _ => SeedUidCounter(accountKey, folderFullName) + 1,
            (_, current) => current + 1);
    }

    private uint SeedUidCounter(string accountKey, string folderFullName)
    {
        var maxUid = SummariesIn(accountKey, folderFullName)
            .Select(s => (uint?)s.Uid)
            .Max();
        return maxUid ?? 0;
    }

    public Task<uint> ReserveUidAsync(
        string accountKey, string folderFullName, CancellationToken cancellationToken = default) =>
        Task.Run(() => NextUid(accountKey, folderFullName), cancellationToken);

    public Task MoveToTrashAsync(
        string accountKey, string sourceFolderFullName, string uidl, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            MoveToTrashCore(accountKey, sourceFolderFullName, uidl);
        }, cancellationToken);

    private void MoveToTrashCore(string accountKey, string sourceFolderFullName, string uidl)
    {
            const string trashFolder = "Trash";
            var sourceId = MakeKey(accountKey, sourceFolderFullName, uidl);

            // A message moved into Trash has no reliable server UIDL any more (it may have
            // already been removed from the server, or be an orphaned local copy), so key
            // the Trash copy on a freshly generated id instead. The generated id is also
            // stored back as the Uidl so later lookups (which resolve uid -> Uidl -> body id)
            // can still find the body; clearing it to string.Empty would make the summary and
            // body ids disagree and the message would fail to load from cache.
            var trashUidl = Guid.NewGuid().ToString("N");
            var trashId = MakeKey(accountKey, trashFolder, trashUidl);

            var summary = _summaries.FindById(sourceId);
            if (summary is not null)
            {
                _summaries.Delete(sourceId);
                summary.Id = trashId;
                summary.FolderName = trashFolder;
                summary.Uidl = trashUidl;

                // The Uid a message had in its source folder (a POP3 positional index) has
                // no meaning in Trash and can collide with another message moved there from a
                // different source folder/position. Since Uid is the only key the rest of the
                // app (GetUidlForUidAsync, SetReadStateAsync, DeleteAsync, ...) uses to address
                // a message within a folder, a collision means an action on one Trash message
                // (e.g. permanent delete) can silently resolve to and affect a different one.
                // Reassign a Uid that is guaranteed unique within Trash for this account.
                summary.Uid = NextUid(accountKey, trashFolder);
                UpsertSummary(summary);
            }

            var body = _bodies.FindById(sourceId);
            if (body is not null)
            {
                _bodies.Delete(sourceId);
                body.Id = trashId;
                body.FolderName = trashFolder;
                body.Uidl = trashUidl;
                _bodies.Upsert(body);
            }

            // Record a tombstone in the source folder so a background sync of that folder
            // never re-adds the message we just moved away from it.
            _deletedUidls.Upsert(new DeletedUidlDoc
            {
                Id = sourceId,
                AccountKey = accountKey,
                FolderName = sourceFolderFullName,
                Uidl = uidl,
            });
    }

    public Task UpsertBodyAsync(
        string accountKey, string folderFullName, string uidl, StoredMailBody body,
        CancellationToken cancellationToken = default, bool inOwnFile = false) =>
        Task.Run(() =>
        {
            var id = MakeKey(accountKey, folderFullName, uidl);
            var existing = _bodies.FindById(id);
            var doc = new MessageBodyDoc
            {
                Id = id,
                AccountKey = accountKey,
                FolderName = folderFullName,
                Uidl = uidl,
                To = body.To,
                Attachments = body.Attachments,
                InlinePartsChecked = body.InlinePartsChecked,
            };
            var textZ = PackText(body.TextBody);
            var htmlZ = PackText(body.HtmlBody);
            if (inOwnFile)
            {
                // The same file again when the message is saved again (e.g. after an attachment
                // download): written first, then the row, so a crash never leaves a row without its file.
                doc.BodyFile = existing?.BodyFile;
                WriteBodyFile(doc, textZ, htmlZ);
                _bodies.Upsert(doc);
                return;
            }

            doc.TextBodyZ = textZ;
            doc.HtmlBodyZ = htmlZ;
            _bodies.Upsert(doc);
            if (existing?.BodyFile is { } oldFile)
                DeleteBodyFile(oldFile);
        }, cancellationToken);

    public Task<StoredMailBody?> GetBodyAsync(
        string accountKey, string folderFullName, string uidl, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var id = MakeKey(accountKey, folderFullName, uidl);
            var doc = _bodies.FindById(id);
            if (doc is null)
                return null;

            byte[]? textZ = doc.TextBodyZ, htmlZ = doc.HtmlBodyZ;
            if (doc.BodyFile is not null && !TryReadBodyFile(doc.BodyFile, out textZ, out htmlZ))
                return null;   // its file is gone: treated as not saved, so the message is fetched again

            return new StoredMailBody
            {
                To = doc.To,
                TextBody = UnpackText(textZ, doc.TextBody),
                HtmlBody = UnpackText(htmlZ, doc.HtmlBody),
                Attachments = doc.Attachments,
                InlinePartsChecked = doc.InlinePartsChecked,
            };
        }, cancellationToken);

    // ---- Message text in its own encrypted file (claude/design-mail-body-files.md) ----------
    // The file holds the two packed texts as one small BSON document {t, h}; its name is random,
    // so nothing about the message shows on disk, and it stays the same when the row moves.

    private string BodyFilePath(string bodyFile) =>
        Path.Combine(_bodiesRoot, bodyFile[..2], bodyFile + ".cora");

    private void WriteBodyFile(MessageBodyDoc doc, byte[]? textZ, byte[]? htmlZ)
    {
        doc.BodyFile ??= Guid.NewGuid().ToString("N");
        var bytes = BsonSerializer.Serialize(new BsonDocument
        {
            ["t"] = textZ is null ? BsonValue.Null : new BsonValue(textZ),
            ["h"] = htmlZ is null ? BsonValue.Null : new BsonValue(htmlZ),
        });
        EncryptedBlobFile.Write(BodyFilePath(doc.BodyFile), bytes);
        doc.BodyBytes = bytes.Length;
        doc.TextBodyZ = doc.HtmlBodyZ = null;
        doc.TextBody = doc.HtmlBody = null;
    }

    private bool TryReadBodyFile(string bodyFile, out byte[]? textZ, out byte[]? htmlZ)
    {
        textZ = htmlZ = null;
        byte[]? bytes;
        try
        {
            bytes = EncryptedBlobFile.Read(BodyFilePath(bodyFile));
        }
        catch (Exception ex)
        {
            // Unreadable for any reason: the message is fetched again rather than failing to open.
            System.Diagnostics.Debug.WriteLine($"[MailSync] could not read a message file: {ex.Message}");
            return false;
        }
        if (bytes is null)
            return false;
        try
        {
            var doc = BsonSerializer.Deserialize(bytes);
            textZ = doc["t"].IsBinary ? doc["t"].AsBinary : null;
            htmlZ = doc["h"].IsBinary ? doc["h"].AsBinary : null;
            return true;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[MailSync] a message file is damaged: {ex.Message}");
            return false;
        }
        finally
        {
            Cora.Wipe(bytes);
        }
    }

    public async Task<int> MoveBodiesIntoFilesAsync(
        Func<string, string, bool> isServerMail, Func<Task>? waitForQuiet = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(isServerMail);
        const int batchSize = 50;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var moved = 0;
        var lastId = string.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var after = lastId;
            var (movedHere, last, count) = await Task.Run(() =>
            {
                // Rows still holding their text, in id order from where the last batch stopped
                // (rows that stay, such as POP3 mail, are passed over, not read again).
                var batch = _bodies.Query()
                    .Where(Query.EQ(nameof(MessageBodyDoc.BodyFile), BsonValue.Null))
                    .Where(Query.GT("_id", after))
                    .OrderBy(b => b.Id)
                    .Limit(batchSize)
                    .ToList();
                var n = 0;
                foreach (var doc in batch)
                {
                    if (!isServerMail(doc.AccountKey, doc.FolderName))
                        continue;
                    var textZ = doc.TextBodyZ ?? PackText(doc.TextBody);
                    var htmlZ = doc.HtmlBodyZ ?? PackText(doc.HtmlBody);
                    if (textZ is null && htmlZ is null)
                        continue;
                    // File first, then the row without its text (WriteBodyFile clears it).
                    WriteBodyFile(doc, textZ, htmlZ);
                    _bodies.Update(doc);
                    n++;
                }
                return (n, batch.Count > 0 ? batch[^1].Id : after, batch.Count);
            }, cancellationToken).ConfigureAwait(false);

            moved += movedHere;
            lastId = last;
            if (count < batchSize)
                break;
            if (waitForQuiet is not null)
                await waitForQuiet().ConfigureAwait(false);
        }

        if (moved > 0)
            WriteMeta(MetaCompactPending, true);   // the space is given back at the next start
        System.Diagnostics.Debug.WriteLine($"[MailSync] moved {moved} saved messages into their own files in {clock.ElapsedMilliseconds} ms");
        return moved;
    }

    // Files younger than this are left alone by the sweep: a body file is written before its row.
    internal static readonly TimeSpan OrphanMinimumAge = TimeSpan.FromMinutes(10);

    public async Task<int> SweepOrphanBodyFilesAsync(Func<Task>? waitForQuiet = null, CancellationToken cancellationToken = default)
    {
        // The names the rows point to (rows hold no text any more, so this read is small): message
        // files, and encrypted attachments (their random name, wherever the saved path pointed).
        var (bodyNames, attachmentNames) = await Task.Run(() =>
        {
            var bodies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var attachments = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var doc in _bodies.FindAll())
            {
                if (doc.BodyFile is { } bodyFile)
                    bodies.Add(bodyFile);
                foreach (var attachment in doc.Attachments)
                {
                    if (!string.IsNullOrEmpty(attachment.CachePath) && IsEncryptedAttachment(attachment.CachePath))
                        attachments.Add(Path.GetFileNameWithoutExtension(attachment.CachePath.Replace('\\', '/').Split('/')[^1]));
                }
            }
            return (bodies, attachments);
        }, cancellationToken).ConfigureAwait(false);

        return await Task.Run(async () =>
        {
            var seen = 0;
            var tooYoung = DateTime.UtcNow - OrphanMinimumAge;

            async Task<(int Files, int Deleted)> SweepAsync(IEnumerable<string> files, HashSet<string> referenced)
            {
                var (count, deleted) = (0, 0);
                foreach (var path in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    count++;
                    if (++seen % 200 == 0 && waitForQuiet is not null)
                        await waitForQuiet().ConfigureAwait(false);
                    if (referenced.Contains(Path.GetFileNameWithoutExtension(path)))
                        continue;
                    try
                    {
                        if (File.GetLastWriteTimeUtc(path) > tooYoung)
                            continue;   // a file is written before its row: a save may be under way
                        File.Delete(path);
                        deleted++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Tried again next time.
                    }
                }
                return (count, deleted);
            }

            var bodies = await SweepAsync(
                Directory.Exists(_bodiesRoot) ? Directory.EnumerateFiles(_bodiesRoot, "*.cora", SearchOption.AllDirectories) : [],
                bodyNames).ConfigureAwait(false);
            var attachments = await SweepAsync(EncryptedAttachmentFiles(), attachmentNames).ConfigureAwait(false);
            System.Diagnostics.Debug.WriteLine(
                $"[MailSync] message file sweep: {bodies.Files} files, {bodies.Deleted} left over and deleted; " +
                $"attachments: {attachments.Files} files, {attachments.Deleted} left over and deleted");
            return bodies.Deleted + attachments.Deleted;
        }, cancellationToken).ConfigureAwait(false);
    }

    // Only the files goCORA names itself (NewEncryptedAttachmentPath: <2 hex>/<32 hex>.cora right
    // under the attachments folder), never anything else in that folder.
    private IEnumerable<string> EncryptedAttachmentFiles()
    {
        if (!Directory.Exists(_attachmentsRoot))
            yield break;
        foreach (var dir in Directory.EnumerateDirectories(_attachmentsRoot))
        {
            var prefix = Path.GetFileName(dir);
            if (prefix.Length != 2 || !prefix.All(Uri.IsHexDigit))
                continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*" + EncryptedAttachmentExtension))
            {
                var name = Path.GetFileNameWithoutExtension(file);
                if (name.Length == 32 && name.All(Uri.IsHexDigit) && name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    yield return file;
            }
        }
    }

    private void DeleteBodyFile(string bodyFile)
    {
        try
        {
            EncryptedBlobFile.Delete(BodyFilePath(bodyFile));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Left for the orphan sweep (step 3).
            System.Diagnostics.Debug.WriteLine($"[MailSync] could not delete a message file: {ex.Message}");
        }
    }

    /// <summary>
    /// Attachments up to this size are saved encrypted (claude/design-mail-body-files.md, step 5;
    /// Joe 2026-11-28: 50 MB). The whole attachment is in memory once while it's encrypted or read.
    /// Bigger ones stay plain files as before (an IMAP one isn't saved at all: it's streamed from
    /// the server each time it's opened).
    /// </summary>
    public const long MaxEncryptedAttachmentBytes = 50L * 1024 * 1024;

    public async Task<string> SaveAttachmentAsync(
        string accountKey, string folderFullName, string uidl, string partSpecifier, string fileName,
        Stream content, CancellationToken cancellationToken = default)
    {
        // Encrypted, under a random name that says nothing about the message (step 5).
        if (!content.CanSeek || content.Length - content.Position <= MaxEncryptedAttachmentBytes)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (buffer.Length <= MaxEncryptedAttachmentBytes)
            {
                var bytes = buffer.ToArray();
                try
                {
                    var encryptedPath = NewEncryptedAttachmentPath();
                    await Task.Run(() => EncryptedBlobFile.Write(encryptedPath, bytes), cancellationToken).ConfigureAwait(false);
                    return encryptedPath;
                }
                finally
                {
                    Cora.Wipe(bytes);
                }
            }
            // Not seekable and over the limit after all: saved plain from what was read.
            buffer.Position = 0;
            content = buffer;
            return await SavePlainAttachmentAsync(accountKey, folderFullName, uidl, partSpecifier, fileName, content, cancellationToken)
                .ConfigureAwait(false);
        }
        return await SavePlainAttachmentAsync(accountKey, folderFullName, uidl, partSpecifier, fileName, content, cancellationToken)
            .ConfigureAwait(false);
    }

    private string NewEncryptedAttachmentPath()
    {
        var name = Guid.NewGuid().ToString("N");
        return Path.Combine(_attachmentsRoot, name[..2], name + EncryptedAttachmentExtension);
    }

    private const string EncryptedAttachmentExtension = ".cora";

    private static bool IsEncryptedAttachment(string path) =>
        path.EndsWith(EncryptedAttachmentExtension, StringComparison.OrdinalIgnoreCase);

    private async Task<string> SavePlainAttachmentAsync(
        string accountKey, string folderFullName, string uidl, string partSpecifier, string fileName,
        Stream content, CancellationToken cancellationToken)
    {
        var safeAccount = MakeSafeSegment(accountKey);
        var safeFolder = MakeSafeSegment(folderFullName);
        var safeUidl = MakeSafeSegment(uidl);
        var safePart = MakeSafeSegment(partSpecifier);
        var safeFileName = string.IsNullOrWhiteSpace(fileName) ? "attachment" : MakeSafeSegment(fileName);

        var dir = Path.Combine(_attachmentsRoot, safeAccount, safeFolder, safeUidl);
        Directory.CreateDirectory(dir);

        // Attempt to create the target file. If the file is currently locked by an
        // external process (e.g. a PDF viewer holding the file open), creating a
        // file with the same name will fail. To avoid hard failures that surface as
        // "Could not load messages" to the user, fall back to a unique filename
        // (appending a GUID) when a create collision/lock occurs.
        var basePath = Path.Combine(dir, $"{safePart}_{safeFileName}");
        var path = basePath;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            try
            {
                await using (var file = File.Create(path))
                {
                    await content.CopyToAsync(file, cancellationToken);
                }

                // Success
                return path;
            }
            catch (IOException) when (attempt < 3)
            {
                // File is likely in use. Try a new unique filename and retry.
                path = Path.Combine(dir, $"{safePart}_{Guid.NewGuid().ToString("N")}_{safeFileName}");
            }
        }

        // If we reached here the last attempt will throw so do one final try to let
        // the caller observe the exception if it still fails.
        await using (var finalFile = File.Create(path))
        {
            await content.CopyToAsync(finalFile, cancellationToken);
        }

        return path;
    }

    public Stream OpenAttachment(string cachePath)
    {
        var path = ResolveCachePath(cachePath);
        if (!IsEncryptedAttachment(path))
            return File.OpenRead(path);
        // Decrypted into memory (at most MaxEncryptedAttachmentBytes); the caller copies it on.
        var bytes = EncryptedBlobFile.Read(path)
            ?? throw new FileNotFoundException("The saved attachment is missing or can't be read.", path);
        return new MemoryStream(bytes, writable: false);
    }

    /// <summary>
    /// Encrypts attachments saved before step 5 (plain files with readable names) into files like
    /// new ones, 50 messages at a time, waiting while the user touches the screen. Runs until one
    /// whole pass finds nothing left, then not again (new attachments are saved encrypted).
    /// Over-limit ones stay plain. Returns how many files were encrypted.
    /// </summary>
    public async Task<int> EncryptAttachmentFilesAsync(Func<Task>? waitForQuiet = null, CancellationToken cancellationToken = default)
    {
        if (ReadMeta(MetaAttachmentsEncrypted))
            return 0;
        const int batchSize = 50;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var encrypted = 0;
        var lastId = string.Empty;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var after = lastId;
            var (done, last, count) = await Task.Run(() =>
            {
                var batch = _bodies.Query()
                    .Where(Query.GT("_id", after))
                    .OrderBy(b => b.Id)
                    .Limit(batchSize)
                    .ToList();
                var n = 0;
                foreach (var doc in batch)
                {
                    var changed = false;
                    var oldFiles = new List<string>();
                    foreach (var attachment in doc.Attachments)
                    {
                        if (string.IsNullOrEmpty(attachment.CachePath) || IsEncryptedAttachment(attachment.CachePath))
                            continue;
                        var plain = ResolveCachePath(attachment.CachePath);
                        if (!File.Exists(plain) || new FileInfo(plain).Length > MaxEncryptedAttachmentBytes)
                            continue;
                        var bytes = File.ReadAllBytes(plain);
                        try
                        {
                            var encryptedPath = NewEncryptedAttachmentPath();
                            EncryptedBlobFile.Write(encryptedPath, bytes);   // the new file first
                            attachment.CachePath = encryptedPath;
                        }
                        finally
                        {
                            Cora.Wipe(bytes);
                        }
                        oldFiles.Add(plain);
                        changed = true;
                        n++;
                    }
                    if (!changed)
                        continue;
                    _bodies.Update(doc);                                   // then the row
                    foreach (var old in oldFiles)                          // then the plain copy goes
                    {
                        try { File.Delete(old); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                    }
                }
                return (n, batch.Count > 0 ? batch[^1].Id : after, batch.Count);
            }, cancellationToken).ConfigureAwait(false);

            encrypted += done;
            lastId = last;
            if (count < batchSize)
                break;
            if (waitForQuiet is not null)
                await waitForQuiet().ConfigureAwait(false);
        }

        WriteMeta(MetaAttachmentsEncrypted, true);
        System.Diagnostics.Debug.WriteLine($"[MailSync] encrypted {encrypted} saved attachments in {clock.ElapsedMilliseconds} ms");
        return encrypted;
    }

    private const string MetaAttachmentsEncrypted = "AttachmentsEncryptedV1";
    private const string MetaFilesReencryptPending = "FilesReencryptPending";

    /// <summary>
    /// After a restore, rewrites every message file (text and attachments) that is still under a
    /// retired key under this device's key (claude/design-mail-body-files.md, step 7): a file may
    /// not be opened for years, and only the 3 most recent retired keys are kept. Runs only when a
    /// restore marked it (the mail file opened with a retired key, or a merge brought attachments);
    /// returns the number of files checked (0 when nothing was pending). Reading a file under a
    /// retired key rewrites it (<see cref="EncryptedBlobFile.Read"/>); one already under the current
    /// key is only read. Interrupted, it starts over at the next start (files done are quick).
    /// </summary>
    public async Task<int> ReencryptMessageFilesAsync(Func<Task>? waitForQuiet = null, CancellationToken cancellationToken = default)
    {
        if (!ReadMeta(MetaFilesReencryptPending))
            return 0;
        const int batchSize = 50;
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var files = await Task.Run(() => new[] { _bodiesRoot, _attachmentsRoot }
            .Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateFiles(root, "*.cora", SearchOption.AllDirectories))
            .ToList(), cancellationToken).ConfigureAwait(false);
        for (var start = 0; start < files.Count; start += batchSize)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var batch = files.Skip(start).Take(batchSize).ToList();
            await Task.Run(() =>
            {
                foreach (var file in batch)
                {
                    try
                    {
                        Cora.Wipe(EncryptedBlobFile.Read(file));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Deleted meanwhile, or in use: an unreadable file is fetched again when opened.
                    }
                }
            }, cancellationToken).ConfigureAwait(false);
            if (waitForQuiet is not null && start + batchSize < files.Count)
                await waitForQuiet().ConfigureAwait(false);
        }

        WriteMeta(MetaFilesReencryptPending, false);
        System.Diagnostics.Debug.WriteLine($"[MailSync] checked {files.Count} message files for this device's key in {clock.ElapsedMilliseconds} ms");
        return files.Count;
    }

    /// <summary>
    /// The current location of a cached attachment. Paths are saved in full, but iOS gives the app
    /// a new container folder when it's reinstalled or updated (…/Application/&lt;new id&gt;/…; the
    /// data moves with it), so a saved path can point into a folder that no longer exists
    /// ("Could not find a part of the path", iOS Simulator 2026-11-08). The part after the
    /// attachments folder is still right, so it is looked up under the current one.
    /// </summary>
    internal string ResolveCachePath(string cachePath)
    {
        if (string.IsNullOrEmpty(cachePath) || File.Exists(cachePath))
            return cachePath;
        var normalized = cachePath.Replace('\\', '/');
        var marker = "/" + StoreFiles.AttachmentsDirectory + "/";
        var at = normalized.LastIndexOf(marker, StringComparison.Ordinal);
        if (at < 0)
            return cachePath;
        var relative = normalized[(at + marker.Length)..];
        if (relative.Length == 0 || relative.Split('/').Any(s => s == ".."))
            return cachePath;
        var candidate = Path.Combine(_attachmentsRoot, relative.Replace('/', Path.DirectorySeparatorChar));
        return File.Exists(candidate) ? candidate : cachePath;
    }

    /// <remarks>
    /// <paramref name="onlyAccountKeys"/>: when given, goCORA's local-only mail (e.g. Sent copies) is
    /// exported for those mail accounts only — a backup never carries another goCORA account's mail.
    /// </remarks>
    public Task<LocalMailExport> ExportLocalMailAsync(
        string destinationPath, IReadOnlyCollection<string> pop3AccountKeys, CancellationToken cancellationToken = default,
        IReadOnlyCollection<string>? onlyAccountKeys = null) =>
        Task.Run(() =>
        {
            var pop3 = new HashSet<string>(pop3AccountKeys, StringComparer.OrdinalIgnoreCase);
            var only = onlyAccountKeys is null ? null : new HashSet<string>(onlyAccountKeys, StringComparer.OrdinalIgnoreCase);
            var attachments = new List<string>();
            var messages = 0;
            using var export = EncryptedLiteDbFile.Open(destinationPath);
            var summaries = export.Database.GetCollection<MailSummaryDoc>(SummariesCollection);
            var bodies = export.Database.GetCollection<MessageBodyDoc>(BodiesCollection);

            foreach (var summary in _summaries.FindAll().Where(s => (s.IsLocalOnly && (only is null || only.Contains(s.AccountKey))) || pop3.Contains(s.AccountKey)))
            {
                cancellationToken.ThrowIfCancellationRequested();
                summaries.Upsert(summary);
                messages++;
                if (_bodies.FindById(summary.Id) is not { } body)
                    continue;
                // The archive is self-contained: text kept in its own file goes into the row.
                if (body.BodyFile is { } bodyFile)
                {
                    if (TryReadBodyFile(bodyFile, out var textZ, out var htmlZ))
                    {
                        body.TextBodyZ = textZ;
                        body.HtmlBodyZ = htmlZ;
                    }
                    body.BodyFile = null;
                    body.BodyBytes = 0;
                }
                body.Attachments = body.Attachments.Select(a => ForExport(a, attachments)).ToList();
                bodies.Upsert(body);
            }

            var deleted = export.Database.GetCollection<DeletedUidlDoc>(DeletedCollection);
            var folders = export.Database.GetCollection<CustomFolderDoc>(CustomFoldersCollection);
            foreach (var account in pop3)
            {
                deleted.Upsert(_deletedUidls.Find(d => d.AccountKey == account));
                folders.Upsert(_customFolders.Find(f => f.AccountKey == account));
            }
            export.Flush();
            return new LocalMailExport(messages, attachments);
        }, cancellationToken);

    // Saved paths differ between devices, so a backup holds them relative to the attachments folder.
    private StoredMailAttachment ForExport(StoredMailAttachment attachment, List<string> attachments)
    {
        var relative = string.Empty;
        var current = ResolveCachePath(attachment.CachePath);
        if (!string.IsNullOrEmpty(current) && File.Exists(current))
        {
            relative = Path.GetRelativePath(_attachmentsRoot, current).Replace('\\', '/');
            if (relative.StartsWith("..", StringComparison.Ordinal))
                relative = string.Empty;
            else
                attachments.Add(relative);
        }
        return new StoredMailAttachment
        {
            PartSpecifier = attachment.PartSpecifier,
            FileName = attachment.FileName,
            ContentType = attachment.ContentType,
            Size = attachment.Size,
            CachePath = relative,
            ContentId = attachment.ContentId,
        };
    }

    public Task<int> MergeLocalMailAsync(string pendingPath, string pendingAttachmentsDirectory, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            if (!File.Exists(pendingPath))
                return 0;

            var added = 0;
            var restoredAttachments = false;
            using (var pending = EncryptedLiteDbFile.Open(pendingPath))
            {
                var bodies = pending.Database.GetCollection<MessageBodyDoc>(BodiesCollection);
                var known = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
                var usedUids = new Dictionary<(string Account, string Folder), HashSet<uint>>();

                foreach (var summary in pending.Database.GetCollection<MailSummaryDoc>(SummariesCollection).FindAll())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!known.TryGetValue(summary.AccountKey, out var seen))
                        known[summary.AccountKey] = seen = KnownMessages(summary.AccountKey);

                    // Matched anywhere in the account: mail moved to a folder since the backup stays one message.
                    if (seen.Contains(UidlMark(summary.Uidl))
                        || (!string.IsNullOrEmpty(summary.MessageId) && seen.Contains(summary.MessageId)))
                        continue;

                    var accountKey = summary.AccountKey;
                    var folderName = summary.FolderName;
                    if (!usedUids.TryGetValue((accountKey, folderName), out var uids))
                        usedUids[(accountKey, folderName)] = uids = SummariesIn(accountKey, folderName).Select(s => s.Uid).ToHashSet();
                    if (!uids.Add(summary.Uid))
                    {
                        summary.Uid = NextUid(accountKey, folderName);
                        uids.Add(summary.Uid);
                    }

                    UpsertSummary(summary);
                    seen.Add(UidlMark(summary.Uidl));
                    if (!string.IsNullOrEmpty(summary.MessageId))
                        seen.Add(summary.MessageId);
                    if (bodies.FindById(summary.Id) is { } body)
                    {
                        foreach (var attachment in body.Attachments)
                        {
                            attachment.CachePath = RestoreAttachment(attachment.CachePath, pendingAttachmentsDirectory);
                            restoredAttachments |= attachment.CachePath.Length > 0;
                        }
                        // The archive holds the text in the row; here it goes into its own file (step 6).
                        body.BodyFile = null;
                        var textZ = body.TextBodyZ ?? PackText(body.TextBody);
                        var htmlZ = body.HtmlBodyZ ?? PackText(body.HtmlBody);
                        if (textZ is not null || htmlZ is not null)
                            WriteBodyFile(body, textZ, htmlZ);
                        _bodies.Upsert(body);
                    }
                    added++;
                }

                foreach (var deleted in pending.Database.GetCollection<DeletedUidlDoc>(DeletedCollection).FindAll())
                {
                    if (_deletedUidls.FindById(deleted.Id) is null)
                        _deletedUidls.Insert(deleted);
                }
                foreach (var custom in pending.Database.GetCollection<CustomFolderDoc>(CustomFoldersCollection).FindAll())
                {
                    if (_customFolders.FindById(custom.Id) is null)
                        _customFolders.Insert(custom);
                }
            }

            // Encrypted attachments came along as they were, under the backup's key (step 7).
            if (restoredAttachments)
                WriteMeta(MetaFilesReencryptPending, true);

            // The pending file goes only after this: an interrupted merge runs again at the next
            // start, and what it already added is skipped.
            _file.Flush();
            File.Delete(pendingPath);
            if (Directory.Exists(pendingAttachmentsDirectory))
                Directory.Delete(pendingAttachmentsDirectory, recursive: true);
            return added;
        }, cancellationToken);

    private static string UidlMark(string uidl) => "uidl:" + uidl;

    private HashSet<string> KnownMessages(string accountKey)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var summary in _summaries.Find(s => s.AccountKey == accountKey))
        {
            seen.Add(UidlMark(summary.Uidl));
            if (!string.IsNullOrEmpty(summary.MessageId))
                seen.Add(summary.MessageId);
        }
        return seen;
    }

    // Copied, not moved: the pending folder must survive until the merge has been saved.
    private string RestoreAttachment(string relative, string pendingDirectory)
    {
        if (string.IsNullOrEmpty(relative))
            return string.Empty;
        var source = InsideFolder(pendingDirectory, relative);
        var destination = InsideFolder(_attachmentsRoot, relative);
        if (source is null || destination is null || !File.Exists(source))
            return string.Empty;
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        File.Copy(source, destination, overwrite: true);
        return destination;
    }

    // The path inside the folder, or null when a name would leave it ("../").
    private static string? InsideFolder(string folder, string relative)
    {
        var root = Path.GetFullPath(folder);
        var path = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        return path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.Ordinal) ? path : null;
    }

    public Task UpsertFoldersAsync(
        string accountKey, IEnumerable<MailFolderInfo> folders, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var id = accountKey;
            _folders.Upsert(new FolderInfoDoc
            {
                Id = id,
                AccountKey = accountKey,
                Folders = folders.Select(f => new FolderInfoEntry
                {
                    FullName = f.FullName,
                    Name = f.Name,
                    Total = f.Total,
                    Unread = f.Unread,
                    IsJunk = f.IsJunk,
                }).ToList(),
            });
        }, cancellationToken);

    public Task<List<MailFolderInfo>> GetCachedFoldersAsync(
        string accountKey, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var doc = _folders.FindById(accountKey);
            if (doc is null)
                return new List<MailFolderInfo>();

            return doc.Folders.Select(f => new MailFolderInfo
            {
                FullName = f.FullName,
                Name = f.Name,
                Total = f.Total,
                Unread = f.Unread,
                IsJunk = f.IsJunk,
            }).ToList();
        }, cancellationToken);

    // Message-Ids come back from servers and MimeKit with or without angle brackets; the key
    // ignores them (and surrounding spaces) so the same message always matches itself.
    internal static string NormalizeMessageId(string? messageId) =>
        (messageId ?? string.Empty).Trim().Trim('<', '>').Trim();

    public Task MarkRescuedAsync(
        string accountKey, IEnumerable<string> messageIds, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            foreach (var messageId in messageIds.Select(NormalizeMessageId).Where(id => id.Length > 0).Distinct())
            {
                _rescued.Upsert(new RescuedMessageDoc
                {
                    Id = accountKey + "|" + messageId,
                    AccountKey = accountKey,
                    MessageId = messageId,
                    RescuedUtc = DateTime.UtcNow,
                });
            }
        }, cancellationToken);

    public Task<HashSet<string>> GetRescuedAsync(
        string accountKey, IEnumerable<string> messageIds, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var found = new HashSet<string>(StringComparer.Ordinal);
            foreach (var messageId in messageIds.Select(NormalizeMessageId).Where(id => id.Length > 0).Distinct())
            {
                if (_rescued.FindById(accountKey + "|" + messageId) is not null)
                    found.Add(messageId);
            }

            return found;
        }, cancellationToken);

    public Task DeleteAccountDataAsync(string emailAddress, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            // Same normalization as MailKitEmailService.AccountKey.
            var accountKey = emailAddress.Trim().ToLowerInvariant();
            if (accountKey.Length == 0)
                return;

            var accountBodies = _bodies.Find(b => b.AccountKey == accountKey).ToList();
            var bodyFiles = accountBodies.Where(b => b.BodyFile != null).Select(b => b.BodyFile!).ToList();
            // Encrypted attachments sit in the shared <2 hex> folders, not the account's own folder.
            var attachmentFiles = accountBodies
                .SelectMany(b => b.Attachments)
                .Select(a => a.CachePath)
                .Where(p => !string.IsNullOrEmpty(p) && IsEncryptedAttachment(p))
                .Select(ResolveCachePath)
                .ToList();
            _summaries.DeleteMany(s => s.AccountKey == accountKey);
            _bodies.DeleteMany(b => b.AccountKey == accountKey);
            foreach (var bodyFile in bodyFiles)
                DeleteBodyFile(bodyFile);
            foreach (var path in attachmentFiles)
            {
                try
                {
                    EncryptedBlobFile.Delete(path);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Left for the orphan sweep.
                }
            }
            _deletedUidls.DeleteMany(d => d.AccountKey == accountKey);
            _folders.DeleteMany(f => f.AccountKey == accountKey);
            _customFolders.DeleteMany(f => f.AccountKey == accountKey);
            _rescued.DeleteMany(r => r.AccountKey == accountKey);

            // Forget per-process bookkeeping so a later re-add of the same address starts clean.
            var prefix = accountKey + "|";
            foreach (var key in _uidCounters.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _uidCounters.TryRemove(key, out _);
            foreach (var key in _repairedFolders.Keys.Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _repairedFolders.TryRemove(key, out _);

            // Attachment bytes live outside the database, one folder per account.
            try
            {
                var dir = Path.Combine(_attachmentsRoot, MakeSafeSegment(accountKey));
                if (Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch
            {
                // Best-effort, like DeleteAsync: the rows are gone; a stray cache file is not worth failing over.
            }
        }, cancellationToken);

    private static string MakeSafeSegment(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = value.Select(c => invalid.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars);
        return string.IsNullOrWhiteSpace(result) ? "_" : result;
    }

    public Task AddCustomFolderAsync(
        string accountKey, string folderFullName, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var id = string.Join("|", accountKey, folderFullName);
            _customFolders.Upsert(new CustomFolderDoc
            {
                Id = id,
                AccountKey = accountKey,
                FolderFullName = folderFullName,
            });
        }, cancellationToken);

    public Task RemoveCustomFolderAsync(
        string accountKey, string folderFullName, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var id = string.Join("|", accountKey, folderFullName);
            _customFolders.Delete(id);
        }, cancellationToken);

    public Task RenameCustomFolderAsync(
        string accountKey, string oldFolderFullName, string newFolderFullName, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
        {
            var oldId = string.Join("|", accountKey, oldFolderFullName);
            var newId = string.Join("|", accountKey, newFolderFullName);
            var customFolder = _customFolders.FindById(oldId);
            if (customFolder is not null)
            {
                _customFolders.Delete(oldId);
                customFolder.Id = newId;
                customFolder.FolderFullName = newFolderFullName;
                _customFolders.Upsert(customFolder);
            }

            foreach (var summary in SummariesIn(accountKey, oldFolderFullName).ToList())
            {
                _summaries.Delete(summary.Id);
                summary.Id = MakeKey(accountKey, newFolderFullName, summary.Uidl);
                summary.FolderName = newFolderFullName;
                UpsertSummary(summary);
            }

            foreach (var body in BodiesIn(accountKey, oldFolderFullName).ToList())
            {
                _bodies.Delete(body.Id);
                body.Id = MakeKey(accountKey, newFolderFullName, body.Uidl);
                body.FolderName = newFolderFullName;
                _bodies.Upsert(body);
            }

            foreach (var tombstone in DeletedIn(accountKey, oldFolderFullName).ToList())
            {
                _deletedUidls.Delete(tombstone.Id);
                tombstone.Id = MakeKey(accountKey, newFolderFullName, tombstone.Uidl);
                tombstone.FolderName = newFolderFullName;
                _deletedUidls.Upsert(tombstone);
            }

            // Forget per-process uid-counter/repair bookkeeping keyed on the old folder name
            // so it is reseeded fresh under the new name.
            var oldCounterPrefix = string.Join("|", accountKey, oldFolderFullName) + "|";
            foreach (var key in _uidCounters.Keys.Where(k => k.StartsWith(oldCounterPrefix, StringComparison.OrdinalIgnoreCase)).ToList())
                _uidCounters.TryRemove(key, out _);
            _repairedFolders.TryRemove(MakeKey(accountKey, oldFolderFullName, "__dupe-check__"), out _);
        }, cancellationToken);

    public Task<List<string>> GetCustomFoldersAsync(
        string accountKey, CancellationToken cancellationToken = default) =>
        Task.Run(() =>
            _customFolders.Find(f => f.AccountKey == accountKey)
                .Select(f => f.FolderFullName)
                .ToList(),
        cancellationToken);

    private sealed class CustomFolderDoc
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string AccountKey { get; set; } = string.Empty;
        public string FolderFullName { get; set; } = string.Empty;
    }

    private sealed class MailSummaryDoc
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string AccountKey { get; set; } = string.Empty;
        public string FolderName { get; set; } = string.Empty;
        public string Uidl { get; set; } = string.Empty;
        public uint Uid { get; set; }
        public string From { get; set; } = string.Empty;

        // The To header (2026-11-27). Absent from older documents: read as empty.
        public string To { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public DateTimeOffset Date { get; set; }
        public bool IsRead { get; set; }
        public bool HasAttachments { get; set; }
        public bool IsLocalOnly { get; set; }
        public bool IsImportant { get; set; }

        // RFC 5322 threading headers. Absent from documents written before threading capture
        // was added; LiteDB deserializes those as empty strings rather than failing.
        public string MessageId { get; set; } = string.Empty;
        public string InReplyTo { get; set; } = string.Empty;
        public string References { get; set; } = string.Empty;

        // "account|folder|<long.MaxValue - UTC ticks>" (2026-11-28), indexed: a folder's newest
        // messages come first in the index's normal (ascending) order, so a page is read from the
        // index without reading the whole folder. (A descending read of a prefix search returned
        // nothing.) Absent from older documents: written the first time their folder is read
        // (GetCachedPageAsync).
        public string? NewestFirstKey { get; set; }
    }

    private sealed class DeletedUidlDoc
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string AccountKey { get; set; } = string.Empty;
        public string FolderName { get; set; } = string.Empty;
        public string Uidl { get; set; } = string.Empty;
    }

    private sealed class MessageBodyDoc
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string AccountKey { get; set; } = string.Empty;
        public string FolderName { get; set; } = string.Empty;
        public string Uidl { get; set; } = string.Empty;
        public string To { get; set; } = string.Empty;
        // Only in rows written before bodies were compressed; see CompressExistingBodies.
        public string? TextBody { get; set; }
        public string? HtmlBody { get; set; }
        // Brotli-compressed UTF-8 (PackText/UnpackText).
        public byte[]? TextBodyZ { get; set; }
        public byte[]? HtmlBodyZ { get; set; }
        public List<StoredMailAttachment> Attachments { get; set; } = [];

        // The text in its own encrypted file (2026-11-28, claude/design-mail-body-files.md): the
        // file's random name under the bodies folder, and its size; the text fields above are then
        // empty. Null: the text is in this row (older rows, and mail only on this device).
        public string? BodyFile { get; set; }
        public long BodyBytes { get; set; }

        // Inline pictures saved or looked up (claude/plan-embedded-images.md); false in older rows.
        public bool InlinePartsChecked { get; set; }
    }

    private sealed class FolderInfoEntry
    {
        public string FullName { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public int Total { get; set; }
        public int Unread { get; set; }
        public bool IsJunk { get; set; }
    }

    private sealed class RescuedMessageDoc
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string AccountKey { get; set; } = string.Empty;
        public string MessageId { get; set; } = string.Empty;
        public DateTime RescuedUtc { get; set; }
    }

    private sealed class FolderInfoDoc
    {
        [BsonId]
        public string Id { get; set; } = string.Empty;
        public string AccountKey { get; set; } = string.Empty;
        public List<FolderInfoEntry> Folders { get; set; } = [];
    }
}
