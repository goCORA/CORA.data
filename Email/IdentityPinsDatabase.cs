using CORA.Core.Native;
using CORA.Core.Security;
using LiteDB;

namespace CORA.Data.Email;

/// <summary>
/// This device's cache of the shared pins (appendix C.16, B.11 <c>identity_pins</c>) [Both]: the
/// layout 02 plaintext per goCORA account as last read or written, plus contacts' identity records
/// and chains, which can always be fetched again and are checked against the pinned identity hash
/// before use. The sealed Firestore copy stays the shared source; this cache lets a device merge its
/// own changes back in and keeps a document the service replaced from resetting trust.
/// </summary>
/// <remarks>
/// Belongs to this installation: never in a backup (not in <see cref="StoreFiles.Databases"/>), so a
/// restore can't roll pins back (readiness B9); <see cref="IDataStores.WipeAllAsync"/> deletes it.
/// </remarks>
public interface IIdentityPinsStore
{
    /// <summary>The cached pins plaintext of <paramref name="ownerUid"/>'s account, or null.</summary>
    Task<byte[]?> GetPinsAsync(string ownerUid, CancellationToken cancellationToken = default);

    /// <summary>Replaces the cached pins plaintext (checked by Rust first: ArgumentException for anything that isn't layout 02).</summary>
    Task SavePinsAsync(string ownerUid, byte[] plaintext, CancellationToken cancellationToken = default);

    /// <summary>Removes the cached pins of <paramref name="ownerUid"/>'s account (the account removed from this device).</summary>
    Task RemovePinsAsync(string ownerUid, CancellationToken cancellationToken = default);

    /// <summary>A cached identity record v2 by its identity hash, or null.</summary>
    Task<byte[]?> GetRecordAsync(byte[] identityHash, CancellationToken cancellationToken = default);

    /// <summary>Caches an identity record v2. ArgumentException when it isn't one or doesn't hash to <paramref name="identityHash"/>.</summary>
    Task SaveRecordAsync(byte[] identityHash, byte[] record, CancellationToken cancellationToken = default);

    /// <summary>The identity chain last fetched for a contact, or null. Checked by Rust whenever it is used.</summary>
    Task<byte[]?> GetChainAsync(SignedAddress address, CancellationToken cancellationToken = default);

    /// <summary>Caches the identity chain fetched for a contact (replacing the previous one).</summary>
    Task SaveChainAsync(SignedAddress address, byte[] chain, CancellationToken cancellationToken = default);
}

/// <summary>LiteDB-backed <see cref="IIdentityPinsStore"/>, encrypted at rest like every other store.</summary>
public sealed class IdentityPinsDatabase : IIdentityPinsStore, IFlushableStore, IDisposable
{
    private sealed class PinsDoc
    {
        [BsonId]
        public string OwnerUid { get; set; } = string.Empty;
        public byte[] Plaintext { get; set; } = [];
        public DateTime SavedUtc { get; set; }
    }

    private sealed class RecordDoc
    {
        [BsonId]
        public string IdentityHash { get; set; } = string.Empty;   // lowercase hex
        public byte[] Record { get; set; } = [];
        public DateTime SavedUtc { get; set; }
    }

    private sealed class ChainDoc
    {
        [BsonId]
        public string Address { get; set; } = string.Empty;        // signed form
        public byte[] Chain { get; set; } = [];
        public DateTime SavedUtc { get; set; }
    }

    private readonly EncryptedLiteDbFile _file;
    private readonly ILiteCollection<PinsDoc> _pins;
    private readonly ILiteCollection<RecordDoc> _records;
    private readonly ILiteCollection<ChainDoc> _chains;

    public IdentityPinsDatabase(string path)
    {
        _file = EncryptedLiteDbFile.Open(path);
        _pins = _file.Database.GetCollection<PinsDoc>("Pins");
        _records = _file.Database.GetCollection<RecordDoc>("Records");
        _chains = _file.Database.GetCollection<ChainDoc>("Chains");
    }

    public void Dispose() => _file.Dispose();

    void IFlushableStore.Flush() => _file.Flush();
    void IFlushableStore.SuppressFlush() => _file.SuppressFlush();

    public Task<byte[]?> GetPinsAsync(string ownerUid, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUid);
        return Task.Run(() => _pins.FindById(ownerUid)?.Plaintext.ToArray(), cancellationToken);
    }

    public Task SavePinsAsync(string ownerUid, byte[] plaintext, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUid);
        ArgumentNullException.ThrowIfNull(plaintext);
        CoraRust.PinsList(plaintext);   // Rust reads it strictly: only layout 02 is cached
        return Task.Run(() => _pins.Upsert(new PinsDoc { OwnerUid = ownerUid, Plaintext = plaintext.ToArray(), SavedUtc = DateTime.UtcNow }), cancellationToken);
    }

    public Task RemovePinsAsync(string ownerUid, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerUid);
        return Task.Run(() => _pins.Delete(ownerUid), cancellationToken);
    }

    public Task<byte[]?> GetRecordAsync(byte[] identityHash, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identityHash);
        var id = Convert.ToHexStringLower(identityHash);
        return Task.Run(() => _records.FindById(id)?.Record.ToArray(), cancellationToken);
    }

    public Task SaveRecordAsync(byte[] identityHash, byte[] record, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(identityHash);
        ArgumentNullException.ThrowIfNull(record);
        if (!CoraRust.IdentityHashOfRecord(record).AsSpan().SequenceEqual(identityHash))
            throw new ArgumentException("The record doesn't hash to this identity hash.", nameof(record));
        var id = Convert.ToHexStringLower(identityHash);
        return Task.Run(() => _records.Upsert(new RecordDoc { IdentityHash = id, Record = record.ToArray(), SavedUtc = DateTime.UtcNow }), cancellationToken);
    }

    public Task<byte[]?> GetChainAsync(SignedAddress address, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        return Task.Run(() => _chains.FindById(address.Text)?.Chain.ToArray(), cancellationToken);
    }

    public Task SaveChainAsync(SignedAddress address, byte[] chain, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(address);
        ArgumentNullException.ThrowIfNull(chain);
        return Task.Run(() => _chains.Upsert(new ChainDoc { Address = address.Text, Chain = chain.ToArray(), SavedUtc = DateTime.UtcNow }), cancellationToken);
    }
}
