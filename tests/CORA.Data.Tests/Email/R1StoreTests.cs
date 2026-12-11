using CORA.Core.Native;
using CORA.Core.Security;
using CORA.Data.Email;

namespace CORA.Data.Tests.Email;

/// <summary>
/// Lite readiness R1, stage 2 [Both]: the authorization snapshot per conversation (B8), the signed
/// request kept with a key request, and this device's pins cache (identity_pins).
/// </summary>
public class R1StoreTests : IDisposable
{
   private readonly string _dir = Path.Combine(Path.GetTempPath(), "cora-r1-tests-" + Guid.NewGuid().ToString("N"));
   private readonly InMemorySecureKeyStorage _keys = new();
   private IDataStores? _stores;

   public void Dispose()
   {
      _stores?.Dispose();
      try { Directory.Delete(_dir, recursive: true); } catch (IOException) { }
   }

   private sealed class TempAppData(string dir) : IAppDataLocation
   {
      public string AppDataDirectory { get; } = dir;
   }

   private sealed class InMemorySecureKeyStorage : ISecureKeyStorage
   {
      private readonly Dictionary<string, string> _values = [];
      public Task<string?> GetAsync(string key) => Task.FromResult(_values.TryGetValue(key, out var value) ? value : null);
      public Task SetAsync(string key, string value) { _values[key] = value; return Task.CompletedTask; }
      public Task RemoveAsync(string key) { _values.Remove(key); return Task.CompletedTask; }
   }

   private sealed class InMemoryPreferences : IPreferenceStore
   {
      private readonly Dictionary<string, string> _values = [];
      public string? Get(string key) => _values.TryGetValue(key, out var value) ? value : null;
      public void Set(string key, string value) => _values[key] = value;
      public void Remove(string key) => _values.Remove(key);
   }

   private async Task<IDataStores> OpenAsync()
   {
      Directory.CreateDirectory(_dir);
      _stores = await SecureDataStores.CreateAsync(new TempAppData(_dir), _keys, new InMemoryPreferences());
      return _stores;
   }

   private static byte[] Group(char c) => System.Text.Encoding.UTF8.GetBytes(new string(c, 28));
   private static byte[] Ih(byte b) => Enumerable.Repeat(b, 64).ToArray();

   private static SecureMessageKeyRecord Record(string keyId, params RecipientSnapshot[] snapshot) => new()
   {
      KeyId = keyId,
      SenderAddress = "me@example.com",
      Recipients = ["bob@example.com", "carol@example.com"],
      KeyPackage = [1, 2, 3],
      Snapshot = snapshot.ToList(),
   };

   [Fact]
   public async Task SnapshotIsStoredInSignedFormAndCleaned()
   {
      var stores = await OpenAsync();
      await stores.SecureMessageKeys.AddAsync(Record("k1",
         new RecipientSnapshot { Address = "  Bob@Example.COM", Group = Group('B'), IdentityHash = Ih(0xb0) },
         new RecipientSnapshot { Address = "bob@example.com", Group = Group('X'), IdentityHash = Ih(0xee) },   // same address: first one wins
         new RecipientSnapshot { Address = "carol@example.com", Group = Group('C'), IdentityHash = [1, 2] }));  // malformed: dropped

      var record = (await stores.SecureMessageKeys.GetAsync("k1"))!;
      var only = Assert.Single(record.Snapshot);
      Assert.Equal("bob@example.com", only.Address);

      var bob = Assert.IsType<ConversationSnapshot.Identity>(record.SnapshotFor(CoraRust.AddressSignedForm("bob@example.com")));
      Assert.Equal(Group('B'), bob.Group);
      Assert.Equal(Ih(0xb0), bob.IdentityHash);
      Assert.IsType<ConversationSnapshot.FirstContact>(record.SnapshotFor(CoraRust.AddressSignedForm("carol@example.com")));
   }

   [Fact]
   public async Task KeysFromBeforeR1HaveFirstContactForEveryone()
   {
      var stores = await OpenAsync();
      await stores.SecureMessageKeys.AddAsync(Record("old"));
      var record = (await stores.SecureMessageKeys.GetAsync("old"))!;
      Assert.Empty(record.Snapshot);
      Assert.IsType<ConversationSnapshot.FirstContact>(record.SnapshotFor(CoraRust.AddressSignedForm("bob@example.com")));
   }

   [Fact]
   public async Task RecordSnapshotFillsAFirstContactOnceAndNeverReplaces()
   {
      var stores = await OpenAsync();
      var bob = CoraRust.AddressSignedForm("bob@example.com");
      await stores.SecureMessageKeys.AddAsync(Record("k2"));

      Assert.True(await stores.SecureMessageKeys.RecordSnapshotAsync("k2", bob, Group('B'), Ih(0xb0)));
      Assert.False(await stores.SecureMessageKeys.RecordSnapshotAsync("k2", bob, Group('C'), Ih(0xc0)));
      Assert.False(await stores.SecureMessageKeys.RecordSnapshotAsync("missing", bob, Group('B'), Ih(0xb0)));
      await Assert.ThrowsAsync<ArgumentException>(() => stores.SecureMessageKeys.RecordSnapshotAsync("k2", bob, Group('B'), [1]));

      var entry = Assert.IsType<ConversationSnapshot.Identity>((await stores.SecureMessageKeys.GetAsync("k2"))!.SnapshotFor(bob));
      Assert.Equal(Ih(0xb0), entry.IdentityHash);
   }

   [Fact]
   public async Task SignedRequestIsKeptWithTheKeyRequest()
   {
      var stores = await OpenAsync();
      await stores.SecureMessageKeys.SaveRequestAsync(new KeyRequestRecord
      {
         KeyId = "k3", RequestId = "r3", SenderAddress = "a@example.com", SignedRequest = [9, 8, 7],
         Mailbox = "Me@Example.com", SenderSignedForm = "a@example.com", Status = "collected", SealedKey = [5],
         AnswerSigned = [1, 2], AnswerIdentityChain = [3], AnswerSenderGroup = "group-a", AnswerSenderKey = [4],
      });
      await stores.SecureMessageKeys.SaveRequestAsync(new KeyRequestRecord { KeyId = "k4", RequestId = "r4", SenderAddress = "a@example.com" });
      var kept = (await stores.SecureMessageKeys.GetRequestAsync("k3"))!;
      Assert.Equal(new byte[] { 9, 8, 7 }, kept.SignedRequest);
      Assert.Equal("Me@Example.com", kept.Mailbox);
      Assert.Equal("a@example.com", kept.SenderSignedForm);
      Assert.Equal("collected", kept.Status);
      Assert.Equal(new byte[] { 1, 2 }, kept.AnswerSigned);
      Assert.Equal(new byte[] { 3 }, kept.AnswerIdentityChain);
      Assert.Equal("group-a", kept.AnswerSenderGroup);
      Assert.Equal(new byte[] { 4 }, kept.AnswerSenderKey);
      var old = (await stores.SecureMessageKeys.GetRequestAsync("k4"))!;
      Assert.Null(old.SignedRequest);
      Assert.Null(old.AnswerSigned);
      Assert.Null(old.Mailbox);
   }

   [Fact]
   public async Task AnOlderCopyOfAKeyNeverReplacesARecordedIdentity()
   {
      // B8: a record from the cloud written before a first contact's identity was recorded here.
      var stores = await OpenAsync();
      var bob = CoraRust.AddressSignedForm("bob@example.com");
      var carol = CoraRust.AddressSignedForm("carol@example.com");
      await stores.SecureMessageKeys.AddAsync(Record("k5"));
      Assert.True(await stores.SecureMessageKeys.RecordSnapshotAsync("k5", bob, Group('B'), Ih(0xb0)));

      var older = Record("k5");
      older.Snapshot = [new RecipientSnapshot { Address = bob.Text, Group = Group('X'), IdentityHash = Ih(0xee) },
         new RecipientSnapshot { Address = carol.Text, Group = Group('C'), IdentityHash = Ih(0xc0) }];
      await stores.SecureMessageKeys.AddAsync(older);

      var record = (await stores.SecureMessageKeys.GetAsync("k5"))!;
      Assert.Equal(Ih(0xb0), Assert.IsType<ConversationSnapshot.Identity>(record.SnapshotFor(bob)).IdentityHash);
      Assert.Equal(Ih(0xc0), Assert.IsType<ConversationSnapshot.Identity>(record.SnapshotFor(carol)).IdentityHash);
   }

   [Fact]
   public async Task KeySharesKeepTheSignedRequestIdAndTheUsersDecline()
   {
      var stores = await OpenAsync();
      await stores.SecureMessageKeys.AddShareAsync(new KeyShareRecord
      {
         RequestId = "q1", KeyId = "k6", RequesterAddresses = ["bob@example.com"], Shared = false, DeclinedByYou = true,
         AtUtc = DateTime.UtcNow, SignedRequestId = "00112233445566778899aabbccddeeff",
      });
      var share = Assert.Single(await stores.SecureMessageKeys.GetSharesAsync());
      Assert.True(share.DeclinedByYou);
      Assert.Equal("00112233445566778899aabbccddeeff", share.SignedRequestId);
      Assert.Null(share.Reason);
      Assert.False(share.HistoryShared);
   }

   [Fact]
   public async Task AnOtherIdentityDeclineKeepsTheRequesterUntilEarlierEmailsAreShared()
   {
      var stores = await OpenAsync();
      await stores.SecureMessageKeys.AddShareAsync(new KeyShareRecord
      {
         RequestId = "q2", KeyId = "k7", RequesterAddresses = ["bob@example.com"], Shared = false, AtUtc = DateTime.UtcNow,
         Reason = "otherIdentity", RequesterGroup = "group-c", RequesterIdentityHash = Ih(0xc0), RequesterAddress = "bob@example.com",
      });
      await stores.SecureMessageKeys.AddShareAsync(new KeyShareRecord { RequestId = "q3", KeyId = "k8", Shared = true, AtUtc = DateTime.UtcNow });

      var declined = (await stores.SecureMessageKeys.GetSharesAsync()).Single(s => s.RequestId == "q2");
      Assert.Equal("otherIdentity", declined.Reason);
      Assert.Equal("group-c", declined.RequesterGroup);
      Assert.Equal(Ih(0xc0), declined.RequesterIdentityHash);
      Assert.Equal("bob@example.com", declined.RequesterAddress);
      Assert.False(declined.HistoryShared);

      await stores.SecureMessageKeys.MarkHistorySharedAsync(["q2", "missing"]);
      var shares = await stores.SecureMessageKeys.GetSharesAsync();
      Assert.True(shares.Single(s => s.RequestId == "q2").HistoryShared);
      Assert.False(shares.Single(s => s.RequestId == "q3").HistoryShared);
   }

   [Fact]
   public async Task PinsCacheKeepsLayout02PerAccountAndSurvivesARestart()
   {
      var stores = await OpenAsync();
      var empty = CoraRust.PinsEmpty();
      var (pins, _) = CoraRust.PinsObserve(empty, CoraRust.AddressSignedForm("bob@example.com"),
         new PresentedIdentity.V1(Group('B'), EdB), null, 1_800_000_000);
      await stores.IdentityPins.SavePinsAsync("uid1", pins);
      await stores.IdentityPins.SavePinsAsync("uid2", empty);
      Assert.Throws<ArgumentException>(() => { _ = stores.IdentityPins.SavePinsAsync("uid1", "{}"u8.ToArray()); });

      var bob = CoraRust.AddressSignedForm("bob@example.com");
      await stores.IdentityPins.SaveChainAsync(bob, [1, 2, 3]);
      await Assert.ThrowsAsync<ArgumentException>(() => stores.IdentityPins.SaveRecordAsync(Ih(1), [0, 1, 2]));

      stores.Dispose();
      _stores = null;
      stores = await OpenAsync();
      Assert.Equal(pins, await stores.IdentityPins.GetPinsAsync("uid1"));
      Assert.Equal(empty, await stores.IdentityPins.GetPinsAsync("uid2"));
      Assert.Null(await stores.IdentityPins.GetPinsAsync("uid3"));
      Assert.Equal(new byte[] { 1, 2, 3 }, await stores.IdentityPins.GetChainAsync(bob));
      Assert.Null(await stores.IdentityPins.GetRecordAsync(Ih(1)));
   }

   // An Ed25519 public key (vector B of claude/kat-identity-v2-vectors.md).
   private static readonly byte[] EdB = Convert.FromHexString("2543b92ff1095511476adc8369db6ddc933665a11978dda1404ee1066ca9559d");

   [Fact]
   public async Task PinsCacheIsNeverBackedUpAndIsWiped()
   {
      Assert.DoesNotContain(StoreFiles.IdentityPins, StoreFiles.Databases);
      Assert.DoesNotContain(StoreFiles.IdentityPins, OwnerStoreSet.FileNames);

      var stores = await OpenAsync();
      await stores.IdentityPins.SavePinsAsync("uid1", CoraRust.PinsEmpty());
      stores.Shutdown();
      Assert.True(File.Exists(Path.Combine(_dir, StoreFiles.IdentityPins)));
      var failed = await stores.WipeAllAsync();
      _stores = null;
      Assert.Empty(failed);
      Assert.False(File.Exists(Path.Combine(_dir, StoreFiles.IdentityPins)));
   }

   [Fact]
   public async Task RemovingAnAccountRemovesItsCachedPins()
   {
      var stores = await OpenAsync();
      await stores.IdentityPins.SavePinsAsync("uid1", CoraRust.PinsEmpty());
      await stores.IdentityPins.SavePinsAsync("uid2", CoraRust.PinsEmpty());
      await stores.RemoveOwnerAsync("uid1", keepWithoutOwner: false);
      Assert.Null(await stores.IdentityPins.GetPinsAsync("uid1"));
      Assert.NotNull(await stores.IdentityPins.GetPinsAsync("uid2"));
   }
}
