using CORA.Core.Native;
using CORA.Core.Security;
using LiteDB;

namespace CORA.Data.Email;

/// <summary>
/// LiteDB-backed <see cref="ISecureMessageKeyStore"/>, following the same pattern as
/// <see cref="BlacklistDatabase"/>. The backing file is encrypted at rest with the master key via
/// <see cref="EncryptedLiteDbFile"/>, like every other store.
/// </summary>
public class SecureMessageKeyDatabase : ISecureMessageKeyStore, IFlushableStore, IDisposable
{
    private sealed class SecureMessageKeyDoc
    {
        [BsonId]
        public string KeyId { get; set; } = string.Empty;
        public string SenderAddress { get; set; } = string.Empty;
        public List<string> Recipients { get; set; } = new();
        public string Subject { get; set; } = string.Empty;
        public byte[] KeyPackage { get; set; } = [];
        public DateTime CreatedUtc { get; set; }
        public bool Received { get; set; }
        public List<RecipientSnapshot> Snapshot { get; set; } = new();
    }

    private sealed class KeyRequestDoc
    {
        [BsonId]
        public string KeyId { get; set; } = string.Empty;
        public string RequestId { get; set; } = string.Empty;
        public string SenderId { get; set; } = string.Empty;
        public string SenderAddress { get; set; } = string.Empty;
        public byte[] ProtectedPrivate { get; set; } = [];
        public string Status { get; set; } = "pending";
        public byte[]? SealedKey { get; set; }
        public DateTime CreatedUtc { get; set; }
        public DateTime ExpiresUtc { get; set; }
        public byte[]? SignedRequest { get; set; }
        public string? Mailbox { get; set; }
        public string? SenderSignedForm { get; set; }
        public byte[]? AnswerSigned { get; set; }
        public byte[]? AnswerIdentityChain { get; set; }
        public string? AnswerSenderGroup { get; set; }
        public byte[]? AnswerSenderKey { get; set; }
    }

    private sealed class KeyShareDoc
    {
        [BsonId]
        public ObjectId Id { get; set; } = ObjectId.NewObjectId();
        public string RequestId { get; set; } = string.Empty;
        public string KeyId { get; set; } = string.Empty;
        public string Subject { get; set; } = string.Empty;
        public List<string> RequesterAddresses { get; set; } = new();
        public bool Shared { get; set; }
        public bool DeclinedByYou { get; set; }
        public DateTime AtUtc { get; set; }
        public string? SignedRequestId { get; set; }
        public string? Reason { get; set; }
        public string? RequesterGroup { get; set; }
        public byte[]? RequesterIdentityHash { get; set; }
        public string? RequesterAddress { get; set; }
        public bool HistoryShared { get; set; }
    }

    private sealed class CorrespondentDoc
    {
        [BsonId]
        public string Address { get; set; } = string.Empty;
        public DateTime LastSentUtc { get; set; }
    }

    private readonly EncryptedLiteDbFile _file;

    /// <summary>The open database, for moving items between owners (OwnerMove).</summary>
    internal LiteDB.LiteDatabase Raw => _file.Database;
    private readonly ILiteCollection<SecureMessageKeyDoc> _keys;
    private readonly ILiteCollection<KeyRequestDoc> _requests;
    private readonly ILiteCollection<KeyShareDoc> _shares;
    private readonly ILiteCollection<CorrespondentDoc> _correspondents;

    public SecureMessageKeyDatabase(string path)
    {
        _file = EncryptedLiteDbFile.Open(path);
        _keys = _file.Database.GetCollection<SecureMessageKeyDoc>("SecureMessageKeys");
        _requests = _file.Database.GetCollection<KeyRequestDoc>("KeyRequests");
        _shares = _file.Database.GetCollection<KeyShareDoc>("KeysShared");
        _correspondents = _file.Database.GetCollection<CorrespondentDoc>("Correspondents");
    }

    public void Dispose() => _file.Dispose();

    void IFlushableStore.Flush() => _file.Flush();
    void IFlushableStore.SuppressFlush() => _file.SuppressFlush();

    private static SecureMessageKeyRecord ToRecord(SecureMessageKeyDoc d) => new()
    {
        KeyId = d.KeyId,
        SenderAddress = d.SenderAddress,
        Recipients = d.Recipients.ToList(),
        Subject = d.Subject ?? string.Empty,
        KeyPackage = d.KeyPackage.ToArray(),
        CreatedUtc = d.CreatedUtc,
        Received = d.Received,
        Snapshot = (d.Snapshot ?? []).Select(CopyOf).ToList(),
    };

    private static RecipientSnapshot CopyOf(RecipientSnapshot s) => new()
    {
        Address = s.Address ?? string.Empty,
        Group = (s.Group ?? []).ToArray(),
        IdentityHash = (s.IdentityHash ?? []).ToArray(),
    };

    // Snapshot entries as stored: addresses in signed form, one entry per address (the first one
    // with an identity wins), malformed entries dropped (they would only count as first contact).
    private static List<RecipientSnapshot> CleanSnapshot(IEnumerable<RecipientSnapshot>? entries)
    {
        var list = new List<RecipientSnapshot>();
        foreach (var e in entries ?? [])
        {
            if (e is null || !e.IsIdentity)
                continue;
            string address;
            try
            {
                address = CoraRust.AddressSignedForm(e.Address ?? string.Empty).Text;
            }
            catch (ArgumentException)
            {
                continue;
            }
            if (list.Any(x => x.Address == address))
                continue;
            list.Add(new RecipientSnapshot { Address = address, Group = e.Group.ToArray(), IdentityHash = e.IdentityHash.ToArray() });
        }
        return list;
    }

    private static KeyRequestRecord ToRequest(KeyRequestDoc d) => new()
    {
        KeyId = d.KeyId,
        RequestId = d.RequestId,
        SenderId = d.SenderId,
        SenderAddress = d.SenderAddress,
        ProtectedPrivate = d.ProtectedPrivate.ToArray(),
        Status = d.Status,
        SealedKey = d.SealedKey?.ToArray(),
        CreatedUtc = d.CreatedUtc,
        ExpiresUtc = d.ExpiresUtc,
        SignedRequest = d.SignedRequest?.ToArray(),
        Mailbox = d.Mailbox,
        SenderSignedForm = d.SenderSignedForm,
        AnswerSigned = d.AnswerSigned?.ToArray(),
        AnswerIdentityChain = d.AnswerIdentityChain?.ToArray(),
        AnswerSenderGroup = d.AnswerSenderGroup,
        AnswerSenderKey = d.AnswerSenderKey?.ToArray(),
    };

    public Task AddAsync(SecureMessageKeyRecord record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(record);
        ArgumentException.ThrowIfNullOrWhiteSpace(record.KeyId);
        if (record.KeyPackage.Length == 0)
            throw new ArgumentException("A key package is required.", nameof(record));

        return Task.Run(() =>
        {
            // B8: an identity in the snapshot is never replaced, also not by an older copy of the record
            // (from the cloud): entries already here win; the record adds addresses not here yet.
            var snapshot = CleanSnapshot(record.Snapshot);
            if (_keys.FindById(record.KeyId)?.Snapshot is { Count: > 0 } existing)
            {
                var kept = existing.Where(s => s.IsIdentity).ToList();
                snapshot = kept.Concat(snapshot.Where(s => kept.All(k => k.Address != s.Address))).ToList();
            }
            _keys.Upsert(new SecureMessageKeyDoc
            {
                KeyId = record.KeyId,
                SenderAddress = SecureMessageFormat.NormalizeAddress(record.SenderAddress),
                Recipients = record.Recipients.Select(SecureMessageFormat.NormalizeAddress)
                    .Where(a => a.Length > 0).Distinct().ToList(),
                Subject = record.Subject ?? string.Empty,
                KeyPackage = record.KeyPackage.ToArray(),
                CreatedUtc = record.CreatedUtc == default ? DateTime.UtcNow : record.CreatedUtc,
                Received = record.Received,
                Snapshot = snapshot,
            });
        }, cancellationToken);
    }

    public Task<SecureMessageKeyRecord?> GetAsync(string keyId, CancellationToken cancellationToken = default) =>
        Task.Run<SecureMessageKeyRecord?>(() => _keys.FindById(keyId) is { } d ? ToRecord(d) : null, cancellationToken);

    public Task<IReadOnlyList<SecureMessageKeyRecord>> FindByRecipientAsync(string emailAddress, CancellationToken cancellationToken = default)
    {
        var address = SecureMessageFormat.NormalizeAddress(emailAddress);
        return Task.Run(IReadOnlyList<SecureMessageKeyRecord> () => _keys.FindAll()
            .Where(d => d.Recipients.Contains(address))
            .OrderByDescending(d => d.CreatedUtc)
            .Select(ToRecord)
            .ToList(), cancellationToken);
    }

    public Task<IReadOnlyList<SecureMessageKeyRecord>> GetAllAsync(CancellationToken cancellationToken = default) =>
        Task.Run(IReadOnlyList<SecureMessageKeyRecord> () => _keys.FindAll()
            .OrderByDescending(d => d.CreatedUtc)
            .Select(ToRecord)
            .ToList(), cancellationToken);

    public Task<bool> UpdateKeyPackageAsync(string keyId, byte[] keyPackage, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        ArgumentNullException.ThrowIfNull(keyPackage);
        if (keyPackage.Length == 0)
            throw new ArgumentException("A key package is required.", nameof(keyPackage));

        return Task.Run(() =>
        {
            if (_keys.FindById(keyId) is not { } doc)
                return false;
            doc.KeyPackage = keyPackage.ToArray();
            return _keys.Update(doc);
        }, cancellationToken);
    }

    public Task RemoveAsync(string keyId, CancellationToken cancellationToken = default) =>
        Task.Run(() => _keys.Delete(keyId), cancellationToken);

    public Task<bool> RecordSnapshotAsync(string keyId, SignedAddress address, byte[] group, byte[] identityHash, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(group);
        ArgumentNullException.ThrowIfNull(identityHash);
        var entry = new RecipientSnapshot { Address = address.Text, Group = group.ToArray(), IdentityHash = identityHash.ToArray() };
        if (!entry.IsIdentity)
            throw new ArgumentException("A snapshot entry needs an account group and a 64-byte identity hash.", nameof(identityHash));
        return Task.Run(() =>
        {
            if (_keys.FindById(keyId) is not { } doc)
                return false;
            doc.Snapshot ??= [];
            if (doc.Snapshot.Any(s => s.Address == address.Text && s.IsIdentity))
                return false;   // never replaced
            doc.Snapshot.RemoveAll(s => s.Address == address.Text);
            doc.Snapshot.Add(entry);
            return _keys.Update(doc);
        }, cancellationToken);
    }

    public Task SaveRequestAsync(KeyRequestRecord request, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.KeyId);
        return Task.Run(() =>
        {
            _requests.Upsert(new KeyRequestDoc
            {
                KeyId = request.KeyId,
                RequestId = request.RequestId,
                SenderId = request.SenderId,
                SenderAddress = SecureMessageFormat.NormalizeAddress(request.SenderAddress),
                ProtectedPrivate = request.ProtectedPrivate.ToArray(),
                Status = request.Status,
                SealedKey = request.SealedKey?.ToArray(),
                CreatedUtc = request.CreatedUtc == default ? DateTime.UtcNow : request.CreatedUtc,
                ExpiresUtc = request.ExpiresUtc,
                SignedRequest = request.SignedRequest?.ToArray(),
                Mailbox = request.Mailbox,
                SenderSignedForm = request.SenderSignedForm,
                AnswerSigned = request.AnswerSigned?.ToArray(),
                AnswerIdentityChain = request.AnswerIdentityChain?.ToArray(),
                AnswerSenderGroup = request.AnswerSenderGroup,
                AnswerSenderKey = request.AnswerSenderKey?.ToArray(),
            });
        }, cancellationToken);
    }

    public Task<KeyRequestRecord?> GetRequestAsync(string keyId, CancellationToken cancellationToken = default) =>
        Task.Run<KeyRequestRecord?>(() => _requests.FindById(keyId) is { } d ? ToRequest(d) : null, cancellationToken);

    public Task<IReadOnlyList<KeyRequestRecord>> GetRequestsAsync(CancellationToken cancellationToken = default) =>
        Task.Run(IReadOnlyList<KeyRequestRecord> () => _requests.FindAll()
            .OrderByDescending(d => d.CreatedUtc)
            .Select(ToRequest)
            .ToList(), cancellationToken);

    public Task RemoveRequestAsync(string keyId, CancellationToken cancellationToken = default) =>
        Task.Run(() => _requests.Delete(keyId), cancellationToken);

    public Task AddShareAsync(KeyShareRecord share, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(share);
        return Task.Run(() =>
        {
            _shares.Insert(new KeyShareDoc
            {
                RequestId = share.RequestId,
                KeyId = share.KeyId,
                Subject = share.Subject,
                RequesterAddresses = share.RequesterAddresses.ToList(),
                Shared = share.Shared,
                DeclinedByYou = share.DeclinedByYou,
                AtUtc = share.AtUtc == default ? DateTime.UtcNow : share.AtUtc,
                SignedRequestId = share.SignedRequestId,
                Reason = share.Reason,
                RequesterGroup = share.RequesterGroup,
                RequesterIdentityHash = share.RequesterIdentityHash?.ToArray(),
                RequesterAddress = share.RequesterAddress,
                HistoryShared = share.HistoryShared,
            });
        }, cancellationToken);
    }

    public Task MarkHistorySharedAsync(IEnumerable<string> requestIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requestIds);
        var ids = requestIds.ToHashSet(StringComparer.Ordinal);
        return Task.Run(() =>
        {
            foreach (var doc in _shares.FindAll().Where(d => ids.Contains(d.RequestId) && !d.HistoryShared).ToList())
            {
                doc.HistoryShared = true;
                _shares.Update(doc);
            }
        }, cancellationToken);
    }

    public Task<IReadOnlyList<KeyShareRecord>> GetSharesAsync(CancellationToken cancellationToken = default) =>
        Task.Run(IReadOnlyList<KeyShareRecord> () => _shares.FindAll()
            .OrderByDescending(d => d.AtUtc)
            .Select(d => new KeyShareRecord
            {
                RequestId = d.RequestId,
                KeyId = d.KeyId,
                Subject = d.Subject,
                RequesterAddresses = d.RequesterAddresses.ToList(),
                Shared = d.Shared,
                DeclinedByYou = d.DeclinedByYou,
                AtUtc = d.AtUtc,
                SignedRequestId = d.SignedRequestId,
                Reason = d.Reason,
                RequesterGroup = d.RequesterGroup,
                RequesterIdentityHash = d.RequesterIdentityHash?.ToArray(),
                RequesterAddress = d.RequesterAddress,
                HistoryShared = d.HistoryShared,
            })
            .ToList(), cancellationToken);

    public Task<int> RemoveSharesOlderThanAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default) =>
        Task.Run(() => _shares.DeleteMany(d => d.AtUtc < cutoffUtc), cancellationToken);

    public Task ClearSharesAsync(CancellationToken cancellationToken = default) =>
        Task.Run(() => _shares.DeleteAll(), cancellationToken);

    public Task AddCorrespondentsAsync(IEnumerable<string> addresses, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(addresses);
        var list = addresses.Select(SecureMessageFormat.NormalizeAddress).Where(a => a.Length > 0).Distinct().ToList();
        return Task.Run(() =>
        {
            var now = DateTime.UtcNow;
            foreach (var address in list)
                _correspondents.Upsert(new CorrespondentDoc { Address = address, LastSentUtc = now });
        }, cancellationToken);
    }

    // ---- Restoring a backup (Lite R2 stage 6, readiness B9) -------------------------------------

    /// <summary>What a merge of a restored key file added.</summary>
    public readonly record struct RestoreMergeResult(int Keys, int SnapshotEntries, int Requests, int Shares, int Correspondents);

    /// <summary>
    /// Adds what a restored backup's key file holds without replacing anything here: keys this file
    /// lacks are added; a key both hold keeps this file's record (its key package may already be
    /// under a newer key code), plus the backup's snapshot entries for addresses this record has none
    /// for (a recorded identity never goes back to "first contact", B8); key requests, keys-shared
    /// entries and correspondents are added if missing, never removed ("history shared" is kept if
    /// either side has it). Flushes when something changed.
    /// </summary>
    internal RestoreMergeResult MergeFrom(SecureMessageKeyDatabase restored)
    {
        ArgumentNullException.ThrowIfNull(restored);
        int keys = 0, entries = 0, requests = 0, shares = 0, correspondents = 0;

        foreach (var theirs in restored._keys.FindAll())
        {
            if (string.IsNullOrWhiteSpace(theirs.KeyId))
                continue;
            var cleaned = CleanSnapshot(theirs.Snapshot);
            if (_keys.FindById(theirs.KeyId) is not { } mine)
            {
                theirs.Snapshot = cleaned;
                _keys.Insert(theirs);
                keys++;
                continue;
            }
            mine.Snapshot ??= [];
            var added = 0;
            foreach (var entry in cleaned)
            {
                if (mine.Snapshot.Any(s => s.Address == entry.Address && s.IsIdentity))
                    continue;   // this device's recorded identity wins
                mine.Snapshot.RemoveAll(s => s.Address == entry.Address);
                mine.Snapshot.Add(entry);
                added++;
            }
            if (added > 0)
            {
                _keys.Update(mine);
                entries += added;
            }
        }

        foreach (var theirs in restored._requests.FindAll())
        {
            if (string.IsNullOrWhiteSpace(theirs.KeyId) || _requests.FindById(theirs.KeyId) is not null)
                continue;
            _requests.Insert(theirs);
            requests++;
        }

        var mineShares = _shares.FindAll().ToList();
        foreach (var theirs in restored._shares.FindAll())
        {
            var same = mineShares.FirstOrDefault(m => m.RequestId == theirs.RequestId && m.KeyId == theirs.KeyId && m.AtUtc == theirs.AtUtc);
            if (same is null)
            {
                theirs.Id = ObjectId.NewObjectId();
                _shares.Insert(theirs);
                mineShares.Add(theirs);
                shares++;
            }
            else if (theirs.HistoryShared && !same.HistoryShared)
            {
                same.HistoryShared = true;
                _shares.Update(same);
            }
        }

        foreach (var theirs in restored._correspondents.FindAll())
        {
            if (string.IsNullOrEmpty(theirs.Address))
                continue;
            if (_correspondents.FindById(theirs.Address) is not { } mine)
            {
                _correspondents.Insert(theirs);
                correspondents++;
            }
            else if (theirs.LastSentUtc > mine.LastSentUtc)
            {
                mine.LastSentUtc = theirs.LastSentUtc;
                _correspondents.Update(mine);
            }
        }

        _file.Flush();
        return new RestoreMergeResult(keys, entries, requests, shares, correspondents);
    }

    /// <summary>
    /// At start-up: merges a restored backup's key file set aside in this store's folder
    /// (<see cref="StoreFiles.RestoredSecureMessageKeys"/>) into <paramref name="live"/>, then deletes
    /// it. Never throws: on a failure the live file is untouched and the restored file is tried again
    /// at the next start, up to <see cref="MaxRestoreMergeAttempts"/> times, then dropped.
    /// </summary>
    internal static void MergePendingRestore(SecureMessageKeyDatabase live, string restoredPath)
    {
        if (!File.Exists(restoredPath))
            return;
        var attemptsPath = restoredPath + ".attempts";
        try
        {
            int attempts = 0;
            try
            {
                if (File.Exists(attemptsPath))
                    int.TryParse(File.ReadAllText(attemptsPath), out attempts);
            }
            catch (IOException)
            {
            }
            if (attempts >= MaxRestoreMergeAttempts)
            {
                System.Diagnostics.Trace.WriteLine("SecureMessageKeys: a restored key file kept failing to merge; dropped.");
                DeleteRestoreFiles(restoredPath);
                return;
            }
            File.WriteAllText(attemptsPath, (attempts + 1).ToString(System.Globalization.CultureInfo.InvariantCulture));

            RestoreMergeResult result;
            using (var restored = new SecureMessageKeyDatabase(restoredPath))
            {
                ((IFlushableStore)restored).SuppressFlush();   // never written back: it is deleted below
                result = live.MergeFrom(restored);
            }
            DeleteRestoreFiles(restoredPath);
            System.Diagnostics.Trace.WriteLine(
                $"SecureMessageKeys: restored backup merged (keys {result.Keys}, recorded identities {result.SnapshotEntries}, requests {result.Requests}, shares {result.Shares}, correspondents {result.Correspondents}).");
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.WriteLine($"SecureMessageKeys: merging a restored key file failed ({ex.GetType().Name}); tried again at the next start.");
        }
    }

    /// <summary>How many starts may try to merge a restored key file before it is dropped.</summary>
    internal const int MaxRestoreMergeAttempts = 3;

    private static void DeleteRestoreFiles(string restoredPath)
    {
        var dir = Path.GetDirectoryName(restoredPath);
        var name = Path.GetFileName(restoredPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return;
        foreach (var file in Directory.EnumerateFiles(dir, name + "*").ToList())
        {
            try
            {
                File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                System.Diagnostics.Trace.WriteLine($"SecureMessageKeys: couldn't delete {Path.GetFileName(file)}: {ex.GetType().Name}");
            }
        }
    }

    public Task<bool> IsKnownCorrespondentAsync(string address, CancellationToken cancellationToken = default)
    {
        var a = SecureMessageFormat.NormalizeAddress(address);
        if (a.Length == 0)
            return Task.FromResult(false);
        return Task.Run(() =>
            _correspondents.FindById(a) is not null
            || _keys.FindAll().Any(d => d.Received ? d.SenderAddress == a : d.Recipients.Contains(a)), cancellationToken);
    }
}
