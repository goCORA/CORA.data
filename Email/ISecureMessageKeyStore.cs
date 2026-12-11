using CORA.Core.Native;

namespace CORA.Data.Email;

/// <summary>
/// One secure (CORA-encrypted) email sent from this device: who it went to, and its message key
/// protected with the sender's ck1 (the key package). Nothing here is readable without both
/// halves of CORA's split key: the store file is under this device's master key, and the key
/// package needs the account's ck1.
/// </summary>
public sealed class SecureMessageKeyRecord
{
    /// <summary>Random id, also written into the sent email (the "Key-Id:" line) to find this record again.</summary>
    public string KeyId { get; set; } = string.Empty;

    /// <summary>The sending account's address (lower case).</summary>
    public string SenderAddress { get; set; } = string.Empty;

    /// <summary>Every To and Bcc address the message was sent to (lower case, no display names).</summary>
    public List<string> Recipients { get; set; } = new();

    /// <summary>
    /// The sent email's subject, saved at Send Secure so the Keys shared history shows the real subject
    /// (requests no longer carry one). Empty for received keys and for emails sent before 2026-10-13.
    /// </summary>
    public string Subject { get; set; } = string.Empty;

    /// <summary>The message key protected with ck1 (see <c>Cora.EncryptSecureMessage</c>).</summary>
    public byte[] KeyPackage { get; set; } = [];

    public DateTime CreatedUtc { get; set; }

    /// <summary>
    /// True for a key received from the sender's goCORA (key request), false for a secure email sent
    /// from this device. Only sent keys are ever shared with requesters.
    /// </summary>
    public bool Received { get; set; }

    /// <summary>
    /// Who the key was made for (readiness B8, C.1.2 rule 7) [Both]: one entry per recipient address
    /// whose identity was pinned when the key was made, or recorded at its first valid request. An
    /// address without an entry is a first contact. Empty for keys made before R1 (each recipient is
    /// then a first contact; a different identity on that address is still stopped by its pin).
    /// Never changed once an identity is in it.
    /// </summary>
    public List<RecipientSnapshot> Snapshot { get; set; } = new();

    /// <summary>The snapshot entry for <paramref name="address"/>, as rule 7 takes it.</summary>
    public ConversationSnapshot SnapshotFor(SignedAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        return Snapshot.FirstOrDefault(s => s.Address == address.Text) is { IsIdentity: true } entry
            ? new ConversationSnapshot.Identity(entry.Group.ToArray(), entry.IdentityHash.ToArray())
            : new ConversationSnapshot.FirstContact();
    }
}

/// <summary>One recipient's entry in a conversation's authorization snapshot (B8): the address in
/// signed form, and the account group and identity hash pinned for it.</summary>
public sealed class RecipientSnapshot
{
    /// <summary>The recipient address in signed form (<see cref="CoraRust.AddressSignedForm"/>).</summary>
    public string Address { get; set; } = string.Empty;

    public byte[] Group { get; set; } = [];

    /// <summary>The identity hash (64 bytes).</summary>
    public byte[] IdentityHash { get; set; } = [];

    /// <summary>False for a malformed entry, which counts as a first contact.</summary>
    [LiteDB.BsonIgnore]
    [System.Text.Json.Serialization.JsonIgnore]
    public bool IsIdentity => Group.Length > 0 && IdentityHash.Length == 64;
}

/// <summary>
/// A key request this device made (recipient side): the one-time private half waits here, protected
/// by the device's master key, until the answer is opened. One per message (Key-Id).
/// </summary>
public sealed class KeyRequestRecord
{
    public string KeyId { get; set; } = string.Empty;
    public string RequestId { get; set; } = string.Empty;
    public string SenderId { get; set; } = string.Empty;
    /// <summary>The sender's address (From of the email), lower case.</summary>
    public string SenderAddress { get; set; } = string.Empty;
    /// <summary>The one-time private key, encrypted with this device's master key.</summary>
    public byte[] ProtectedPrivate { get; set; } = [];
    /// <summary>"pending", "collected" (Lite R1: the answer is kept here, its checks not done yet), "answered" (sealed key collected and checked, not opened yet), "declined", "unavailable" or "expired";
    /// Lite R1 also: "otherIdentity" (the key was made for this account's previous identity, B8),
    /// "identityMismatch" (the sender's identity changed: confirm it, then ask again), "blocked" (the
    /// sender's identity changed and waits for the user) and "refused" (the answer failed its checks).</summary>
    public string Status { get; set; } = "pending";
    /// <summary>The collected answer (93 bytes), kept until it has been opened and stored.</summary>
    public byte[]? SealedKey { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }

    /// <summary>
    /// The signed key request (C.1.2) this device sent, kept to check the answer against it (C.1.3).
    /// Null for a request made before R1 (v1 signature only).
    /// </summary>
    public byte[]? SignedRequest { get; set; }

    /// <summary>The mailbox of this account the email came to, as shown (Lite R1; null before R1).</summary>
    public string? Mailbox { get; set; }

    /// <summary>The signed form (B12) of the email's From address (Lite R1; null before R1, when it
    /// is taken from <see cref="SenderAddress"/>).</summary>
    public string? SenderSignedForm { get; set; }

    /// <summary>Lite R1: the rest of the collected answer (the service deletes it once collected), kept
    /// until its checks (C.1.3) are done: the signed answer, the sender's identity chain, or its group and
    /// Ed25519 key. Also the sender's published key from an "identityMismatch" decline.</summary>
    public byte[]? AnswerSigned { get; set; }
    public byte[]? AnswerIdentityChain { get; set; }
    public string? AnswerSenderGroup { get; set; }
    public byte[]? AnswerSenderKey { get; set; }
}

/// <summary>"Keys shared" history (sender side): one entry per answered or declined request.</summary>
public sealed class KeyShareRecord
{
    public string RequestId { get; set; } = string.Empty;
    public string KeyId { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    /// <summary>The requester's verified addresses, as the key service passed them on.</summary>
    public List<string> RequesterAddresses { get; set; } = new();
    /// <summary>True: the key was shared; false: the request was declined (no requester address was a recipient,
    /// or <see cref="DeclinedByYou"/>).</summary>
    public bool Shared { get; set; }
    /// <summary>
    /// True when the user declined it ("Don't answer" after "Security key changed"), rather than goCORA
    /// (not a recipient). Older entries read as false.
    /// </summary>
    public bool DeclinedByYou { get; set; }
    public DateTime AtUtc { get; set; }

    /// <summary>The request ID inside a signed key request (32 hex characters; Lite R1), so a repeated
    /// signed request is never answered twice (appendix C.1.2 rule 9). Null for other requests.</summary>
    public string? SignedRequestId { get; set; }

    /// <summary>Lite R1: why a request was declined, when it wasn't the plain "not a recipient":
    /// "otherIdentity" (the key was made for another identity on that address, B8), "identityMismatch"
    /// (the requester's pin of this account was out of date), "keyChanged" (the requester's security key
    /// changed and the user hasn't confirmed it). Null otherwise and for older entries.</summary>
    public string? Reason { get; set; }

    /// <summary>Lite R1: the requester's identity, for "otherIdentity" (the grantee of "Share earlier
    /// emails"): its account group, identity hash (64 bytes) and the address in signed form.</summary>
    public string? RequesterGroup { get; set; }
    public byte[]? RequesterIdentityHash { get; set; }
    public string? RequesterAddress { get; set; }

    /// <summary>Lite R1: the user shared earlier emails with that requester (history share signed).</summary>
    public bool HistoryShared { get; set; }
}

/// <summary>
/// Local, encrypted record of the message keys of secure emails sent from this device (see
/// <see cref="SecureMessageKeyRecord"/>). Global across mail accounts, like the blacklist.
/// </summary>
public interface ISecureMessageKeyStore
{
    /// <summary>Adds (or replaces) a record.</summary>
    Task AddAsync(SecureMessageKeyRecord record, CancellationToken cancellationToken = default);

    /// <summary>The record with this key id, or null.</summary>
    Task<SecureMessageKeyRecord?> GetAsync(string keyId, CancellationToken cancellationToken = default);

    /// <summary>Every record whose recipients include <paramref name="emailAddress"/>, newest first.</summary>
    Task<IReadOnlyList<SecureMessageKeyRecord>> FindByRecipientAsync(string emailAddress, CancellationToken cancellationToken = default);

    /// <summary>Every record, newest first (used to re-protect stored keys after a PIN reset).</summary>
    Task<IReadOnlyList<SecureMessageKeyRecord>> GetAllAsync(CancellationToken cancellationToken = default);

    /// <summary>Replaces the key package of one record (after re-protecting it under a new ck1). False if there is no such record.</summary>
    Task<bool> UpdateKeyPackageAsync(string keyId, byte[] keyPackage, CancellationToken cancellationToken = default);

    /// <summary>Removes the record with this key id, if present.</summary>
    Task RemoveAsync(string keyId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Records the identity a recipient address had at its first valid request (rule 7 "record now",
    /// B8). Only fills a first-contact entry: an identity already recorded is never replaced. False
    /// when there is no such record or the address already has an identity.
    /// </summary>
    Task<bool> RecordSnapshotAsync(string keyId, SignedAddress address, byte[] group, byte[] identityHash, CancellationToken cancellationToken = default);

    // ---- Key requests (recipient) and the keys-shared history (sender) ----

    /// <summary>Adds or replaces the request for <see cref="KeyRequestRecord.KeyId"/>.</summary>
    Task SaveRequestAsync(KeyRequestRecord request, CancellationToken cancellationToken = default);

    /// <summary>The request for this message key, or null.</summary>
    Task<KeyRequestRecord?> GetRequestAsync(string keyId, CancellationToken cancellationToken = default);

    /// <summary>Every request, newest first.</summary>
    Task<IReadOnlyList<KeyRequestRecord>> GetRequestsAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes the request for this message key (its one-time private half goes with it).</summary>
    Task RemoveRequestAsync(string keyId, CancellationToken cancellationToken = default);

    /// <summary>Adds an entry to the keys-shared history.</summary>
    Task AddShareAsync(KeyShareRecord share, CancellationToken cancellationToken = default);

    /// <summary>Marks every entry of <paramref name="requestIds"/> as "earlier emails shared" (Lite R1).</summary>
    Task MarkHistorySharedAsync(IEnumerable<string> requestIds, CancellationToken cancellationToken = default);

    /// <summary>The keys-shared history, newest first.</summary>
    Task<IReadOnlyList<KeyShareRecord>> GetSharesAsync(CancellationToken cancellationToken = default);

    /// <summary>Removes keys-shared entries older than <paramref name="cutoffUtc"/>; returns how many.</summary>
    Task<int> RemoveSharesOlderThanAsync(DateTime cutoffUtc, CancellationToken cancellationToken = default);

    /// <summary>Removes the whole keys-shared history.</summary>
    Task ClearSharesAsync(CancellationToken cancellationToken = default);

    // ---- Known correspondents (claude/design-secure-email-conversations.md) ----

    /// <summary>Remembers that email was sent from this device to these addresses (any email, secure or not).</summary>
    Task AddCorrespondentsAsync(IEnumerable<string> addresses, CancellationToken cancellationToken = default);

    /// <summary>
    /// True when <paramref name="address"/> is a known correspondent: email was sent to it from
    /// this device, or a key was received from it. Being in Contacts alone doesn't count (Joe 2026-11-02).
    /// </summary>
    Task<bool> IsKnownCorrespondentAsync(string address, CancellationToken cancellationToken = default);
}
