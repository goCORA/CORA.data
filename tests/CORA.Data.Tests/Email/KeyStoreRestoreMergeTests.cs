using System.IO.Compression;
using CORA.Core.Native;
using CORA.Core.Security;
using CORA.Data.Backup;
using CORA.Data.Email;

namespace CORA.Data.Tests.Email;

/// <summary>
/// Lite R2 stage 6 [Both] (readiness B9): restoring a backup never rolls back the secure-email key
/// file. The backup's file is set aside and merged at the next start: keys are added, nothing on this
/// device is replaced, and a recorded identity (B8) never goes back to "first contact".
/// claude/plan-lite-r2-stage6.md.
/// </summary>
public class KeyStoreRestoreMergeTests : IDisposable
{
   private readonly string _dir = Path.Combine(Path.GetTempPath(), "cora-b9-tests-" + Guid.NewGuid().ToString("N"));
   private readonly InMemorySecureKeyStorage _keys = new();
   private readonly InMemoryPreferences _prefs = new();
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
      _stores?.Dispose();
      Directory.CreateDirectory(_dir);
      _stores = await SecureDataStores.CreateAsync(new TempAppData(_dir), _keys, _prefs);
      return _stores;
   }

   private void Close()
   {
      _stores?.Dispose();
      _stores = null;
   }

   private string RestoredPath => Path.Combine(_dir, StoreFiles.RestoredSecureMessageKeys);

   private static byte[] Group(char c) => System.Text.Encoding.UTF8.GetBytes(new string(c, 28));
   private static byte[] Ih(byte b) => Enumerable.Repeat(b, 64).ToArray();
   private static RecipientSnapshot Who(string address, char group, byte ih) => new() { Address = address, Group = Group(group), IdentityHash = Ih(ih) };

   private static SecureMessageKeyRecord Record(string keyId, byte package, params RecipientSnapshot[] snapshot) => new()
   {
      KeyId = keyId,
      SenderAddress = "me@example.com",
      Recipients = ["bob@example.com", "carol@example.com"],
      KeyPackage = [package, package, package],
      Snapshot = snapshot.ToList(),
   };

   private static KeyRequestRecord Request(string keyId) => new()
   {
      KeyId = keyId,
      RequestId = "req-" + keyId,
      SenderId = "sender",
      SenderAddress = "alice@example.com",
      ProtectedPrivate = [9],
      CreatedUtc = DateTime.UtcNow,
      ExpiresUtc = DateTime.UtcNow.AddDays(7),
   };

   /// <summary>Writes a "backup" key file where a restore would have set it aside, under this device's key.</summary>
   private async Task WriteRestoredFileAsync(Func<SecureMessageKeyDatabase, Task> fill)
   {
      using var restored = new SecureMessageKeyDatabase(RestoredPath);
      await fill(restored);
   }

   [Fact]
   public async Task MergeAddsKeys_KeepsThisDevicesRecords_AndNeverUndoesARecordedIdentity()
   {
      var stores = await OpenAsync();
      // This device, after the backup was made.
      await stores.SecureMessageKeys.AddAsync(Record("k1", 1, Who("bob@example.com", 'B', 0xb0)));
      await stores.SecureMessageKeys.AddAsync(Record("k2", 1));                                   // bob: still first contact here
      await stores.SecureMessageKeys.SaveRequestAsync(Request("r1"));
      await stores.SecureMessageKeys.AddCorrespondentsAsync(["dave@example.com"]);
      Close();

      // The backup: other identities, an older package, a key and a request this device no longer has.
      await WriteRestoredFileAsync(async b =>
      {
         await b.AddAsync(Record("k1", 7, Who("bob@example.com", 'X', 0xee), Who("carol@example.com", 'C', 0xc0)));
         await b.AddAsync(Record("k2", 7, Who("bob@example.com", 'W', 0x77)));
         await b.AddAsync(Record("k3", 7, Who("bob@example.com", 'B', 0xb0)));
         await b.SaveRequestAsync(Request("r1"));
         await b.SaveRequestAsync(Request("r2"));
         await b.AddCorrespondentsAsync(["erin@example.com"]);
      });

      stores = await OpenAsync();
      var k1 = await stores.SecureMessageKeys.GetAsync("k1");
      Assert.Equal([1, 1, 1], k1!.KeyPackage);                                                       // this device's record
      Assert.Equal(Ih(0xb0), Assert.IsType<ConversationSnapshot.Identity>(k1!.SnapshotFor(CoraRust.AddressSignedForm("bob@example.com"))).IdentityHash);   // never replaced
      Assert.Equal(Ih(0xc0), Assert.IsType<ConversationSnapshot.Identity>(k1!.SnapshotFor(CoraRust.AddressSignedForm("carol@example.com"))).IdentityHash); // added
      var k2 = await stores.SecureMessageKeys.GetAsync("k2");
      Assert.Equal(Ih(0x77), Assert.IsType<ConversationSnapshot.Identity>(k2!.SnapshotFor(CoraRust.AddressSignedForm("bob@example.com"))).IdentityHash);  // no longer first contact
      Assert.NotNull(await stores.SecureMessageKeys.GetAsync("k3"));                                // added
      Assert.NotNull(await stores.SecureMessageKeys.GetRequestAsync("r1"));
      Assert.NotNull(await stores.SecureMessageKeys.GetRequestAsync("r2"));
      Assert.True(await stores.SecureMessageKeys.IsKnownCorrespondentAsync("dave@example.com"));
      Assert.True(await stores.SecureMessageKeys.IsKnownCorrespondentAsync("erin@example.com"));
      Assert.False(File.Exists(RestoredPath));                                                       // merged once, then gone
   }

   [Fact]
   public async Task Shares_AreAddedOnce_AndHistorySharedIsKept()
   {
      var stores = await OpenAsync();
      var at = new DateTime(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);
      await stores.SecureMessageKeys.AddShareAsync(new KeyShareRecord { RequestId = "q1", KeyId = "k1", Subject = "s", AtUtc = at, Shared = true });
      Close();
      await WriteRestoredFileAsync(async b =>
      {
         await b.AddShareAsync(new KeyShareRecord { RequestId = "q1", KeyId = "k1", Subject = "s", AtUtc = at, Shared = true });
         await b.MarkHistorySharedAsync(["q1"]);
         await b.AddShareAsync(new KeyShareRecord { RequestId = "q0", KeyId = "k0", Subject = "older", AtUtc = at.AddDays(-3), Shared = true });
      });

      stores = await OpenAsync();
      var shares = await stores.SecureMessageKeys.GetSharesAsync();
      Assert.Equal(2, shares.Count);
      Assert.True(shares.Single(s => s.RequestId == "q1").HistoryShared);
   }

   [Fact]
   public async Task AFileThatKeepsFailing_IsDroppedAfterThreeStarts_AndTheLiveFileIsUntouched()
   {
      var stores = await OpenAsync();
      await stores.SecureMessageKeys.AddAsync(Record("k1", 1));
      Close();
      // A restore file whose earlier merges failed: the attempts counter is already at the limit.
      await WriteRestoredFileAsync(b => b.AddAsync(Record("k9", 7)));
      File.WriteAllText(RestoredPath + ".attempts", SecureMessageKeyDatabase.MaxRestoreMergeAttempts.ToString());

      stores = await OpenAsync();
      Assert.NotNull(await stores.SecureMessageKeys.GetAsync("k1"));
      Assert.Null(await stores.SecureMessageKeys.GetAsync("k9"));
      Assert.False(File.Exists(RestoredPath));
      Assert.False(File.Exists(RestoredPath + ".attempts"));
   }

   [Fact]
   public void Restore_SetsTheKeyFileAside_ForTheRootAndForAnAccount_AndNothingElse()
   {
      Directory.CreateDirectory(_dir);
      File.WriteAllText(Path.Combine(_dir, StoreFiles.SecureMessageKeys), "live");
      var service = new DatabaseBackupService(new TempAppData(_dir), _keys);
      var stream = new MemoryStream();
      using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
      {
         void Add(string name, string text)
         {
            using var w = new StreamWriter(zip.CreateEntry(name).Open());
            w.Write(text);
         }
         Add(StoreFiles.SecureMessageKeys, "backup-root");
         Add($"owners/uidA1/{StoreFiles.SecureMessageKeys}", "backup-owner");
         Add($"mail_attachments/m1/{StoreFiles.SecureMessageKeys}", "an attachment with that name");
      }

      stream.Position = 0;
      service.RestoreBackupArchive(stream);

      Assert.Equal("live", File.ReadAllText(Path.Combine(_dir, StoreFiles.SecureMessageKeys)));            // never overwritten
      Assert.Equal("backup-root", File.ReadAllText(Path.Combine(_dir, StoreFiles.RestoredSecureMessageKeys)));
      Assert.Equal("backup-owner", File.ReadAllText(Path.Combine(_dir, "owners", "uidA1", StoreFiles.RestoredSecureMessageKeys)));
      Assert.Equal("an attachment with that name", File.ReadAllText(Path.Combine(_dir, "mail_attachments", "m1", StoreFiles.SecureMessageKeys)));

      // The selective restore (Mailboxes on) does the same.
      File.Delete(Path.Combine(_dir, StoreFiles.RestoredSecureMessageKeys));
      stream.Position = 0;
      service.RestoreBackupArchive(stream, restoreAccounts: false, restoreTags: false, restoreContacts: false, restoreMailboxes: true,
         restoreTrustedImageSenders: false, restoreBlacklist: false, restoreAiAutonomy: false, restoreAiResultCache: false);
      Assert.Equal("live", File.ReadAllText(Path.Combine(_dir, StoreFiles.SecureMessageKeys)));
      Assert.Equal("backup-root", File.ReadAllText(Path.Combine(_dir, StoreFiles.RestoredSecureMessageKeys)));
   }
}
