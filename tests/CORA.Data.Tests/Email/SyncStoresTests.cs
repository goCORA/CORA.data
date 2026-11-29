using CORA.Core.Security;
using CORA.Data.Contacts;
using CORA.Data.Email;
using CORA.Data.Sync;
using CORA.Data.Tests.App;
using LiteDB;

namespace CORA.Data.Tests.Email;

/// <summary>Step 3 of claude/design-cloud-backup-sync.md: identities and bookkeeping for sync.</summary>
public class SyncStoresTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "cora-tests-" + Guid.NewGuid().ToString("N"));
    private readonly KeyStorage _keys = new();
    private readonly InMemoryPreferenceStore _prefs = new();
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

    // Shared between "launches" so a reopened store can decrypt what the first one wrote.
    private sealed class KeyStorage : ISecureKeyStorage
    {
        private readonly Dictionary<string, string> _values = [];
        public Task<string?> GetAsync(string key) => Task.FromResult(_values.TryGetValue(key, out var v) ? v : null);
        public Task SetAsync(string key, string value) { _values[key] = value; return Task.CompletedTask; }
        public Task RemoveAsync(string key) { _values.Remove(key); return Task.CompletedTask; }
    }

    [Fact]
    public async Task History_IsNewestFirst_SurvivesAReopen_AndRemovesByAge()
    {
        var stores = await OpenAsync();
        var now = DateTime.UtcNow;
        await stores.SyncState.AddHistoryAsync(
        [
            new SyncHistoryEntry { AtUtc = now.AddDays(-100), Incoming = true, Item = "contacts", Count = 3 },
            new SyncHistoryEntry { AtUtc = now, Item = "password", Detail = "a@b.c", Count = 1 },
        ]);
        stores.Flush();

        stores = await OpenAsync();
        var history = await stores.SyncState.GetHistoryAsync();
        Assert.Equal(new[] { "password", "contacts" }, history.Select(h => h.Item));
        Assert.Equal(string.Empty, history[1].Detail);
        Assert.Equal(DateTimeKind.Utc, history[0].AtUtc.Kind);

        await stores.SyncState.RemoveHistoryAsync(now.AddDays(-90));
        Assert.Equal("password", Assert.Single(await stores.SyncState.GetHistoryAsync()).Item);
        await stores.SyncState.RemoveHistoryAsync(null);
        Assert.Empty(await stores.SyncState.GetHistoryAsync());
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

    [Fact]
    public async Task Contacts_FromBeforeSync_GetAStableSyncId_AndKeepTheirData()
    {
        await OpenAsync();
        Close();
        using (var file = EncryptedLiteDbFile.Open(Path.Combine(_dir, StoreFiles.Contacts)))
        {
            file.Database.GetCollection(LegacyContactMigration.CollectionName).Insert(new BsonDocument
            {
                ["_id"] = 5,
                ["FirstName"] = "Anna",
                ["LastName"] = "Roy",
                ["Email"] = "anna@example.com",
            });
        }

        var contact = Assert.Single(await (await OpenAsync()).Contacts.GetAllAsync());
        Assert.Equal(5, contact.Id);
        Assert.Equal("Anna", contact.FirstName);
        Assert.Equal("anna@example.com", contact.Email);
        Assert.Equal(32, contact.SyncId.Length);

        var again = Assert.Single(await (await OpenAsync()).Contacts.GetAllAsync());
        Assert.Equal(contact.SyncId, again.SyncId);
    }

    [Fact]
    public async Task Contacts_KeepTheirSyncId_ThroughEditsAndUndo()
    {
        var store = (await OpenAsync()).Contacts;
        var contact = new Contact { FirstName = "Anna", Email = "anna@example.com" };
        await store.SaveAsync(contact);
        var syncId = contact.SyncId;
        Assert.Equal(32, syncId.Length);

        // A page that builds a new object for an existing contact doesn't split its identity.
        await store.SaveAsync(new Contact { Id = contact.Id, FirstName = "Annie", Email = "anna@example.com" });
        var edited = await store.GetAsync(contact.Id);
        Assert.Equal(syncId, edited!.SyncId);
        Assert.Equal("Annie", edited.FirstName);

        await store.DeleteAsync(edited);
        await store.SaveAsync(edited); // undo
        Assert.Equal(syncId, (await store.GetAsync(contact.Id))!.SyncId);

        // Sync creates a contact from another device with that device's SyncId.
        var incoming = new Contact { SyncId = "abc", FirstName = "Ben" };
        await store.SaveAsync(incoming);
        Assert.Equal("abc", (await store.GetAsync(incoming.Id))!.SyncId);
    }

    private static StoredMailSummary Mail(string uidl, uint uid, string messageId) =>
        new() { Uidl = uidl, Uid = uid, Subject = "s", Date = DateTimeOffset.UnixEpoch, MessageId = messageId };

    [Fact]
    public async Task TagAssignments_GetTheirMessageId_FromCachedMail()
    {
        var stores = await OpenAsync();
        await stores.MailSync.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<one@x>"), Mail("2", 2, "")]);
        await stores.MailSync.UpsertAsync("a@x.com", "Work", [Mail("1", 1, "<work@x>")]);
        await stores.MailSync.UpsertAsync("b@x.com", "INBOX", [Mail("9", 9, "<nine@x>")]);

        var identities = await stores.MailSync.GetMessageIdentitiesAsync("a@x.com");
        Assert.Equal(new[] { "<one@x>", "<work@x>" }, identities.Select(i => i.MessageId).Order());
        Assert.Contains(identities, i => i is { FolderName: "Work", Uid: 1, MessageId: "<work@x>" });

        var tag = await stores.Tags.AddTagAsync("Follow up", "#F0C419");
        await stores.Tags.SetMessageTagAsync("a@x.com", "INBOX", 1, tag.Id);
        await stores.Tags.SetMessageTagAsync("a@x.com", "Work", 1, tag.Id);
        await stores.Tags.SetMessageTagAsync("a@x.com", "INBOX", 2, tag.Id); // no Message-Id
        await stores.Tags.SetMessageTagAsync("a@x.com", "INBOX", 7, tag.Id); // not cached any more
        await stores.Tags.SetMessageTagAsync("b@x.com", "INBOX", 9, tag.Id);

        Assert.Equal(3, await TagMessageIds.BackfillAsync(stores.Tags, stores.MailSync));
        var all = await stores.Tags.GetAssignmentsAsync();
        Assert.Equal(5, all.Count);
        Assert.Equal("<one@x>", all.Single(a => a is { AccountKey: "a@x.com", FolderName: "INBOX", Uid: 1 }).MessageId);
        Assert.Equal("<work@x>", all.Single(a => a.FolderName == "Work").MessageId);
        Assert.Equal("<nine@x>", all.Single(a => a.AccountKey == "b@x.com").MessageId);
        Assert.Equal(2, all.Count(a => a.MessageId.Length == 0));
        Assert.Equal(0, await TagMessageIds.BackfillAsync(stores.Tags, stores.MailSync));

        // A new tag on the same email keeps what is known about it.
        var other = await stores.Tags.AddTagAsync("Personal", "#000000");
        await stores.Tags.SetMessageTagAsync("a@x.com", "INBOX", 1, other.Id);
        var changed = (await stores.Tags.GetAssignmentsAsync()).Single(a => a is { FolderName: "INBOX", Uid: 1 });
        Assert.Equal(other.Id, changed.TagId);
        Assert.Equal("<one@x>", changed.MessageId);

        // The lookups the mailbox uses are unchanged.
        Assert.Equal(other.Id, (await stores.Tags.GetMessageTagAsync("a@x.com", "INBOX", 1))!.Id);
        Assert.Equal(3, (await stores.Tags.GetMessageTagIdsAsync("a@x.com", "INBOX")).Count);
    }

    [Fact]
    public async Task Summaries_KeepTheirTo_AndASummaryWithoutOneDoesNotBlankIt()
    {
        var mail = (await OpenAsync()).MailSync;
        var first = Mail("1", 1, "<one@x>");
        first.To = "Ann <ann@x.com>, bob@x.com";
        await mail.UpsertAsync("a@x.com", "Sent", [first, Mail("2", 2, "<two@x>")]);

        var rows = await mail.GetCachedSummariesAsync("a@x.com", "Sent");
        Assert.Equal("Ann <ann@x.com>, bob@x.com", rows.Single(r => r.Uidl == "1").To);
        Assert.Equal(string.Empty, rows.Single(r => r.Uidl == "2").To);

        // A later sync path that has no To leaves the stored one alone.
        await mail.UpsertAsync("a@x.com", "Sent", [Mail("1", 1, "<one@x>")]);
        rows = await mail.GetCachedSummariesAsync("a@x.com", "Sent");
        Assert.Equal("Ann <ann@x.com>, bob@x.com", rows.Single(r => r.Uidl == "1").To);

        // Filling in older rows: only the ones without a To change; unknown uidls are skipped.
        await mail.FillMissingToAsync("a@x.com", "Sent", new Dictionary<string, string>
        {
            ["1"] = "someone@else.com",
            ["2"] = "carl@x.com",
            ["missing"] = "x@x.com",
        });
        rows = await mail.GetCachedSummariesAsync("a@x.com", "Sent");
        Assert.Equal("Ann <ann@x.com>, bob@x.com", rows.Single(r => r.Uidl == "1").To);
        Assert.Equal("carl@x.com", rows.Single(r => r.Uidl == "2").To);
    }

    [Fact]
    public async Task AnAccountThatWasPop3_KeepsItsDeviceOnlyMailInFromPop3_OrDeletesIt()
    {
        var stores = await OpenAsync();
        var mail = stores.MailSync;
        var service = new MailKitEmailService(mail, stores.Blacklist);
        var imap = new MailAccount { EmailAddress = "a@x.com", IncomingProtocol = IncomingProtocol.Imap };

        // From the POP3 days: two Inbox messages the server dropped, one it still has (an IMAP sync
        // replaces that one), and a folder made in goCORA with one message.
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("p1", 1, "<p1@x>"), Mail("p2", 2, "<p2@x>"), Mail("p3", 3, "<p3@x>")]);
        await mail.MarkLocalOnlyAsync("a@x.com", "INBOX", ["p1", "p2"]);
        await mail.AddCustomFolderAsync("a@x.com", "Receipts");
        await mail.UpsertAsync("a@x.com", "Receipts", [Mail("p4", 1, "<p4@x>")]);

        Assert.Equal(3, await service.CountPop3LeftoversAsync(imap));
        Assert.Equal(0, await service.CountPop3LeftoversAsync(new MailAccount { EmailAddress = "a@x.com", IncomingProtocol = IncomingProtocol.Pop3 }));

        Assert.Equal(3, await service.SettlePop3LeftoversAsync(imap, keep: true));
        var kept = await mail.GetCachedSummariesAsync("a@x.com", MailKitEmailService.KeptFromPop3FolderName);
        Assert.Equal(new[] { "p1", "p2", "p4" }, kept.Select(s => s.Uidl).Order());
        Assert.Equal(new[] { "p3" }, (await mail.GetCachedSummariesAsync("a@x.com", "INBOX")).Select(s => s.Uidl));
        Assert.Empty(await mail.GetCustomFoldersAsync("a@x.com"));
        Assert.Equal(0, await service.CountPop3LeftoversAsync(imap));   // asked once only

        // Deleting instead: nothing is moved.
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("p5", 5, "<p5@x>")]);
        await mail.MarkLocalOnlyAsync("a@x.com", "INBOX", ["p5"]);
        Assert.Equal(1, await service.SettlePop3LeftoversAsync(imap, keep: false));
        Assert.Equal(new[] { "p3" }, (await mail.GetCachedSummariesAsync("a@x.com", "INBOX")).Select(s => s.Uidl));
        Assert.Equal(3, (await mail.GetCachedSummariesAsync("a@x.com", MailKitEmailService.KeptFromPop3FolderName)).Count);
    }

    [Fact]
    public async Task MailGoneFromTheServer_StaysInItsFolder_AndKeepsItsBody()
    {
        var mail = (await OpenAsync()).MailSync;
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<one@x>"), Mail("2", 2, "<two@x>")]);
        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", new StoredMailBody { TextBody = "hello" });

        var gone = MailKitEmailService.FindStaleUidls(["1", "2"], new HashSet<string> { "2" }, new HashSet<string>());
        Assert.Equal(new[] { "1" }, gone);
        await mail.MarkLocalOnlyAsync("a@x.com", "INBOX", gone);
        await mail.MarkLocalOnlyAsync("a@x.com", "INBOX", ["missing"]);

        var rows = await mail.GetCachedSummariesAsync("a@x.com", "INBOX");
        Assert.Equal(2, rows.Count);
        Assert.True(rows.Single(r => r.Uidl == "1").IsLocalOnly);
        Assert.False(rows.Single(r => r.Uidl == "2").IsLocalOnly);
        Assert.Empty(await mail.GetCachedSummariesAsync("a@x.com", "Trash"));
        Assert.Equal("hello", (await mail.GetBodyAsync("a@x.com", "INBOX", "1"))!.TextBody);

        // The next sync leaves it alone.
        var localOnly = rows.Where(r => r.IsLocalOnly).Select(r => r.Uidl).ToHashSet();
        Assert.Empty(MailKitEmailService.FindStaleUidls(["1", "2"], new HashSet<string> { "2" }, localOnly));
    }

    [Fact]
    public async Task FolderReads_SeeOnlyTheirOwnFolder_AndBodiesAreFoundByTheirIds()
    {
        var mail = (await OpenAsync()).MailSync;
        await mail.UpsertAsync("a@x.com", "Work", [Mail("1", 1, "<w1@x>"), Mail("2", 2, "<w2@x>")]);
        await mail.UpsertAsync("a@x.com", "Work/Old", [Mail("3", 3, "<o3@x>")]);
        await mail.UpsertAsync("a@x.com.au", "Work", [Mail("4", 4, "<au4@x>")]);
        await mail.UpsertAsync("b@x.com", "Work", [Mail("5", 5, "<b5@x>")]);
        await mail.UpsertBodyAsync("a@x.com", "Work", "1", new StoredMailBody { TextBody = "one" });
        await mail.UpsertBodyAsync("a@x.com", "Work/Old", "3", new StoredMailBody { TextBody = "three" });

        var rows = await mail.GetCachedSummariesAsync("a@x.com", "Work");
        Assert.Equal(new[] { "1", "2" }, rows.Select(r => r.Uidl).Order());
        Assert.Equal(2, await mail.CountCachedAsync("a@x.com", "Work"));
        Assert.Equal(1, await mail.CountCachedAsync("a@x.com", "Work/Old"));
        Assert.Equal(new[] { "2" }, await mail.GetUidlsMissingBodyAsync("a@x.com", "Work"));
        Assert.Empty(await mail.GetUidlsMissingBodyAsync("a@x.com", "Work/Old"));
        Assert.Equal(new[] { "1", "2" }, (await mail.GetKnownUidlsAsync("a@x.com", "Work")).Order());
    }

    private string[] BodyFiles() =>
        Directory.Exists(Path.Combine(_dir, StoreFiles.BodiesDirectory))
            ? Directory.GetFiles(Path.Combine(_dir, StoreFiles.BodiesDirectory), "*.cora", SearchOption.AllDirectories)
            : [];

    [Fact]
    public async Task AfterAKeyChange_MessageFiles_AreRewrittenUnderTheCurrentKey_Once()
    {
        var stores = await OpenAsync();
        var mail = stores.MailSync;
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<1@x>")]);
        var saved = await mail.SaveAttachmentAsync("a@x.com", "INBOX", "1", "0", "f.txt", new MemoryStream([1, 2, 3]));
        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", new StoredMailBody
        {
            TextBody = "old key",
            Attachments = [new StoredMailAttachment { PartSpecifier = "0", FileName = "f.txt", Size = 3, CachePath = saved }],
        }, inOwnFile: true);
        Assert.Equal(0, await mail.ReencryptMessageFilesAsync());   // nothing asked for it yet
        stores.Flush();
        Close();

        // Like a restore: everything on disk is now under a retired key.
        await Cora.RotateMasterKeyAsync(_keys);
        mail = (await OpenAsync()).MailSync;   // the mail file opens with the retired key
        var files = BodyFiles().Append(saved).ToList();
        var before = files.Select(File.ReadAllBytes).ToList();

        Assert.Equal(2, await mail.ReencryptMessageFilesAsync());
        for (var i = 0; i < files.Count; i++)
            Assert.NotEqual(before[i], File.ReadAllBytes(files[i]));   // rewritten
        Assert.Equal(0, await mail.ReencryptMessageFilesAsync());      // done once

        Assert.Equal("old key", (await mail.GetBodyAsync("a@x.com", "INBOX", "1"))?.TextBody);
        using var attachment = mail.OpenAttachment(saved);
        using var copy = new MemoryStream();
        attachment.CopyTo(copy);
        Assert.Equal(new byte[] { 1, 2, 3 }, copy.ToArray());
    }

    [Fact]
    public async Task BodyInOwnFile_ReadsBack_IsEncrypted_AndSurvivesAReopen()
    {
        var mail = (await OpenAsync()).MailSync;
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<one@x>")]);
        var body = new StoredMailBody { TextBody = "hello secret text", HtmlBody = "<p>secret html</p>", To = "b@x.com" };

        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", body, inOwnFile: true);

        var file = Assert.Single(BodyFiles());
        Assert.DoesNotContain("secret", System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(file)));
        var read = await mail.GetBodyAsync("a@x.com", "INBOX", "1");
        Assert.Equal("hello secret text", read?.TextBody);
        Assert.Equal("<p>secret html</p>", read?.HtmlBody);
        Assert.Equal("b@x.com", read?.To);
        Assert.Empty(await mail.GetUidlsMissingBodyAsync("a@x.com", "INBOX"));

        var stores = await OpenAsync();
        Assert.Equal("hello secret text", (await stores.MailSync.GetBodyAsync("a@x.com", "INBOX", "1"))?.TextBody);
    }

    [Fact]
    public async Task BodyInOwnFile_SavedAgain_KeepsOneFile_AndBackInTheRow_RemovesIt()
    {
        var mail = (await OpenAsync()).MailSync;
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<one@x>")]);

        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", new StoredMailBody { TextBody = "first" }, inOwnFile: true);
        var file = Assert.Single(BodyFiles());
        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", new StoredMailBody { TextBody = "second" }, inOwnFile: true);
        Assert.Equal(file, Assert.Single(BodyFiles()));
        Assert.Equal("second", (await mail.GetBodyAsync("a@x.com", "INBOX", "1"))?.TextBody);

        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", new StoredMailBody { TextBody = "third" });
        Assert.Empty(BodyFiles());
        Assert.Equal("third", (await mail.GetBodyAsync("a@x.com", "INBOX", "1"))?.TextBody);
    }

    [Fact]
    public async Task BodyInOwnFile_GoesWithItsMessage_AndItsAccount()
    {
        var mail = (await OpenAsync()).MailSync;
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<one@x>"), Mail("2", 2, "<two@x>")]);
        await mail.UpsertAsync("b@x.com", "INBOX", [Mail("3", 3, "<three@x>")]);
        foreach (var (account, uidl) in new[] { ("a@x.com", "1"), ("a@x.com", "2"), ("b@x.com", "3") })
            await mail.UpsertBodyAsync(account, "INBOX", uidl, new StoredMailBody { TextBody = uidl }, inOwnFile: true);
        Assert.Equal(3, BodyFiles().Length);

        await mail.DeleteAsync("a@x.com", "INBOX", "1");
        Assert.Equal(2, BodyFiles().Length);
        Assert.Null(await mail.GetBodyAsync("a@x.com", "INBOX", "1"));

        await mail.DeleteAccountDataAsync("a@x.com");
        Assert.Single(BodyFiles());
        Assert.Equal("3", (await mail.GetBodyAsync("b@x.com", "INBOX", "3"))?.TextBody);
    }

    [Fact]
    public async Task Move_PutsServerMailIntoFiles_LeavesTheRest_AndEveryMessageStillOpens()
    {
        var stores = await OpenAsync();
        var mail = stores.MailSync;
        // Saved the old way: text in the database.
        var imap = Enumerable.Range(1, 120).Select(i => Mail(i.ToString(), (uint)i, $"<i{i}@x>")).ToList();
        await mail.UpsertAsync("a@x.com", "INBOX", imap);
        foreach (var m in imap)
            await mail.UpsertBodyAsync("a@x.com", "INBOX", m.Uidl, new StoredMailBody { TextBody = "imap " + m.Uidl, HtmlBody = "<p>" + m.Uidl + "</p>" });
        await mail.UpsertAsync("a@x.com", "Sent", [Mail("s1", 1, "<s1@x>")]);
        await mail.UpsertBodyAsync("a@x.com", "Sent", "s1", new StoredMailBody { TextBody = "sent copy" });
        await mail.UpsertAsync("pop@x.com", "INBOX", [Mail("p1", 1, "<p1@x>")]);
        await mail.UpsertBodyAsync("pop@x.com", "INBOX", "p1", new StoredMailBody { TextBody = "pop mail" });
        var waits = 0;

        var moved = await mail.MoveBodiesIntoFilesAsync(
            (account, folder) => account == "a@x.com" && folder != "Sent",
            () => { waits++; return Task.CompletedTask; });

        Assert.Equal(120, moved);
        Assert.Equal(120, BodyFiles().Length);
        Assert.Equal(2, waits);   // between the three batches of 50
        Assert.Equal("imap 7", (await mail.GetBodyAsync("a@x.com", "INBOX", "7"))?.TextBody);
        Assert.Equal("<p>120</p>", (await mail.GetBodyAsync("a@x.com", "INBOX", "120"))?.HtmlBody);
        Assert.Equal("sent copy", (await mail.GetBodyAsync("a@x.com", "Sent", "s1"))?.TextBody);
        Assert.Equal("pop mail", (await mail.GetBodyAsync("pop@x.com", "INBOX", "p1"))?.TextBody);

        Assert.Equal(0, await mail.MoveBodiesIntoFilesAsync((account, folder) => account == "a@x.com" && folder != "Sent"));   // nothing left to move

        // Step 6: the Sent copy and the POP3 mail move too, and still open.
        Assert.Equal(2, await mail.MoveBodiesIntoFilesAsync((_, _) => true));
        Assert.Equal(122, BodyFiles().Length);
        Assert.Equal("sent copy", (await mail.GetBodyAsync("a@x.com", "Sent", "s1"))?.TextBody);
        Assert.Equal("pop mail", (await mail.GetBodyAsync("pop@x.com", "INBOX", "p1"))?.TextBody);

        // Reopened (and compacted at that start): everything still opens.
        var reopened = (await OpenAsync()).MailSync;
        Assert.Equal("imap 99", (await reopened.GetBodyAsync("a@x.com", "INBOX", "99"))?.TextBody);
        Assert.Equal("pop mail", (await reopened.GetBodyAsync("pop@x.com", "INBOX", "p1"))?.TextBody);
    }

    [Fact]
    public async Task Attachment_IsSavedEncrypted_UnderARandomName_AndReadsBack()
    {
        var mail = (await OpenAsync()).MailSync;
        var data = new byte[30_000];
        new Random(5).NextBytes(data);

        var path = await mail.SaveAttachmentAsync("a@x.com", "INBOX", "1", "2", "secret-report.pdf", new MemoryStream(data));

        Assert.EndsWith(".cora", path);
        Assert.DoesNotContain("secret", path);
        Assert.StartsWith(Path.Combine(_dir, StoreFiles.AttachmentsDirectory), path);
        Assert.NotEqual(data, File.ReadAllBytes(path));
        using var read = new MemoryStream();
        using (var opened = mail.OpenAttachment(path))
            opened.CopyTo(read);
        Assert.Equal(data, read.ToArray());
    }

    [Fact]
    public async Task OldPlainAttachments_AreEncrypted_Once()
    {
        var mail = (await OpenAsync()).MailSync;
        var plainDir = Path.Combine(_dir, StoreFiles.AttachmentsDirectory, "a@x.com", "INBOX", "1");
        Directory.CreateDirectory(plainDir);
        var plain = Path.Combine(plainDir, "2_invoice.pdf");
        var data = new byte[5_000];
        new Random(6).NextBytes(data);
        File.WriteAllBytes(plain, data);
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<one@x>")]);
        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", new StoredMailBody
        {
            TextBody = "see attached",
            Attachments = [new StoredMailAttachment { PartSpecifier = "2", FileName = "invoice.pdf", Size = data.Length, CachePath = plain }],
        });

        Assert.Equal(1, await mail.EncryptAttachmentFilesAsync());

        Assert.False(File.Exists(plain));
        var attachment = Assert.Single((await mail.GetBodyAsync("a@x.com", "INBOX", "1"))!.Attachments);
        Assert.EndsWith(".cora", attachment.CachePath);
        using var read = new MemoryStream();
        using (var opened = mail.OpenAttachment(attachment.CachePath))
            opened.CopyTo(read);
        Assert.Equal(data, read.ToArray());
        Assert.Equal(0, await mail.EncryptAttachmentFilesAsync());   // done once
    }

    [Fact]
    public async Task Sweep_DeletesOnlyOldFilesNoMessagePointsTo()
    {
        var mail = (await OpenAsync()).MailSync;
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<one@x>")]);
        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", new StoredMailBody { TextBody = "kept" }, inOwnFile: true);
        var kept = Assert.Single(BodyFiles());
        var bodies = Path.Combine(_dir, StoreFiles.BodiesDirectory, "ff");
        Directory.CreateDirectory(bodies);
        var orphan = Path.Combine(bodies, "ff00000000000000000000000000orph.cora");
        var young = Path.Combine(bodies, "ff00000000000000000000000000youn.cora");
        File.WriteAllBytes(orphan, [1, 2, 3]);
        File.WriteAllBytes(young, [1, 2, 3]);
        File.SetLastWriteTimeUtc(orphan, DateTime.UtcNow.AddHours(-1));
        File.SetLastWriteTimeUtc(kept, DateTime.UtcNow.AddHours(-1));
        var waits = 0;

        var deleted = await mail.SweepOrphanBodyFilesAsync(() => { waits++; return Task.CompletedTask; });

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(young));     // may be a save under way
        Assert.True(File.Exists(kept));
        Assert.Equal("kept", (await mail.GetBodyAsync("a@x.com", "INBOX", "1"))?.TextBody);
        Assert.Equal(0, waits);              // fewer than 200 files
    }

    [Fact]
    public async Task Sweep_DeletesLeftOverAttachmentFiles_AndRemovingAnAccountDeletesItsAttachments()
    {
        var mail = (await OpenAsync()).MailSync;
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<one@x>")]);
        var saved = await mail.SaveAttachmentAsync("a@x.com", "INBOX", "1", "0", "f.txt", new MemoryStream([1, 2, 3]));
        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", new StoredMailBody
        {
            Attachments = [new StoredMailAttachment { PartSpecifier = "0", FileName = "f.txt", Size = 3, CachePath = saved }],
        });
        var root = Path.Combine(_dir, StoreFiles.AttachmentsDirectory);
        Directory.CreateDirectory(Path.Combine(root, "ab"));
        var orphan = Path.Combine(root, "ab", "ab" + new string('0', 30) + ".cora");
        var young = Path.Combine(root, "ab", "ab" + new string('1', 30) + ".cora");
        var notOurs = Path.Combine(root, "ab", "notes.cora");                 // a name goCORA doesn't make
        Directory.CreateDirectory(Path.Combine(root, "other"));
        var elsewhere = Path.Combine(root, "other", "ab" + new string('2', 30) + ".cora");
        foreach (var path in new[] { orphan, young, notOurs, elsewhere })
            File.WriteAllBytes(path, [1, 2, 3]);
        foreach (var path in new[] { orphan, notOurs, elsewhere, saved })
            File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddHours(-1));

        Assert.Equal(1, await mail.SweepOrphanBodyFilesAsync());

        Assert.False(File.Exists(orphan));
        Assert.True(File.Exists(young));      // may be a save under way
        Assert.True(File.Exists(notOurs));
        Assert.True(File.Exists(elsewhere));
        Assert.True(File.Exists(saved));       // a message points to it

        await mail.DeleteAccountDataAsync("a@x.com");
        Assert.False(File.Exists(saved));
    }

    [Fact]
    public async Task BodyInOwnFile_WhenTheFileIsGone_CountsAsNotSaved()
    {
        var mail = (await OpenAsync()).MailSync;
        await mail.UpsertAsync("a@x.com", "INBOX", [Mail("1", 1, "<one@x>")]);
        await mail.UpsertBodyAsync("a@x.com", "INBOX", "1", new StoredMailBody { TextBody = "gone" }, inOwnFile: true);

        File.Delete(Assert.Single(BodyFiles()));

        Assert.Null(await mail.GetBodyAsync("a@x.com", "INBOX", "1"));
    }

    [Fact]
    public async Task CachedPage_IsTheNewestFirst_LikeTheWholeFolder()
    {
        var mail = (await OpenAsync()).MailSync;
        var start = new DateTimeOffset(2026, 11, 1, 8, 0, 0, TimeSpan.FromHours(-5));
        StoredMailSummary Dated(int i, DateTimeOffset date)
        {
            var m = Mail(i.ToString(), (uint)i, $"<m{i}@x>");
            m.Date = date;
            return m;
        }
        // Dates out of order, and one moved later by an update.
        var rows = Enumerable.Range(1, 30).Select(i => Dated(i, start.AddHours((i * 7) % 30))).ToList();
        await mail.UpsertAsync("a@x.com", "INBOX", rows);
        await mail.UpsertAsync("a@x.com", "INBOX/Old", [Dated(99, start.AddYears(1))]);
        await mail.UpsertAsync("a@x.com", "INBOX", [Dated(1, start.AddDays(10))]);

        var whole = (await mail.GetCachedSummariesAsync("a@x.com", "INBOX")).Select(s => s.Uidl).ToList();
        var first = (await mail.GetCachedPageAsync("a@x.com", "INBOX", 0, 10)).Select(s => s.Uidl).ToList();
        var second = (await mail.GetCachedPageAsync("a@x.com", "INBOX", 10, 10)).Select(s => s.Uidl).ToList();

        Assert.Equal(30, whole.Count);
        Assert.Equal("1", first[0]);
        Assert.Equal(whole.Take(10), first);
        Assert.Equal(whole.Skip(10).Take(10), second);
    }

    [Fact]
    public async Task FirstSync_MatchesContacts_ByEmail_OrByNameAndPhone_WhenNeitherHasAnEmail()
    {
        var store = (await OpenAsync()).Contacts;
        var adapter = new ContactsSyncAdapter(store);
        var byEmail = new Contact { FirstName = "Anna", Email = "Anna@Example.com" };
        var byPhone = new Contact { FirstName = "Ben", LastName = "Roy", Phone = "(613) 555-0100" };
        var otherPhone = new Contact { FirstName = "Ben", LastName = "Roy", Phone = "613-555-0199" };
        var noName = new Contact { Phone = "613-555-0100" };
        foreach (var c in new[] { byEmail, byPhone, otherPhone, noName })
            await store.SaveAsync(c);

        await adapter.AlignAsync(new Dictionary<string, string>
        {
            ["cloud-email"] = """{"First":"Ann","Last":"","Email":"anna@example.com","Phone":"","Photo":"","IsGoCORA":false,"Tags":""}""",
            ["cloud-phone"] = """{"First":"ben","Last":"ROY","Email":"","Phone":"613 555 0100","Photo":"","IsGoCORA":false,"Tags":""}""",
            ["cloud-noname"] = """{"First":"","Last":"","Email":"","Phone":"6135550100","Photo":"","IsGoCORA":false,"Tags":""}""",
        }, CancellationToken.None);

        Assert.Equal("cloud-email", (await store.GetAsync(byEmail.Id))!.SyncId);
        Assert.Equal("cloud-phone", (await store.GetAsync(byPhone.Id))!.SyncId);
        Assert.Equal(otherPhone.SyncId, (await store.GetAsync(otherPhone.Id))!.SyncId);
        Assert.Equal(noName.SyncId, (await store.GetAsync(noName.Id))!.SyncId);
    }

    [Fact]
    public async Task ChangesThatSyncCarries_RaiseAnEvent_ButFillingInMessageIdsDoesNot()
    {
        var stores = await OpenAsync();
        var raised = 0;
        stores.SyncableDataChanged += () => Interlocked.Increment(ref raised);

        await stores.Contacts.SaveAsync(new Contact { FirstName = "Anna" });
        Assert.Equal(1, raised);
        var tag = await stores.Tags.AddTagAsync("Work", "#000000");
        Assert.Equal(2, raised);
        await stores.Tags.SetMessageTagAsync("a@x.com", "INBOX", 1, tag.Id);
        Assert.Equal(3, raised);
        await stores.Blacklist.BlacklistSenderAsync("spam@x.com");
        await stores.Blacklist.RemoveSenderAsync("spam@x.com");
        Assert.Equal(5, raised);
        await stores.TrustedImageSenders.SetTrustedAsync("a@x.com", true);
        Assert.Equal(6, raised);

        await stores.Tags.SetAssignmentMessageIdAsync("a@x.com", "INBOX", 1, "<m@x>");
        Assert.Equal(6, raised);
    }

    [Fact]
    public async Task SyncState_SurvivesARestart()
    {
        var state = (await OpenAsync()).SyncState;
        Assert.Null(await state.GetOwnerAsync());
        Assert.Equal(0, (await state.GetKindAsync("tags")).HighestVersionSeen);

        await state.SetOwnerAsync("uid1");
        await state.SetKindAsync(new SyncKindState { Kind = "contacts", HighestVersionSeen = 7, AppliedVersion = 6 });
        var changed = new DateTime(2026, 11, 4, 12, 0, 0, DateTimeKind.Utc);
        await state.SaveItemsAsync("contacts", [new SyncItemState { ItemId = "a", Revision = 3, DeviceId = "d1", Hash = "h", ChangedUtc = changed }]);
        await state.SetHeldAccountAsync(new SyncHeldAccount { Email = " Work@X.com ", State = SyncHeldState.Skipped, Data = "{}" });
        await state.SetValueAsync("passwords", "off");
        await state.SetPendingTagAsync(new SyncPendingTag { AccountKey = "a@x.com", MessageId = "<m>", TagId = "t1" });

        Close();
        state = (await OpenAsync()).SyncState;
        Assert.Equal("uid1", await state.GetOwnerAsync());
        Assert.Equal(7, (await state.GetKindAsync("contacts")).HighestVersionSeen);
        Assert.Equal(6, (await state.GetKindAsync("contacts")).AppliedVersion);
        var item = Assert.Single(await state.GetItemsAsync("contacts"));
        Assert.Equal(("a", 3L, "d1", "h", false), (item.ItemId, item.Revision, item.DeviceId, item.Hash, item.Deleted));
        Assert.Equal(changed, item.ChangedUtc);
        Assert.Empty(await state.GetItemsAsync("tags"));
        var held = Assert.Single(await state.GetHeldAccountsAsync());
        Assert.Equal(("work@x.com", SyncHeldState.Skipped, "{}"), (held.Email, held.State, held.Data));
        Assert.Equal("off", await state.GetValueAsync("passwords"));
        Assert.Equal("t1", Assert.Single(await state.GetPendingTagsAsync()).TagId);
    }

    [Fact]
    public async Task SyncState_NeverLowersTheVersionSeen()
    {
        var state = (await OpenAsync()).SyncState;
        await state.SetKindAsync(new SyncKindState { Kind = "tags", HighestVersionSeen = 40, AppliedVersion = 40 });
        await state.SetKindAsync(new SyncKindState { Kind = "tags", HighestVersionSeen = 3, AppliedVersion = 3 });
        var kind = await state.GetKindAsync("tags");
        Assert.Equal(40, kind.HighestVersionSeen);
        Assert.Equal(3, kind.AppliedVersion);
    }

    [Fact]
    public async Task SyncState_UpdatesRemovesAndPurges()
    {
        var state = (await OpenAsync()).SyncState;
        var old = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var recent = new DateTime(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
        await state.SaveItemsAsync("tags",
        [
            new SyncItemState { ItemId = "kept", Revision = 1, ChangedUtc = old },
            new SyncItemState { ItemId = "old-marker", Revision = 1, Deleted = true, ChangedUtc = old },
            new SyncItemState { ItemId = "new-marker", Revision = 1, Deleted = true, ChangedUtc = recent },
        ]);
        await state.SaveItemsAsync("tags", [new SyncItemState { ItemId = "kept", Revision = 2, ChangedUtc = old }]);
        Assert.All(await state.GetItemsAsync("tags"), i => Assert.Equal((string.Empty, string.Empty), (i.DeviceId, i.Hash)));
        Assert.Equal(1, await state.PurgeDeletedAsync(new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

        var items = await state.GetItemsAsync("tags");
        Assert.Equal(new[] { "kept", "new-marker" }, items.Select(i => i.ItemId).Order());
        Assert.Equal(2, items.Single(i => i.ItemId == "kept").Revision);

        await state.SetPendingTagAsync(new SyncPendingTag { AccountKey = "a", MessageId = "m", TagId = "t1" });
        await state.SetPendingTagAsync(new SyncPendingTag { AccountKey = "a", MessageId = "m", TagId = "t2" });
        Assert.Equal("t2", Assert.Single(await state.GetPendingTagsAsync()).TagId);
        await state.RemovePendingTagAsync("a", "m");
        Assert.Empty(await state.GetPendingTagsAsync());

        await state.SetHeldAccountAsync(new SyncHeldAccount { Email = "a@x.com", State = SyncHeldState.WaitingRemove });
        await state.RemoveHeldAccountAsync("A@X.com");
        Assert.Empty(await state.GetHeldAccountsAsync());
    }

    [Fact]
    public async Task SyncState_ResetForgetsEverything()
    {
        var state = (await OpenAsync()).SyncState;
        await state.SetOwnerAsync("uid1");
        await state.SetKindAsync(new SyncKindState { Kind = "tags", HighestVersionSeen = 5 });
        await state.SaveItemsAsync("tags", [new SyncItemState { ItemId = "a" }]);
        await state.SetHeldAccountAsync(new SyncHeldAccount { Email = "a@x.com" });
        await state.SetPendingTagAsync(new SyncPendingTag { AccountKey = "a", MessageId = "m", TagId = "t" });

        await state.ResetAsync();
        Assert.Null(await state.GetOwnerAsync());
        Assert.Equal(0, (await state.GetKindAsync("tags")).HighestVersionSeen);
        Assert.Empty(await state.GetItemsAsync("tags"));
        Assert.Empty(await state.GetHeldAccountsAsync());
        Assert.Empty(await state.GetPendingTagsAsync());
    }

    [Fact]
    public async Task SyncState_IsInNoBackup_AndEraseDeletesIt()
    {
        Assert.DoesNotContain(StoreFiles.SyncState, StoreFiles.Databases);
        var stores = await OpenAsync();
        await stores.SyncState.SetOwnerAsync("uid1");
        stores.Flush();
        Assert.True(File.Exists(Path.Combine(_dir, StoreFiles.SyncState)));

        Assert.Empty(await stores.WipeAllAsync());
        _stores = null;
        Assert.Empty(Directory.EnumerateFiles(_dir, StoreFiles.SyncState + "*"));
    }

    [Fact]
    public async Task SecureMessageKeys_ReachDisk_WhenTheStoresClose()
    {
        var stores = await OpenAsync();
        await stores.SecureMessageKeys.AddAsync(new SecureMessageKeyRecord
        {
            KeyId = "0123456789abcdef0123456789abcdef",
            SenderAddress = "a@x.com",
            KeyPackage = [1, 2, 3],
            CreatedUtc = DateTime.UtcNow,
        });
        Close();
        Assert.NotNull(await (await OpenAsync()).SecureMessageKeys.GetAsync("0123456789abcdef0123456789abcdef"));
    }
}
