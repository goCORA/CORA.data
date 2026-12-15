using System.Net.Http.Json;
using System.Text.Json.Serialization;
using MailKit;
using MailKit.Net.Imap;
using MailKit.Net.Pop3;
using MailKit.Net.Smtp;
using MailKit.Search;
using MailKit.Security;
using MimeKit;

namespace CORA.Data.Email;

/// <summary>
/// Thrown by <see cref="MailKitEmailService.SignInAsync"/> when the incoming
/// (POP3/IMAP) server, the outgoing (SMTP) server, or both fail validation.
/// </summary>
public sealed class MailSignInException : Exception
{
    public bool IncomingFailed { get; }
    public bool OutgoingFailed { get; }
    public Exception? IncomingException { get; }
    public Exception? OutgoingException { get; }

    public MailSignInException(
        string message, bool incomingFailed, bool outgoingFailed,
        Exception? incomingException, Exception? outgoingException)
        : base(message, incomingException ?? outgoingException)
    {
        IncomingFailed = incomingFailed;
        OutgoingFailed = outgoingFailed;
        IncomingException = incomingException;
        OutgoingException = outgoingException;
    }
}

/// <summary>
/// MailKit-based implementation of <see cref="IEmailService"/> using IMAP for
/// reading/managing mail and SMTP for sending. Connections are opened per
/// operation to keep the implementation simple and robust across mobile
/// networking conditions.
/// </summary>
public class MailKitEmailService : IEmailService
{
    /// <summary>
    /// Local-only virtual folder (like POP3's virtual "Junk") that holds a locally-cached
    /// copy of every message sent from this device, for both IMAP and POP3 accounts.
    /// Sending mail via SMTP does not itself save a copy anywhere, so this is synthesized
    /// entirely client-side and never round-trips to the server.
    /// </summary>
    internal const string SentFolderName = "Sent";

    /// <summary>
    /// An IMAP account's device-only folder for mail kept from when the account was POP3
    /// (Joe 2026-11-27): mail the server no longer has, kept on this device only, like Sent.
    /// </summary>
    internal const string KeptFromPop3FolderName = "From POP3";

    /// <summary>goCORA's own folders that exist on this device only, for any account: Sent and From POP3.</summary>
    private static bool IsLocalFolderName(string? folderFullName) =>
        string.Equals(folderFullName, SentFolderName, StringComparison.OrdinalIgnoreCase)
        || string.Equals(folderFullName, KeptFromPop3FolderName, StringComparison.OrdinalIgnoreCase);

    /// <summary>A folder whose mail is handled on this device only: every POP3 folder, and Sent / From POP3.</summary>
    private static bool IsDeviceFolder(MailAccount account, string? folderFullName) =>
        account.IsPop3 || IsLocalFolderName(folderFullName);

    /// <summary>
    /// Local-only virtual folder (POP3 only) that holds deleted messages so they are never
    /// permanently lost. Deleting a POP3 message moves it here instead of removing it outright.
    /// A message the server no longer has stays where it is (see SyncFolderAsync). Because
    /// deleted messages no longer have a reliable server UIDL, entries here are stored without one.
    /// </summary>
    internal const string TrashFolderName = "Trash";

    private readonly List<MailAccount> _accounts = [];
    private readonly IMailSyncStore _syncStore;
    private readonly IBlacklistStore _blacklistStore;

    /// <summary>Generates a UID for a locally-synthesized message (e.g. a just-sent message) that will not collide with real server UIDs within its own virtual folder.</summary>
    private static uint NextLocalUid() => unchecked((uint)DateTimeOffset.UtcNow.Ticks);
    private MailAccount? _currentAccount;

    public MailKitEmailService(IMailSyncStore syncStore, IBlacklistStore blacklistStore)
    {
        _syncStore = syncStore;
        _blacklistStore = blacklistStore;
        _ = Task.Run(DeleteEarlierTempFolders);
    }

    // Downloaded messages and decoded attachments pass through plain temporary files before they
    // are saved encrypted. They go into goCORA's own folder, one subfolder per run of the app, so
    // anything a closed or killed run left behind is deleted at the next start (never this run's
    // files, which may be in use).
    private static readonly string TempRoot = Path.Combine(Path.GetTempPath(), "gocora-mail");
    private static readonly string RunTempFolder = Path.Combine(TempRoot, Guid.NewGuid().ToString("N"));

    private static string NewTempFile()
    {
        Directory.CreateDirectory(RunTempFolder);
        return Path.Combine(RunTempFolder, Guid.NewGuid().ToString("N") + ".tmp");
    }

    private static void DeleteEarlierTempFolders()
    {
        try
        {
            if (!Directory.Exists(TempRoot))
                return;
            foreach (var dir in Directory.EnumerateDirectories(TempRoot))
            {
                if (string.Equals(dir, RunTempFolder, StringComparison.OrdinalIgnoreCase))
                    continue;
                try
                {
                    Directory.Delete(dir, recursive: true);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // Another goCORA window still using it (Windows): tried again next start.
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Raised whenever folder metadata (counts/unread) may have changed.</summary>
    public event EventHandler? FoldersChanged;

    public event EventHandler<string>? FolderNamesListed;

    private void OnFoldersChanged() => FoldersChanged?.Invoke(this, EventArgs.Empty);

    public event EventHandler? CurrentAccountChanged;

    public event EventHandler? AccountsChanged;

    public MailAccount? CurrentAccount
    {
        get => _currentAccount;
        private set
        {
            if (ReferenceEquals(_currentAccount, value))
                return;
            _currentAccount = value;
            CurrentAccountChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public IReadOnlyList<MailAccount> Accounts => _accounts;

    public bool IsSignedIn => CurrentAccount is not null;

    /// <summary>Stable key used to scope locally-cached POP3 data to this account.</summary>
    private static string AccountKey(MailAccount account) =>
        account.EmailAddress.Trim().ToLowerInvariant();

    public async Task SignInAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        // Validate incoming and outgoing servers independently so that a failure on one
        // does not prevent us from also reporting a failure on the other.
        Exception? incomingError = null;
        Exception? outgoingError = null;

        try
        {
            if (account.IsPop3)
            {
                using var pop3 = await ConnectPop3Async(account, cancellationToken).ConfigureAwait(false);
                await pop3.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
                await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            incomingError = ex;
        }

        try
        {
            using var smtp = await ConnectSmtpAsync(account, cancellationToken).ConfigureAwait(false);
            await smtp.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            outgoingError = ex;
        }

        if (incomingError is not null || outgoingError is not null)
        {
            // Gmail rejects a plain password on both IMAP and SMTP for the same underlying
            // reason; avoid showing the same "needs an App Password" explanation twice.
            if (incomingError is InvalidOperationException incomingIoe &&
                outgoingError is InvalidOperationException outgoingIoe &&
                incomingIoe.Message == outgoingIoe.Message)
            {
                throw new MailSignInException(incomingIoe.Message, true, true, incomingError, outgoingError);
            }

            var incomingLabel = account.IsPop3 ? "POP3" : "IMAP";
            var parts = new List<string>();
            if (incomingError is not null)
                parts.Add($"{incomingLabel} (incoming) failed: {incomingError.Message}");
            if (outgoingError is not null)
                parts.Add($"SMTP (outgoing) failed: {outgoingError.Message}");

            throw new MailSignInException(
                string.Join(" | ", parts),
                incomingError is not null,
                outgoingError is not null,
                incomingError,
                outgoingError);
        }

        // Replace existing entry for the same address or add new.
        var existing = _accounts.FindIndex(
            a => string.Equals(a.EmailAddress, account.EmailAddress, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
            _accounts[existing] = account;
        else
            _accounts.Add(account);

        CurrentAccount = account;
        ListFoldersAheadIfNeeded(account);
    }

    // A mail account on this device whose folders were never listed here (added by sync, on the
    // Accounts page, or at start-up after a restore) gets them listed in the background, so the side
    // menu shows them at once instead of "Loading folders…" when the account is first opened
    // (Joe 2026-11-29). Up to 4 accounts at the same time, each on its own connection (usually to
    // different servers), after the touch pause; an account already listed (its folders are saved)
    // costs nothing, so start-up doesn't list every account again. Skipped until the account can
    // sign in: a synced password account whose password hasn't arrived yet (called again when it
    // does), or a Microsoft account not signed in on this device. Failures are only logged: the
    // menu still lists the folders when the account is opened.
    private readonly SemaphoreSlim _firstListingGate = new(4, 4);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _listingAhead = new(StringComparer.OrdinalIgnoreCase);

    public void ListFoldersAheadIfNeeded(MailAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (account.IsOAuth ? string.IsNullOrEmpty(account.RefreshToken) : string.IsNullOrEmpty(account.Password))
            return;
        var key = AccountKey(account);
        if (!_listingAhead.TryAdd(key, 0))
            return;   // already queued or running
        _ = Task.Run(async () =>
        {
            await _firstListingGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await WaitForQuietAsync().ConfigureAwait(false);
                if (!_accounts.Contains(account) || (await GetCachedFoldersAsync(account).ConfigureAwait(false)).Count > 0)
                    return;
                var folders = await GetFoldersAsync(account).ConfigureAwait(false);
                System.Diagnostics.Debug.WriteLine($"[Folders] {AccountKey(account)} is new here: {folders.Count} folders listed ahead");
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Folders] listing ahead for {AccountKey(account)} failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _firstListingGate.Release();
                _listingAhead.TryRemove(key, out _);
            }
        });
    }

    public Task<int> MoveSavedMailIntoFilesAsync(Func<Task>? waitForQuiet = null, CancellationToken cancellationToken = default)
    {
        // All saved mail (design step 6): backups carry the text either way — the per-account and
        // online backups put it in their exported mail file, the full backup takes mail_bodies along.
        return _syncStore.MoveBodiesIntoFilesAsync((_, _) => true, waitForQuiet, cancellationToken);
    }

    public async Task ChangePasswordAsync(MailAccount account, string newPassword, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        ArgumentNullException.ThrowIfNull(newPassword);
        if (account.IsOAuth)
            throw new InvalidOperationException("This account signs in with its provider, not a password.");

        // Tried on the account itself so background work picks it up at once when it's accepted;
        // put back when it isn't. The same refused password again isn't sent (see AuthenticateAsync).
        var previous = account.Password;
        account.Password = newPassword;
        try
        {
            if (account.IsPop3)
            {
                using var pop3 = await ConnectPop3Async(account, cancellationToken).ConfigureAwait(false);
                await pop3.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
                await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            }
        }
        catch
        {
            account.Password = previous;
            throw;
        }
        ListFoldersAheadIfNeeded(account);   // a password that works at last: its folders, if never listed
    }

    public async Task<bool> RefreshSignInTokenAsync(MailAccount account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (!account.IsOAuth)
            return false;
        var before = (account.AccessToken, account.RefreshToken);
        await EnsureAccessTokenAsync(account, cancellationToken).ConfigureAwait(false);
        return before != (account.AccessToken, account.RefreshToken);
    }

    public void AddAccount(MailAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (_accounts.Any(a => string.Equals(a.EmailAddress, account.EmailAddress, StringComparison.OrdinalIgnoreCase)))
            return; // already registered
        _accounts.Add(account);
        CurrentAccount ??= account;
        AccountsChanged?.Invoke(this, EventArgs.Empty);
        ListFoldersAheadIfNeeded(account);
    }

    public void AddAccount(MailAccount account, int position)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (_accounts.Any(a => string.Equals(a.EmailAddress, account.EmailAddress, StringComparison.OrdinalIgnoreCase)))
            return; // already registered
        _accounts.Insert(Math.Clamp(position, 0, _accounts.Count), account);
        CurrentAccount ??= account;
        AccountsChanged?.Invoke(this, EventArgs.Empty);
        ListFoldersAheadIfNeeded(account);
    }

    public void SignOut()
    {
        if (CurrentAccount is null)
            return;
        RemoveAccount(CurrentAccount);
    }

    public void SwitchAccount(MailAccount account)
    {
        if (!_accounts.Contains(account))
            throw new InvalidOperationException("Account is not in the signed-in list.");
        CurrentAccount = account;
    }

    public void RemoveAccount(MailAccount account)
    {
        _accounts.Remove(account);
        if (CurrentAccount == account)
            CurrentAccount = _accounts.Count > 0 ? _accounts[0] : null;
        AccountsChanged?.Invoke(this, EventArgs.Empty);
    }

    public void DeactivateAccount(MailAccount account)
    {
        if (ReferenceEquals(CurrentAccount, account))
            CurrentAccount = null;
    }

    public Task<IReadOnlyList<MailFolderInfo>> GetCachedFoldersAsync(
        CancellationToken cancellationToken = default) =>
        GetCachedFoldersAsync(RequireAccount(), cancellationToken);

    public async Task<IReadOnlyList<MailFolderInfo>> GetCachedFoldersAsync(
        MailAccount account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        var accountKey = AccountKey(account);
        return await _syncStore.GetCachedFoldersAsync(accountKey, cancellationToken).ConfigureAwait(false);
    }

    public Task<IReadOnlyList<MailFolderInfo>> GetFoldersAsync(
        CancellationToken cancellationToken = default) =>
        GetFoldersAsync(RequireAccount(), cancellationToken);

    /// <summary>
    /// The server's junk/spam folder from the folders already listed (<paramref name="topLevel"/>
    /// under the personal namespace, <paramref name="nested"/> inside containers such as
    /// "[Gmail]") plus the server's special-use Junk folder, if it has one. See
    /// <see cref="JunkFolderDetection"/> for the rules.
    /// </summary>
    private static IMailFolder? PickJunkFolder(
        IEnumerable<IMailFolder> topLevel, IEnumerable<IMailFolder> nested, IMailFolder? special)
    {
        var byName = new Dictionary<string, (IMailFolder Folder, JunkCandidate Candidate)>(StringComparer.OrdinalIgnoreCase);

        void Add(IMailFolder folder, bool isTopLevel, bool flagged)
        {
            // The Inbox is never junk, and folders that can't be opened (e.g. "[Gmail]" itself) can't hold mail.
            if (folder.FullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase)
                || (folder.Attributes & (FolderAttributes.NoSelect | FolderAttributes.NonExistent)) != 0)
                return;

            flagged |= (folder.Attributes & FolderAttributes.Junk) != 0;
            if (byName.TryGetValue(folder.FullName, out var existing))
            {
                // Same folder seen twice (e.g. listed, and returned by the special-use lookup): keep the stronger facts.
                flagged |= existing.Candidate.HasJunkFlag;
                isTopLevel |= existing.Candidate.IsTopLevel;
            }

            byName[folder.FullName] = (folder, new JunkCandidate(folder.FullName, folder.Name, flagged, isTopLevel));
        }

        foreach (var folder in topLevel)
            Add(folder, isTopLevel: true, flagged: false);
        foreach (var folder in nested)
            Add(folder, isTopLevel: false, flagged: false);
        if (special is not null)
            Add(special, isTopLevel: false, flagged: true);

        var picked = JunkFolderDetection.Pick(byName.Values.Select(v => v.Candidate));
        return picked is null ? null : byName[picked.FullName].Folder;
    }

    /// <summary>
    /// The server's deleted-items folder: the one flagged SPECIAL-USE \Trash, else a top-level folder
    /// with a usual name (<see cref="TrashFolderNames"/>). Null when there is none.
    /// </summary>
    private static async Task<IMailFolder?> FindTrashFolderAsync(ImapClient imap, CancellationToken cancellationToken)
    {
        try
        {
            var special = imap.GetFolder(SpecialFolder.Trash);
            if (special is not null)
                return special;
        }
        catch (Exception ex)
        {
            // Servers without SPECIAL-USE (or XLIST) can't answer; the name list takes over.
            System.Diagnostics.Debug.WriteLine($"[Folders] no special-use Trash folder: {ex.Message}");
        }
        var personal = imap.GetFolder(imap.PersonalNamespaces[0]);
        var topLevel = await personal.GetSubfoldersAsync(false, cancellationToken).ConfigureAwait(false);
        return topLevel.FirstOrDefault(f => TrashFolderNames.IsTrashName(f.Name));
    }

    /// <summary>
    /// Deletes messages from an open IMAP folder (Joe 2026-12-01): moved to the server's deleted-items
    /// folder, like other mail apps and webmail; permanent (\Deleted + EXPUNGE) only for messages
    /// already in that folder, or when the server has none.
    /// </summary>
    private static async Task DeleteOrMoveToTrashAsync(ImapClient imap, IMailFolder folder, IList<UniqueId> uids, CancellationToken cancellationToken)
    {
        var trash = await FindTrashFolderAsync(imap, cancellationToken).ConfigureAwait(false);
        if (trash is not null && !trash.FullName.Equals(folder.FullName, StringComparison.OrdinalIgnoreCase))
        {
            await folder.MoveToAsync(uids, trash, cancellationToken).ConfigureAwait(false);
            return;
        }
        await folder.AddFlagsAsync(uids, MessageFlags.Deleted, true, cancellationToken).ConfigureAwait(false);
        await folder.ExpungeAsync(cancellationToken).ConfigureAwait(false);
    }

    private static IMailFolder? TryGetSpecialJunkFolder(ImapClient imap)
    {
        try
        {
            return imap.GetFolder(SpecialFolder.Junk);
        }
        catch (Exception ex)
        {
            // Servers without SPECIAL-USE (or XLIST) can't answer; the name list takes over.
            System.Diagnostics.Debug.WriteLine($"[Folders] no special-use Junk folder: {ex.Message}");
            return null;
        }
    }

    /// <summary>
    /// Finds the account's junk/spam folder on the server with a fresh listing (top level and one
    /// level inside containers such as "[Gmail]"). Null when the server has none.
    /// </summary>
    private static async Task<IMailFolder?> FindJunkFolderAsync(ImapClient imap, CancellationToken cancellationToken)
    {
        var personal = imap.GetFolder(imap.PersonalNamespaces[0]);
        var topLevel = await personal.GetSubfoldersAsync(false, cancellationToken).ConfigureAwait(false);

        var nested = new List<IMailFolder>();
        foreach (var container in topLevel.Where(f => (f.Attributes & FolderAttributes.HasNoChildren) == 0))
        {
            try
            {
                nested.AddRange(await container.GetSubfoldersAsync(false, cancellationToken).ConfigureAwait(false));
            }
            catch (Exception ex)
            {
                // A container we can't enumerate just contributes nothing.
                System.Diagnostics.Debug.WriteLine($"[Folders] could not list {container.FullName}: {ex.Message}");
            }
        }

        return PickJunkFolder(topLevel, nested, TryGetSpecialJunkFolder(imap));
    }

    // Per-account coalescing of live folder listings; see GetFoldersAsync.
    private sealed class FolderListState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long Requested;
        public long CompletedFor;
        public IReadOnlyList<MailFolderInfo>? Last;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, FolderListState> _folderListStates =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Lists the account's folders live from the server. A listing connects and checks every
    /// folder, and several parts of the app ask for it at once (the flyout and the mailbox both
    /// refresh on every FoldersChanged), so concurrent requests are coalesced: one listing runs
    /// at a time per account, and a request is answered by the first listing that started after
    /// it was made. Without this, each sync fired several overlapping listings, each on its own
    /// connection, which made Gmail slow down and then refuse sign-ins.
    /// </summary>
    public async Task<IReadOnlyList<MailFolderInfo>> GetFoldersAsync(
        MailAccount account, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);

        var state = _folderListStates.GetOrAdd(AccountKey(account), _ => new FolderListState());
        var myRequest = Interlocked.Increment(ref state.Requested);
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            // A listing that started after this request finished while we waited: it already covers us.
            if (state.Last is not null && Interlocked.Read(ref state.CompletedFor) >= myRequest)
                return state.Last;

            var coversUpTo = Interlocked.Read(ref state.Requested);
            var started = System.Diagnostics.Stopwatch.StartNew();
            var result = await ListFoldersCoreAsync(account, cancellationToken).ConfigureAwait(false);
            System.Diagnostics.Debug.WriteLine($"[Folders] live listing for {AccountKey(account)}: {result.Count} folders in {started.ElapsedMilliseconds} ms");
            state.Last = result;
            Interlocked.Exchange(ref state.CompletedFor, coversUpTo);
            return result;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task<IReadOnlyList<MailFolderInfo>> ListFoldersCoreAsync(
        MailAccount account, CancellationToken cancellationToken)
    {

        if (account.IsPop3)
        {
            var accountKey = AccountKey(account);

            // Only the Inbox's total comes from the server; every other POP3 folder is local. So a
            // server that can't be reached (no connection, wrong or missing password on this device)
            // no longer fails the whole list: the Inbox total then counts the messages kept here.
            // It used to throw, and the menu showed no folders at all for the account (26 Nov, iPhone).
            int? serverCount = null;
            try
            {
                using var pop3 = await ConnectPop3Async(account, cancellationToken).ConfigureAwait(false);
                serverCount = await pop3.GetMessageCountAsync(cancellationToken).ConfigureAwait(false);
                await pop3.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            }
            // A connection timeout surfaces as a cancellation too (iPhone, 26 Nov): only a cancellation
            // asked for by the caller is passed on.
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                System.Diagnostics.Debug.WriteLine($"[Folders] POP3 {accountKey}: server not reached ({ex.GetType().Name}: {ex.Message}); listing the local folders");
            }

            var junkSummaries = await _syncStore.GetCachedSummariesAsync(accountKey, "Junk", cancellationToken)
                .ConfigureAwait(false);
            var sentSummaries = await _syncStore.GetCachedSummariesAsync(accountKey, SentFolderName, cancellationToken)
                .ConfigureAwait(false);
            var trashSummaries = await _syncStore.GetCachedSummariesAsync(accountKey, TrashFolderName, cancellationToken)
                .ConfigureAwait(false);

            // Read cached summaries for POP3 so we can report a meaningful "Unread" count
            // (POP3 has no server-side read flag). Use the server's total message count
            // for the folder Total but compute Unread from the cached IsRead values.
            var cachedInbox = await _syncStore.GetCachedSummariesAsync(accountKey, "INBOX", cancellationToken).ConfigureAwait(false);
            var pop3Result = new List<MailFolderInfo>
            {
                new() { FullName = "INBOX", Name = "Inbox", Total = serverCount ?? cachedInbox.Count, Unread = cachedInbox.Count(s => !s.IsRead) },
                new()
                {
                    FullName = SentFolderName,
                    Name = SentFolderName,
                    Total = sentSummaries.Count,
                    Unread = 0,
                },
                new()
                {
                    FullName = "Junk",
                    Name = "Junk",
                    Total = junkSummaries.Count,
                    Unread = junkSummaries.Count(s => !s.IsRead),
                    IsJunk = true,
                },
                new()
                {
                    FullName = TrashFolderName,
                    Name = TrashFolderName,
                    Total = trashSummaries.Count,
                    Unread = trashSummaries.Count(s => !s.IsRead),
                },
            };

            // User-created, client-only folders (no server counterpart for POP3).
            var customFolders = await _syncStore.GetCustomFoldersAsync(accountKey, cancellationToken).ConfigureAwait(false);
            foreach (var customFolder in customFolders)
            {
                var customSummaries = await _syncStore.GetCachedSummariesAsync(accountKey, customFolder, cancellationToken)
                    .ConfigureAwait(false);
                pop3Result.Add(new MailFolderInfo
                {
                    FullName = customFolder,
                    Name = customFolder,
                    Total = customSummaries.Count,
                    Unread = customSummaries.Count(s => !s.IsRead),
                });
            }

            await _syncStore.UpsertFoldersAsync(accountKey, pop3Result, cancellationToken).ConfigureAwait(false);
            return pop3Result;
        }

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);

        var result = new List<MailFolderInfo>();
        var personal = imap.GetFolder(imap.PersonalNamespaces[0]);
        // Servers with LIST-STATUS (RFC 5819) send every folder's counts with the listing itself: one
        // round trip instead of one STATUS per folder (Joe 2026-11-29: Gmail's 23 folders took
        // 8-11 s). Without it the listing is asked for names only, as before, so the names can be
        // saved first and the counts follow one folder at a time.
        var listStatus = imap.Capabilities.HasFlag(ImapCapabilities.ListStatus);
        var countsWithListing = new Dictionary<string, (int Total, int Unread)>(StringComparer.OrdinalIgnoreCase);
        async Task<IList<IMailFolder>> ListAsync(IMailFolder parent)
        {
            if (!listStatus)
                return await parent.GetSubfoldersAsync(false, cancellationToken).ConfigureAwait(false);
            var listed = await parent.GetSubfoldersAsync(StatusItems.Count | StatusItems.Unread, false, cancellationToken)
                .ConfigureAwait(false);
            foreach (var f in listed)
            {
                if ((f.Attributes & (FolderAttributes.NonExistent | FolderAttributes.NoSelect)) == 0)
                    countsWithListing[f.FullName] = (f.Count, f.Unread);
            }
            return listed;
        }
        var folders = await ListAsync(personal).ConfigureAwait(false);

        // Ensure the Inbox is present and listed first.
        var ordered = new List<IMailFolder> { imap.Inbox };
        ordered.AddRange(folders.Where(f => !f.FullName.Equals(imap.Inbox.FullName, StringComparison.OrdinalIgnoreCase)));

        // Providers such as Gmail keep their system folders under a non-selectable container
        // ("[Gmail]"), which the non-recursive listing above never descends into. Look inside
        // such containers for the server's own Sent folder (the \Sent special-use flag, so
        // localized names work) and list it too. It syncs like any other IMAP folder; the local
        // virtual "Sent" folder appended below is unaffected.
        // Folders flagged \Sent by the server win; the name guess is only a fallback for servers that
        // don't send the flag, so a stray "Sent Items" label can't be listed next to the real one.
        var flaggedSent = new List<IMailFolder>();
        var namedSent = new List<IMailFolder>();
        var containerChildren = new List<IMailFolder>();
        foreach (var container in folders.Where(f => (f.Attributes & FolderAttributes.HasNoChildren) == 0))
        {
            try
            {
                var children = await ListAsync(container).ConfigureAwait(false);
                foreach (var child in children)
                {
                    System.Diagnostics.Debug.WriteLine($"[Folders] {container.FullName} / {child.FullName} attrs={child.Attributes}");
                    containerChildren.Add(child);
                    if (ordered.Any(o => o.FullName.Equals(child.FullName, StringComparison.OrdinalIgnoreCase)))
                        continue;
                    if ((child.Attributes & FolderAttributes.Sent) != 0)
                        flaggedSent.Add(child);
                    else if (child.Name.Equals("Sent Mail", StringComparison.OrdinalIgnoreCase)
                             || child.Name.Equals("Sent Items", StringComparison.OrdinalIgnoreCase))
                        namedSent.Add(child);
                }
            }
            catch (Exception ex)
            {
                // A container we can't enumerate just contributes nothing.
                System.Diagnostics.Debug.WriteLine($"[Folders] could not list {container.FullName}: {ex.Message}");
            }
        }

        var serverSentFound = flaggedSent.Count > 0 || namedSent.Count > 0;
        ordered.AddRange(flaggedSent.Count > 0 ? flaggedSent : namedSent.Take(1));

        // Second try: ask the server for its Sent special-use folder directly.
        if (!serverSentFound)
        {
            try
            {
                var special = imap.GetFolder(SpecialFolder.Sent);
                if (special is not null
                    && !ordered.Any(o => o.FullName.Equals(special.FullName, StringComparison.OrdinalIgnoreCase)))
                    ordered.Add(special);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[Folders] no special-use Sent folder: {ex.Message}");
            }
        }

        // The server's junk/spam folder, wherever it lives (including inside a container such as
        // "[Gmail]"), listed so it can be opened and used as the target of "Send to junk".
        var junkFolder = PickJunkFolder(folders, containerChildren, TryGetSpecialJunkFolder(imap));
        if (junkFolder is not null
            && !ordered.Any(o => o.FullName.Equals(junkFolder.FullName, StringComparison.OrdinalIgnoreCase)))
            ordered.Add(junkFolder);

        // Names first (Joe 2026-11-29): an account with no saved folder list gets its folder names
        // saved now, right after the listing itself, so the side menu can show them while the counts
        // below come one folder at a time (Gmail: 23 round trips, 8-11 s). The full list with counts
        // replaces them at the end.
        var namesKey = AccountKey(account);
        if ((await _syncStore.GetCachedFoldersAsync(namesKey, cancellationToken).ConfigureAwait(false)).Count == 0)
        {
            var names = ordered
                .Where(f => (f.Attributes & (FolderAttributes.NonExistent | FolderAttributes.NoSelect)) == 0
                            && !f.Name.Equals(SentFolderName, StringComparison.OrdinalIgnoreCase))
                .Select(f => new MailFolderInfo
                {
                    FullName = f.FullName,
                    Name = f.Name,
                    IsJunk = junkFolder is not null && f.FullName.Equals(junkFolder.FullName, StringComparison.OrdinalIgnoreCase),
                })
                .ToList();
            names.Add(new MailFolderInfo { FullName = SentFolderName, Name = SentFolderName });
            await _syncStore.UpsertFoldersAsync(namesKey, names, cancellationToken).ConfigureAwait(false);
            System.Diagnostics.Debug.WriteLine($"[Folders] {namesKey}: {names.Count} folder names saved first, counts to follow");
            FolderNamesListed?.Invoke(this, namesKey);
        }

        foreach (var folder in ordered)
        {
            if ((folder.Attributes & FolderAttributes.NonExistent) != 0)
                continue;
            // Skip any server-side folder literally named "Sent" to avoid a duplicate entry
            // alongside the always-present local virtual Sent folder appended below.
            if (folder.Name.Equals(SentFolderName, StringComparison.OrdinalIgnoreCase))
                continue;
            try
            {
                // Counts that came with the listing (LIST-STATUS); otherwise STATUS gives them in one
                // round trip, without selecting the folder (an open + close costs two, and makes the
                // server prepare the whole folder).
                if (!countsWithListing.TryGetValue(folder.FullName, out var counts))
                {
                    await folder.StatusAsync(StatusItems.Count | StatusItems.Unread, cancellationToken).ConfigureAwait(false);
                    counts = (folder.Count, folder.Unread);
                }
                result.Add(new MailFolderInfo
                {
                    FullName = folder.FullName,
                    Name = folder.Name,
                    Total = counts.Total,
                    Unread = counts.Unread,
                    IsJunk = junkFolder is not null
                        && folder.FullName.Equals(junkFolder.FullName, StringComparison.OrdinalIgnoreCase),
                });
            }
            catch (Exception ex)
            {
                // Skip folders that cannot be opened (e.g. \Noselect).
                System.Diagnostics.Debug.WriteLine($"[Folders] skipped {folder.FullName}: {ex.Message}");
            }
        }

        System.Diagnostics.Debug.WriteLine(listStatus
            ? $"[Folders] {namesKey}: counts for {countsWithListing.Count} folders came with the listing (LIST-STATUS)"
            : $"[Folders] {namesKey}: the server has no LIST-STATUS, counts asked one folder at a time");
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        // The IMAP server's own Sent-mail folder (name varies by provider and is often not
        // populated at all unless the client explicitly appends sent copies there) is not
        // used; instead, always surface the locally-cached virtual Sent folder so sent mail
        // is reliably visible regardless of provider.
        var imapAccountKey = AccountKey(account);
        var imapSentSummaries = await _syncStore.GetCachedSummariesAsync(imapAccountKey, SentFolderName, cancellationToken)
            .ConfigureAwait(false);
        result.Add(new MailFolderInfo
        {
            FullName = SentFolderName,
            Name = SentFolderName,
            Total = imapSentSummaries.Count,
            Unread = 0,
        });

        // Mail kept from when the account was POP3 (SettlePop3LeftoversAsync): listed while it has any.
        var keptSummaries = await _syncStore.GetCachedSummariesAsync(imapAccountKey, KeptFromPop3FolderName, cancellationToken)
            .ConfigureAwait(false);
        if (keptSummaries.Count > 0)
        {
            result.Add(new MailFolderInfo
            {
                FullName = KeptFromPop3FolderName,
                Name = KeptFromPop3FolderName,
                Total = keptSummaries.Count,
                Unread = keptSummaries.Count(s => !s.IsRead),
            });
        }

        await _syncStore.UpsertFoldersAsync(imapAccountKey, result, cancellationToken).ConfigureAwait(false);

        return result;
    }

    public async Task CreateFolderAsync(string name, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(name))
            throw new ArgumentException("Folder name must not be empty.", nameof(name));

        var trimmedName = name.Trim();
        var account = RequireAccount();

        if (IsReservedFolderName(trimmedName))
            throw new InvalidOperationException("A folder with this name already exists.");

        if (account.IsPop3)
        {
            var accountKey = AccountKey(account);
            var existing = await _syncStore.GetCustomFoldersAsync(accountKey, cancellationToken).ConfigureAwait(false);
            if (existing.Any(f => f.Equals(trimmedName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A folder with this name already exists.");

            await _syncStore.AddCustomFolderAsync(accountKey, trimmedName, cancellationToken).ConfigureAwait(false);
            OnFoldersChanged();
            return;
        }

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
        var personal = imap.GetFolder(imap.PersonalNamespaces[0]);
        await personal.CreateAsync(trimmedName, isMessageFolder: true, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        OnFoldersChanged();
    }

    public async Task DeleteFolderAsync(string folderFullName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folderFullName))
            throw new ArgumentException("Folder full name must not be empty.", nameof(folderFullName));

        var account = RequireAccount();

        // From POP3 goes away with its mail (device-only mail the user decided to let go).
        if (string.Equals(folderFullName, KeptFromPop3FolderName, StringComparison.OrdinalIgnoreCase))
        {
            var keptKey = AccountKey(account);
            foreach (var summary in await _syncStore.GetCachedSummariesAsync(keptKey, folderFullName, cancellationToken).ConfigureAwait(false))
                await _syncStore.DeleteAsync(keptKey, folderFullName, summary.Uidl, cancellationToken).ConfigureAwait(false);
            OnFoldersChanged();
            return;
        }

        if (IsReservedFolderName(folderFullName))
            throw new NotSupportedException("This folder is required by the app and cannot be deleted.");

        if (account.IsPop3)
        {
            var accountKey = AccountKey(account);

            // Relocate any cached messages still filed under this custom folder to Trash
            // first, so deleting the folder never silently loses locally-cached mail.
            var summaries = await _syncStore.GetCachedSummariesAsync(accountKey, folderFullName, cancellationToken)
                .ConfigureAwait(false);
            foreach (var summary in summaries)
                await _syncStore.MoveLocalMessageAsync(accountKey, folderFullName, TrashFolderName, summary.Uidl, cancellationToken)
                    .ConfigureAwait(false);

            await _syncStore.RemoveCustomFolderAsync(accountKey, folderFullName, cancellationToken).ConfigureAwait(false);
            OnFoldersChanged();
            return;
        }

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
        await ThrowIfServerJunkFolderAsync(imap, folderFullName, "deleted", cancellationToken).ConfigureAwait(false);
        var folder = await imap.GetFolderAsync(folderFullName, cancellationToken).ConfigureAwait(false);
        if (folder.IsOpen)
            await folder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await folder.DeleteAsync(cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        OnFoldersChanged();
    }

    public async Task RenameFolderAsync(string folderFullName, string newName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(folderFullName))
            throw new ArgumentException("Folder full name must not be empty.", nameof(folderFullName));
        if (string.IsNullOrWhiteSpace(newName))
            throw new ArgumentException("New folder name must not be empty.", nameof(newName));

        var trimmedName = newName.Trim();
        var account = RequireAccount();

        if (IsReservedFolderName(folderFullName))
            throw new NotSupportedException("This folder is required by the app and cannot be renamed.");
        if (IsReservedFolderName(trimmedName))
            throw new InvalidOperationException("A folder with this name already exists.");

        if (string.Equals(folderFullName, trimmedName, StringComparison.Ordinal))
            return;

        if (account.IsPop3)
        {
            var accountKey = AccountKey(account);
            var existing = await _syncStore.GetCustomFoldersAsync(accountKey, cancellationToken).ConfigureAwait(false);
            if (!existing.Any(f => f.Equals(folderFullName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("Folder not found.");
            if (existing.Any(f => f.Equals(trimmedName, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidOperationException("A folder with this name already exists.");

            await _syncStore.RenameCustomFolderAsync(accountKey, folderFullName, trimmedName, cancellationToken)
                .ConfigureAwait(false);
            OnFoldersChanged();
            return;
        }

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
        await ThrowIfServerJunkFolderAsync(imap, folderFullName, "renamed", cancellationToken).ConfigureAwait(false);
        var folder = await imap.GetFolderAsync(folderFullName, cancellationToken).ConfigureAwait(false);
        var parent = folder.ParentFolder ?? imap.GetFolder(imap.PersonalNamespaces[0]);
        if (folder.IsOpen)
            await folder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await folder.RenameAsync(parent, trimmedName, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        OnFoldersChanged();
    }

    /// <summary>
    /// The server's junk folder is as much a folder the app relies on ("Send to junk", auto-junk)
    /// as Inbox or Trash, whatever it is called, so it may not be renamed or deleted from the app.
    /// </summary>
    private static async Task ThrowIfServerJunkFolderAsync(
        ImapClient imap, string folderFullName, string action, CancellationToken cancellationToken)
    {
        var junk = await FindJunkFolderAsync(imap, cancellationToken).ConfigureAwait(false);
        if (junk is not null && junk.FullName.Equals(folderFullName, StringComparison.OrdinalIgnoreCase))
        {
            await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            throw new NotSupportedException($"This folder is required by the app and cannot be {action}.");
        }
    }

    /// <summary>
    /// True for folder names that are reserved by the app (the always-present virtual/system
    /// folders) and so may not be used for a new custom folder or targeted for deletion.
    /// </summary>
    private static bool IsReservedFolderName(string folderFullName) =>
        folderFullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ||
        folderFullName.Equals(SentFolderName, StringComparison.OrdinalIgnoreCase) ||
        folderFullName.Equals(KeptFromPop3FolderName, StringComparison.OrdinalIgnoreCase) ||
        folderFullName.Equals(TrashFolderName, StringComparison.OrdinalIgnoreCase) ||
        folderFullName.Equals("Junk", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<EmailSummary>> GetMessagesAsync(
        string folderFullName, int take = 50, int skip = 0, CancellationToken cancellationToken = default)
    {
        var account = RequireAccount();

        // Both POP3 and IMAP mailbox reads come from the local cache; use SyncFolderAsync
        // to refresh it from the server (there is no server round-trip here). This also
        // serves the local-only virtual "Junk" folder for POP3 accounts when requested.
        var cacheFolder = string.IsNullOrWhiteSpace(folderFullName) ? "INBOX" : folderFullName;
        var accountKey = AccountKey(account);

        // POP3 uids are locally-assigned (see SyncFolderAsync) and can end up duplicated
        // within a folder from before uids were reserved uniquely. Repair any such
        // collisions before reading so callers that key off Uid (e.g. building a
        // Dictionary<uint, ...>) never throw on a duplicate key. Never do this for IMAP,
        // whose uids are the server's own stable identifiers and must not be reassigned.
        if (account.IsPop3)
        {
            await _syncStore.RepairDuplicateUidsAsync(accountKey, cacheFolder, cancellationToken)
                .ConfigureAwait(false);
        }

        var readStarted = System.Diagnostics.Stopwatch.StartNew();
        // Only the page shown, from the sort-key index (Joe 2026-11-28: 2,050 rows were read for 50).
        var page = await _syncStore.GetCachedPageAsync(accountKey, cacheFolder, skip, take, cancellationToken)
            .ConfigureAwait(false);
        // The database part of a list load, apart from the wait for the screen (Joe 2026-11-28).
        System.Diagnostics.Debug.WriteLine($"[MailCache] {cacheFolder}: {page.Count} rows read in {readStarted.ElapsedMilliseconds} ms");

            // Before returning, attach any known avatar URLs from the trusted-image store or
            // leave AvatarUrl empty (UI falls back to initials). The MailSyncDatabase stores
            // only the header summary fields; avatar resolution happens here when building
            // EmailSummary objects to avoid scattering contact-photo logic higher in the app.
            var list = page
            .Select(s => new EmailSummary
            {
                Uid = s.Uid,
                FolderName = cacheFolder,
                From = s.From,
                Subject = s.Subject,
                Date = s.Date,
                IsRead = s.IsRead,
                HasAttachments = s.HasAttachments,
                IsImportant = s.IsImportant,
            })
            .ToList();

            // goCORA's own Sent folder: a list row names who it went to, not this account.
            if (string.Equals(cacheFolder, SentFolderName, StringComparison.OrdinalIgnoreCase))
            {
                for (var i = 0; i < page.Count; i++)
                {
                    if (!string.IsNullOrEmpty(page[i].To))
                    {
                        list[i].To = page[i].To;   // stored with the summary since 2026-11-27
                        continue;
                    }
                    var body = await _syncStore.GetBodyAsync(accountKey, cacheFolder, page[i].Uidl, cancellationToken).ConfigureAwait(false);
                    list[i].To = body?.To ?? string.Empty;
                }
            }

            // Resolve avatars: local contact photos only (app-level ContactDatabase), else initials.
            // Avoid heavy network calls here; callers may update AvatarUrl later. For now, only
            // consult the trusted-image sender store to decide whether to allow message-level
            // remote images (not used as avatar source) and leave AvatarUrl empty. The Contact
            // database lookup is done from the app layer (MailboxPage) to preserve
            // separation of concerns and keep Core project free of UI/data-layer service deps.

            return list;
    }

    public async Task<int> GetMessageCountAsync(
        string folderFullName, CancellationToken cancellationToken = default)
    {
        var account = RequireAccount();
        var cacheFolder = string.IsNullOrWhiteSpace(folderFullName) ? "INBOX" : folderFullName;
        var accountKey = AccountKey(account);

        // Counted, not read: this runs after every load and sync (Joe 2026-11-28).
        return await _syncStore.CountCachedAsync(accountKey, cacheFolder, cancellationToken)
            .ConfigureAwait(false);
    }

    // Per account+folder coalescing of syncs; see SyncFolderAsync.
    private sealed class FolderSyncState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);
        public long Requested;
        public long CompletedFor;
        public bool LastResult;
    }

    // Per account+folder: messages on the server not downloaded yet after the last sync (see
    // GetServerOnlyCount). In memory only: unknown (0) until the folder's first sync this session.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _serverOnlyCounts =
        new(StringComparer.OrdinalIgnoreCase);

    public int GetServerOnlyCount(string folderFullName)
    {
        var account = CurrentAccount;
        if (account is null || account.IsPop3)
            return 0;
        var folder = string.IsNullOrWhiteSpace(folderFullName) ? "INBOX" : folderFullName;
        return _serverOnlyCounts.TryGetValue($"{AccountKey(account)}|{folder}", out var count) ? count : 0;
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, FolderSyncState> _folderSyncStates =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Syncs one folder with the server. Only one sync of a given account+folder runs at a time:
    /// two overlapping syncs (e.g. the user leaves the Inbox and comes back while its first sync
    /// is still running) both saw the same new mail, one auto-junk moved it away, and the other
    /// then failed fetching it ("The IMAP server did not return the requested message"). A
    /// request is answered by the first sync that started after it was made.
    /// </summary>
    public async Task<bool> SyncFolderAsync(
        string folderFullName, CancellationToken cancellationToken = default)
    {
        // The Sent folder is local-only (synthesized in SaveSentCopyAsync), and so is From POP3;
        // there is no server-side counterpart to sync against.
        if (IsLocalFolderName(folderFullName))
            return false;

        var account = RequireAccount();
        // INBOX is one folder whatever its case ("Inbox" from the side menu, "INBOX" from the
        // start-up check): one sync at a time for it, not two at once (Joe 2026-11-28).
        var syncKey = folderFullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : folderFullName;
        var state = _folderSyncStates.GetOrAdd($"{AccountKey(account)}|{syncKey}", _ => new FolderSyncState());
        var myRequest = Interlocked.Increment(ref state.Requested);
        var waitClock = System.Diagnostics.Stopwatch.StartNew();
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        if (waitClock.ElapsedMilliseconds > 100)
            System.Diagnostics.Debug.WriteLine($"[Sync] {folderFullName}: waited {waitClock.ElapsedMilliseconds} ms for the sync before it");
        try
        {
            if (Interlocked.Read(ref state.CompletedFor) >= myRequest)
                return state.LastResult;

            var coversUpTo = Interlocked.Read(ref state.Requested);
            var result = await SyncFolderCoreAsync(account, folderFullName, cancellationToken).ConfigureAwait(false);
            state.LastResult = result;
            Interlocked.Exchange(ref state.CompletedFor, coversUpTo);
            return result;
        }
        finally
        {
            state.Gate.Release();
        }
    }

    public async Task<bool> ListOlderMailAsync(string folderFullName, CancellationToken cancellationToken = default)
    {
        if (IsLocalFolderName(folderFullName))
            return false;
        var account = RequireAccount();
        if (account.IsPop3)
            return false;   // POP3 downloads everything already

        // Same gate as SyncFolderAsync: one server conversation per folder at a time.
        var syncKey = folderFullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase) ? "INBOX" : folderFullName;
        var state = _folderSyncStates.GetOrAdd($"{AccountKey(account)}|{syncKey}", _ => new FolderSyncState());
        await state.Gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await SyncImapFolderAsync(account, folderFullName, cancellationToken, olderMail: true).ConfigureAwait(false);
        }
        finally
        {
            state.Gate.Release();
        }
    }

    private async Task<bool> SyncFolderCoreAsync(
        MailAccount account, string folderFullName, CancellationToken cancellationToken)
    {
        if (!account.IsPop3)
            return await SyncImapFolderAsync(account, folderFullName, cancellationToken).ConfigureAwait(false);

        const string pop3Folder = "INBOX";
        var accountKey = AccountKey(account);

        using var pop3 = await ConnectPop3Async(account, cancellationToken).ConfigureAwait(false);
        var count = await pop3.GetMessageCountAsync(cancellationToken).ConfigureAwait(false);

        // One-time (per sync, cheap no-op once fixed) repair of any uid collisions left over
        // from before uids were reserved uniquely instead of derived from a positional index.
        await _syncStore.RepairDuplicateUidsAsync(accountKey, pop3Folder, cancellationToken)
            .ConfigureAwait(false);

        // Diff the server's UIDL list against what we already have cached locally so we
        // only download new messages we have never seen before.
        var serverUidls = count > 0
            ? await GetMessageUidsResilientAsync(pop3, cancellationToken).ConfigureAwait(false)
            : [];
        var knownUidls = await _syncStore.GetKnownUidlsAsync(accountKey, pop3Folder, cancellationToken)
            .ConfigureAwait(false);

        // Only summaries actually present locally (not tombstoned deletions) are candidates
        // for orphan detection below — a message already moved to Trash should not be
        // re-evaluated every sync. Keep the full list (not just Uidls) so an already-known
        // message that just needs its body re-fetched (see missingBodyUidls below) keeps its
        // previously-assigned uid instead of getting a new one.
        var cachedSummaries = await _syncStore.GetCachedSummariesAsync(accountKey, pop3Folder, cancellationToken)
            .ConfigureAwait(false);
        var cachedSummaryUidls = cachedSummaries.Select(s => s.Uidl).ToHashSet();
        var cachedUidByUidl = cachedSummaries.ToDictionary(s => s.Uidl, s => s.Uid);

        // A UIDL can be "known" (have a summary) but still be missing its cached body,
        // e.g. if it was synced before body-caching existed or a prior sync was
        // interrupted between saving the summary and saving the body. Re-fetch those too
        // so message detail is never left permanently unable to load from the local cache.
        var missingBodyUidls = await _syncStore.GetUidlsMissingBodyAsync(accountKey, pop3Folder, cancellationToken)
            .ConfigureAwait(false);

        var newSummaries = new List<StoredMailSummary>();
        for (var i = 0; i < serverUidls.Count; i++)
        {
            var uidl = serverUidls[i];
            var isKnown = knownUidls.Contains(uidl);
            if (isKnown && !missingBodyUidls.Contains(uidl))
                continue;

            // Fetch the full message (not just headers) so the local db can fully serve
            // reads afterwards without ever reconnecting to the server.
            var mime = await pop3.GetMessageAsync(i, cancellationToken).ConfigureAwait(false);

            // POP3 has no persistent per-message id other than UIDL, and a message's
            // position on the server can shift between syncs (mail added/removed). Assigning
            // uid from the current positional index would risk a brand-new message colliding
            // with the frozen uid of an already-cached one at the same position in a later
            // sync. Reuse the existing uid for messages we already know about (just missing a
            // body), and reserve a fresh, guaranteed-unique one only for genuinely new mail.
            var uid = cachedUidByUidl.TryGetValue(uidl, out var existingUid)
                ? existingUid
                : await _syncStore.ReserveUidAsync(accountKey, pop3Folder, cancellationToken).ConfigureAwait(false);


            var attachments = mime.Attachments.OfType<MimePart>().ToList();
            var storedAttachments = new List<StoredMailAttachment>();
            var referenced = InlineImages.ReferencedContentIds(mime.HtmlBody);
            var inlineParts = InlinePartsOf(mime, referenced);
            for (var a = 0; a < attachments.Count + inlineParts.Count; a++)
            {
                // Attachments first, then the pictures inside the email (cid:), kept the same way but
                // shown in place (claude/plan-embedded-images.md).
                var inline = a >= attachments.Count;
                var part = inline ? inlineParts[a - attachments.Count] : attachments[a];
                var partSpecifier = inline ? $"inline-{a - attachments.Count}" : a.ToString();
                var contentId = InlineImages.IsWanted(part.ContentId, part.ContentType?.MimeType, referenced)
                    ? InlineImages.NormalizeContentId(part.ContentId)
                    : string.Empty;
                var fileName = part.FileName ?? (inline ? contentId : "attachment");

                await using var partStream = new MemoryStream();
                // A part without content (malformed mail) is kept as an empty attachment.
                if (part.Content is not null)
                    await part.Content.DecodeToAsync(partStream, cancellationToken).ConfigureAwait(false);
                partStream.Position = 0;

                var cachePath = await _syncStore.SaveAttachmentAsync(
                    accountKey, pop3Folder, uidl, partSpecifier, fileName, partStream, cancellationToken)
                    .ConfigureAwait(false);

                storedAttachments.Add(new StoredMailAttachment
                {
                    PartSpecifier = partSpecifier,
                    FileName = fileName,
                    ContentType = part.ContentType?.MimeType ?? "application/octet-stream",
                    Size = partStream.Length,
                    CachePath = cachePath,
                    ContentId = contentId,
                });
            }

            newSummaries.Add(new StoredMailSummary
            {
                Uidl = uidl,
                Uid = uid,
                From = mime.From?.ToString() ?? string.Empty,
                To = mime.To?.ToString() ?? string.Empty,
                Subject = mime.Subject ?? string.Empty,
                Date = mime.Date,
                IsRead = false,
                HasAttachments = storedAttachments.Any(x => x.ContentId.Length == 0),
                MessageId = mime.MessageId ?? string.Empty,
                InReplyTo = mime.InReplyTo ?? string.Empty,
                References = FormatReferences(mime),
            });

            await _syncStore.UpsertBodyAsync(accountKey, pop3Folder, uidl, new StoredMailBody
            {
                To = mime.To?.ToString() ?? string.Empty,
                TextBody = mime.TextBody,
                HtmlBody = mime.HtmlBody,
                Attachments = storedAttachments,
                InlinePartsChecked = true,
            }, cancellationToken, inOwnFile: true).ConfigureAwait(false);   // design step 6: backups carry it
        }

        if (newSummaries.Count > 0)
            await _syncStore.UpsertAsync(accountKey, pop3Folder, newSummaries, cancellationToken)
                .ConfigureAwait(false);

        // Auto-route newly-synced mail from blacklisted senders/domains straight to Junk.
        await AutoJunkBlacklistedAsync(accountKey, pop3Folder, newSummaries, cancellationToken)
            .ConfigureAwait(false);

        // Mail the server no longer has stays where it is (Joe 2026-11-04). On POP3 the copy here
        // is the user's mail, and goCORA can't tell why the server's copy went: a delete elsewhere,
        // or the provider's own clean-up. It just becomes local-only, so later syncs leave it alone.
        var localOnlyUidls = cachedSummaries.Where(s => s.IsLocalOnly).Select(s => s.Uidl).ToHashSet();
        var goneFromServer = FindStaleUidls(cachedSummaryUidls, serverUidls.ToHashSet(), localOnlyUidls);
        if (goneFromServer.Count > 0)
            await _syncStore.MarkLocalOnlyAsync(accountKey, pop3Folder, goneFromServer, cancellationToken).ConfigureAwait(false);

        await pop3.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        var pop3Changed = newSummaries.Count > 0;
        if (pop3Changed)
            OnFoldersChanged();

        return pop3Changed;
    }

    /// <summary>Messages still only on the server after a sync that needed <paramref name="needingFetch"/> and downloaded at most <paramref name="fetching"/> of them.</summary>
    internal static int ServerOnlyAfterSync(int needingFetch, int fetching) => Math.Max(0, needingFetch - fetching);

    // ---- IMAP: headers first, full copies in the background (claude/design-imap-headers-first.md) ----

    /// <summary>New messages one sync lists (headers only), newest first; "Load more" lists the next ones.</summary>
    internal const int MaxHeadersPerSync = 500;

    /// <summary>How many of a folder's newest messages are saved in full on the device (all with Keep all mail).</summary>
    internal const int NewestSavedInFull = 500;

    /// <summary>Attachments up to this size (decoded) are saved with the message; bigger ones download when opened.</summary>
    internal const long MaxSavedAttachmentBytes = 5L * 1024 * 1024;

    /// <summary>
    /// A message up to this size on the server is downloaded whole (every attachment in it is then
    /// at most about 5 MB decoded); a bigger one is saved part by part.
    /// </summary>
    internal const long WholeMessageMaxBytes = 7L * 1024 * 1024;

    private const int HeaderChunkSize = 100;

    /// <summary>
    /// A sync lists only this many new messages itself, so the list shows within a second or two
    /// (Joe 2026-11-28, Android: 500 at once kept him waiting); the rest of its
    /// <see cref="MaxHeadersPerSync"/> are listed by the background fill, before the full copies.
    /// </summary>
    internal const int FirstListing = 50;

    // Per account+folder: messages a sync left for the background fill to list (newest first).
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, List<UniqueId>> _headersToList =
        new(StringComparer.OrdinalIgnoreCase);

    private const MessageSummaryItems HeaderItems =
        MessageSummaryItems.UniqueId | MessageSummaryItems.Envelope | MessageSummaryItems.Flags |
        MessageSummaryItems.BodyStructure | MessageSummaryItems.References | MessageSummaryItems.InternalDate;

    public Func<string, bool>? KeepAllMailLookup { get; set; }

    public event EventHandler<MailDownloadStatus>? MailDownloadProgress;

    // Per account+folder: a background body fill is running or waiting.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, byte> _bodyFills =
        new(StringComparer.OrdinalIgnoreCase);

    // At most two body fills at a time over all accounts: each holds an IMAP connection, and
    // servers refuse too many (Keep all mail starts one per folder).
    private readonly SemaphoreSlim _bodyFillGate = new(2, 2);

    // Background downloads wait while the user scrolls or opens the menu (Joe 2026-11-28, Android:
    // their allocations kept the garbage collector, and with it the screen, busy).
    private long _backgroundPausedUntilTicks;

    /// <summary>
    /// How many of a folder's newest messages the background saves in full (the app sets 100 on
    /// phones, Joe 2026-11-28). Older ones download when opened; Keep all mail saves everything.
    /// </summary>
    public int SavedInFullCount { get; set; } = NewestSavedInFull;

    /// <summary>Set by the app: whether background saving may run now (phones: Wi-Fi only). Null: always.</summary>
    public Func<bool>? BackgroundDownloadsAllowed { get; set; }

    // "account|folder" on screen: only that folder's background saving runs (plus Keep all mail).
    private volatile string? _foregroundFolderKey;

    public void SetForegroundFolder(string? accountKey, string? folderFullName) =>
        _foregroundFolderKey = accountKey is null || folderFullName is null
            ? null
            : $"{accountKey.Trim().ToLowerInvariant()}|{folderFullName}";

    public void ResumeBackgroundDownloads() => Interlocked.Exchange(ref _backgroundPausedUntilTicks, 0);

    // A background fill keeps going only for the folder on screen (or with Keep all mail), and
    // its full copies only while the app allows (phones: Wi-Fi).
    private bool MayFill(MailAccount account, string key) =>
        KeepsAllMail(account)
        || string.Equals(_foregroundFolderKey, key, StringComparison.OrdinalIgnoreCase);

    private bool MaySaveBodies()
    {
        try
        {
            return BackgroundDownloadsAllowed?.Invoke() ?? true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>A short breath between background downloads, so they never run flat out.</summary>
    private static readonly TimeSpan BackgroundGap = TimeSpan.FromMilliseconds(60);

    public void PauseBackgroundDownloads(TimeSpan duration)
    {
        var until = DateTime.UtcNow.Add(duration).Ticks;
        if (until > Interlocked.Read(ref _backgroundPausedUntilTicks))
            Interlocked.Exchange(ref _backgroundPausedUntilTicks, until);
    }

    // Before each background step: wait out a pause, then the gap.
    private async Task WaitForQuietAsync()
    {
        while (DateTime.UtcNow.Ticks < Interlocked.Read(ref _backgroundPausedUntilTicks))
            await Task.Delay(250).ConfigureAwait(false);
        await Task.Delay(BackgroundGap).ConfigureAwait(false);
    }

    private bool KeepsAllMail(MailAccount account)
    {
        try
        {
            return KeepAllMailLookup?.Invoke(AccountKey(account)) == true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>A cached summary built from an IMAP listing (envelope + structure), before the message is downloaded.</summary>
    internal static StoredMailSummary SummaryFromHeaders(IMessageSummary item, MessageFlags flags)
    {
        var envelope = item.Envelope;
        return new StoredMailSummary
        {
            Uidl = item.UniqueId.Id.ToString(),
            Uid = item.UniqueId.Id,
            From = envelope.From?.ToString() ?? string.Empty,
            To = envelope.To?.ToString() ?? string.Empty,
            Subject = envelope.Subject ?? string.Empty,
            Date = envelope.Date ?? item.InternalDate ?? DateTimeOffset.MinValue,
            IsRead = flags.HasFlag(MessageFlags.Seen),
            HasAttachments = item.Body is not null && item.Attachments.Any(),
            MessageId = BareMessageId(envelope.MessageId),
            InReplyTo = BareMessageId(envelope.InReplyTo),
            References = item.References is { Count: > 0 } references ? string.Join(' ', references) : string.Empty,
        };
    }

    // Stored like MimeMessage.MessageId / InReplyTo: without the angle brackets.
    private static string BareMessageId(string? id) => (id ?? string.Empty).Trim().Trim('<', '>');

    /// <summary>
    /// Which messages a body fill still has to save, newest first, and how many it aims for:
    /// the newest <see cref="NewestSavedInFull"/> (all with <paramref name="keepAll"/>) that are
    /// not local-only; <paramref name="skipped"/> failed earlier in this run.
    /// </summary>
    internal static (List<uint> Pending, int Total) PlanBodyFill(
        IEnumerable<StoredMailSummary> summaries, ISet<string> missingBody, ISet<string> skipped, bool keepAll,
        int newest = NewestSavedInFull)
    {
        var ordered = summaries.Where(s => !s.IsLocalOnly).OrderByDescending(s => s.Uid);
        var target = (keepAll ? ordered : ordered.Take(newest)).ToList();
        var pending = target
            .Where(s => missingBody.Contains(s.Uidl) && !skipped.Contains(s.Uidl))
            .Select(s => s.Uid)
            .ToList();
        return (pending, target.Count);
    }

    /// <summary>Starts saving a folder's full copies in the background, unless that's already running.</summary>
    private void StartBodyFill(MailAccount account, string folderName)
    {
        var key = $"{AccountKey(account)}|{folderName}";
        if (!_bodyFills.TryAdd(key, 0))
            return;
        _ = Task.Run(async () =>
        {
            await _bodyFillGate.WaitAsync().ConfigureAwait(false);
            try
            {
                await FillBodiesAsync(account, folderName).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // The next sync of the folder starts it again.
                System.Diagnostics.Debug.WriteLine($"[BodyFill] {key}: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                _bodyFillGate.Release();
                _bodyFills.TryRemove(key, out _);
            }
        });
    }

    private async Task FillBodiesAsync(MailAccount account, string folderName)
    {
        var accountKey = AccountKey(account);
        var skipped = new HashSet<string>(StringComparer.Ordinal);
        ImapClient? imap = null;
        IMailFolder? folder = null;
        try
        {
            var key = $"{accountKey}|{folderName}";
            while (_accounts.Contains(account) && MayFill(account, key))
            {
                // First the messages the sync left to list (headers only), then the full copies.
                if (_headersToList.TryRemove(key, out var toList) && toList.Count > 0)
                {
                    if (imap is null)
                    {
                        imap = await ConnectImapAsync(account, CancellationToken.None).ConfigureAwait(false);
                        folder = await OpenFolderAsync(imap, folderName, FolderAccess.ReadOnly, CancellationToken.None)
                            .ConfigureAwait(false);
                    }
                    var listed = 0;
                    foreach (var chunk in toList.Chunk(HeaderChunkSize))
                    {
                        await WaitForQuietAsync().ConfigureAwait(false);
                        if (!_accounts.Contains(account) || !MayFill(account, key))
                        {
                            // Left for the next time this folder is on screen.
                            _headersToList.TryAdd(key, toList.Skip(listed).ToList());
                            return;
                        }
                        var items = await folder!.FetchAsync(chunk, HeaderItems, CancellationToken.None).ConfigureAwait(false);
                        var batch = items
                            .Where(item => item.Envelope is not null)
                            .Select(item => SummaryFromHeaders(item, item.Flags ?? MessageFlags.None))
                            .ToList();
                        if (batch.Count > 0)
                            await _syncStore.UpsertAsync(accountKey, folderName, batch).ConfigureAwait(false);
                        listed += chunk.Length;
                    }
                    if (_serverOnlyCounts.TryGetValue(key, out var serverOnly))
                        _serverOnlyCounts[key] = Math.Max(0, serverOnly - listed);
                    OnFoldersChanged();
                }

                var summaries = await _syncStore.GetCachedSummariesAsync(accountKey, folderName).ConfigureAwait(false);
                var missing = await _syncStore.GetUidlsMissingBodyAsync(accountKey, folderName).ConfigureAwait(false);
                // Only the folder on screen (Joe 2026-11-28), and full copies only while allowed.
                if (!MayFill(account, key) || !MaySaveBodies())
                    return;
                var (pending, total) = PlanBodyFill(summaries, missing, skipped, KeepsAllMail(account), SavedInFullCount);
                var saved = total - pending.Count;
                MailDownloadProgress?.Invoke(this, new MailDownloadStatus(accountKey, folderName, saved, total));
                if (pending.Count == 0)
                    return;

                if (imap is null)
                {
                    imap = await ConnectImapAsync(account, CancellationToken.None).ConfigureAwait(false);
                    folder = await OpenFolderAsync(imap, folderName, FolderAccess.ReadOnly, CancellationToken.None)
                        .ConfigureAwait(false);
                }

                // A batch, then the plan again: Keep all mail may have changed, mail come or gone.
                var stats = new BodyFillStats();
                try
                {
                    var goOn = await SaveBodiesBatchedAsync(account, key, folder!, accountKey, folderName, pending.Take(50).ToList(),
                        skipped, stats, () =>
                        {
                            saved++;
                            MailDownloadProgress?.Invoke(this, new MailDownloadStatus(accountKey, folderName, Math.Min(saved, total), total));
                        }).ConfigureAwait(false);
                    if (!goOn)
                        return;
                }
                finally
                {
                    stats.Log(folderName);
                }
            }
        }
        finally
        {
            if (imap is not null)
            {
                try
                {
                    await imap.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
                }
                catch
                {
                    // Best effort.
                }
                imap.Dispose();
            }
        }
    }

    /// <summary>
    /// Downloads one IMAP message and stores its body: whole if it's up to
    /// <see cref="WholeMessageMaxBytes"/>, otherwise text and HTML plus attachments up to
    /// <see cref="MaxSavedAttachmentBytes"/> (bigger ones are kept as a placeholder with their
    /// server part, fetched when opened). False when the server no longer has it.
    /// </summary>
    private async Task<bool> SaveBodyAsync(
        IMailFolder folder, string accountKey, string folderName, UniqueId uid, CancellationToken cancellationToken,
        BodyFillStats? stats = null)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var info = (await folder.FetchAsync(new[] { uid },
                MessageSummaryItems.UniqueId | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure | MessageSummaryItems.Envelope,
                cancellationToken).ConfigureAwait(false))
            .FirstOrDefault();
        if (info is null)
            return false;
        var uidl = uid.Id.ToString();

        StoredMailBody body;
        if (info.Body is null || info.Size is null || info.Size <= WholeMessageMaxBytes)
        {
            // Through a temporary file, parsed with its content left in the file: far less memory
            // per message than parsing it in memory (Android stutter, Joe 2026-11-28).
            var temp = NewTempFile();
            try
            {
                try
                {
                    await using var download = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                    using var stream = await folder.GetStreamAsync(uid, cancellationToken).ConfigureAwait(false);
                    await stream.CopyToAsync(download, cancellationToken).ConfigureAwait(false);
                }
                catch (MessageNotFoundException)
                {
                    return false;
                }
                stats?.Server(started);
                started = System.Diagnostics.Stopwatch.GetTimestamp();
                body = await BodyFromFileAsync(temp, accountKey, folderName, uidl, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    File.Delete(temp);
                }
                catch
                {
                    // A temp file left behind is cleaned up by the system.
                }
            }
        }
        else
        {
            body = await BodyFromPartsAsync(folder, info, accountKey, folderName, uidl, cancellationToken).ConfigureAwait(false);
            stats?.Server(started);   // a big message: its parts, small attachments included
            started = System.Diagnostics.Stopwatch.GetTimestamp();
        }

        // IMAP: also on the server, so the text goes into its own file (claude/design-mail-body-files.md).
        await _syncStore.UpsertBodyAsync(accountKey, folderName, uidl, body, cancellationToken, inOwnFile: true).ConfigureAwait(false);
        stats?.Saved(started, info.Size ?? 0);
        return true;
    }

    // A whole message downloaded into a temporary file, parsed with its content left in the file.
    private async Task<StoredMailBody> BodyFromFileAsync(
        string temp, string accountKey, string folderName, string uidl, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(temp, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var mime = await MimeMessage.LoadAsync(file, persistent: true, cancellationToken).ConfigureAwait(false);
        return await BodyFromMimeAsync(mime, accountKey, folderName, uidl, cancellationToken).ConfigureAwait(false);
    }

    // Batched background downloads (Joe 2026-11-29: ~400 ms of server waiting per message on
    // piev.com, two trips each). One trip for the sizes and structure of the whole plan; then small
    // messages are asked for in batches and received straight into temporary files (cheap, may
    // continue while the user touches the screen); the heavy part (reading each message apart,
    // encrypting, the database) runs one message at a time with the pause check before each, as
    // before. Big or unsized messages take the one-at-a-time path. A batch the server refuses is
    // done one at a time. Messages must stay unread on the server (MailKit's GetStream(s) ask with
    // BODY.PEEK): the first thing to check when testing.
    private const int DownloadBatchMessages = 15;
    private const long DownloadBatchBytes = 2L * 1024 * 1024;

    // False when the fill should stop: the folder left the screen, the account went, or saving
    // isn't allowed any more (a phone off Wi-Fi).
    private async Task<bool> SaveBodiesBatchedAsync(
        MailAccount account, string key, IMailFolder folder, string accountKey, string folderName,
        IReadOnlyList<uint> plan, HashSet<string> skipped, BodyFillStats stats, Action done)
    {
        bool MayGoOn() => _accounts.Contains(account) && MayFill(account, key) && MaySaveBodies();

        async Task<bool> QuietAsync()
        {
            var since = System.Diagnostics.Stopwatch.GetTimestamp();
            await WaitForQuietAsync().ConfigureAwait(false);
            stats.WaitedTicks += System.Diagnostics.Stopwatch.GetTimestamp() - since;
            return MayGoOn();
        }

        async Task SaveOneAsync(UniqueId uid)
        {
            try
            {
                if (!await SaveBodyAsync(folder, accountKey, folderName, uid, CancellationToken.None, stats).ConfigureAwait(false))
                    skipped.Add(uid.Id.ToString());
            }
            catch (Exception ex) when (ex is not ServiceNotConnectedException and not IOException)
            {
                System.Diagnostics.Debug.WriteLine($"[BodyFill] {folderName} UID {uid.Id}: {ex.Message}");
                skipped.Add(uid.Id.ToString());
            }
            done();
        }

        var infos = new Dictionary<uint, IMessageSummary>();
        var batch = new List<UniqueId>();
        long batchBytes = 0;

        async Task<bool> ReceiveAndSaveAsync()
        {
            if (batch.Count == 0)
                return true;
            var current = batch.ToList();
            batch.Clear();
            batchBytes = 0;

            var received = new Dictionary<uint, string>();
            try
            {
                if (!await QuietAsync().ConfigureAwait(false))
                    return false;
                var oneAtATime = folder is not ImapFolder;
                if (folder is ImapFolder imapFolder)
                {
                    var started = System.Diagnostics.Stopwatch.GetTimestamp();
                    long heldTicks = 0;
                    try
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[BodyFill] {folderName}: receiving {current.Count} messages ({current.Sum(u => (long)(infos[u.Id].Size ?? 0)) / 1048576.0:F1} MB)");
                        await imapFolder.GetStreamsAsync(current, async (_, _, uid, stream, ct) =>
                        {
                            // A touch holds the receiving too, message by message (Joe 2026-11-29:
                            // scrolling was bad again on Android). The server's data waits meanwhile.
                            var held = System.Diagnostics.Stopwatch.GetTimestamp();
                            await WaitForQuietAsync().ConfigureAwait(false);
                            held = System.Diagnostics.Stopwatch.GetTimestamp() - held;
                            stats.WaitedTicks += held;
                            heldTicks += held;
                            // Only a message received in full is kept: a cut-off one is thrown away.
                            var temp = NewTempFile();
                            try
                            {
                                await using var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None);
                                await stream.CopyToAsync(file, ct).ConfigureAwait(false);
                            }
                            catch
                            {
                                TryDeleteTemp(temp);
                                throw;
                            }
                            received[uid.Id] = temp;
                        }, CancellationToken.None).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is not ServiceNotConnectedException and not IOException and not OperationCanceledException)
                    {
                        System.Diagnostics.Debug.WriteLine(
                            $"[BodyFill] {folderName}: a batch of {current.Count} failed ({ex.GetType().Name}: {ex.Message}); one at a time");
                        oneAtATime = true;
                    }
                    stats.ServerTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started - heldTicks;
                }

                foreach (var uid in current)
                {
                    if (!await QuietAsync().ConfigureAwait(false))
                        return false;
                    if (received.Remove(uid.Id, out var temp))
                    {
                        var savedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                        var uidl = uid.Id.ToString();
                        try
                        {
                            var body = await BodyFromFileAsync(temp, accountKey, folderName, uidl, CancellationToken.None).ConfigureAwait(false);
                            await _syncStore.UpsertBodyAsync(accountKey, folderName, uidl, body, CancellationToken.None, inOwnFile: true)
                                .ConfigureAwait(false);
                            stats.Saved(savedAt, infos[uid.Id].Size ?? 0);
                        }
                        catch (Exception ex) when (ex is not ServiceNotConnectedException and not IOException)
                        {
                            System.Diagnostics.Debug.WriteLine($"[BodyFill] {folderName} UID {uid.Id}: {ex.Message}");
                            skipped.Add(uidl);
                        }
                        finally
                        {
                            TryDeleteTemp(temp);
                        }
                        done();
                    }
                    else if (oneAtATime)
                    {
                        await SaveOneAsync(uid).ConfigureAwait(false);
                    }
                    else
                    {
                        skipped.Add(uid.Id.ToString());   // the server sent nothing for it: gone meanwhile
                        done();
                    }
                }
                return true;
            }
            finally
            {
                foreach (var temp in received.Values)
                    TryDeleteTemp(temp);
            }
        }

        // A batch's worth at a time: its sizes and structure (one trip, a small answer to read),
        // then in plan order small messages together, a big or unsized one alone the way it was.
        foreach (var chunk in plan.Chunk(DownloadBatchMessages))
        {
            if (!await QuietAsync().ConfigureAwait(false))
                return false;
            var uids = chunk.Select(u => new UniqueId(u)).ToList();
            var asked = System.Diagnostics.Stopwatch.GetTimestamp();
            infos.Clear();
            foreach (var item in await folder.FetchAsync(uids,
                         MessageSummaryItems.UniqueId | MessageSummaryItems.Size | MessageSummaryItems.BodyStructure | MessageSummaryItems.Envelope,
                         CancellationToken.None).ConfigureAwait(false))
                infos[item.UniqueId.Id] = item;
            stats.Server(asked);

            foreach (var uid in uids)
            {
                if (!infos.TryGetValue(uid.Id, out var info))
                {
                    skipped.Add(uid.Id.ToString());   // no longer on the server
                    done();
                    continue;
                }
                if (info.Size is not { } size || (info.Body is not null && size > WholeMessageMaxBytes))
                {
                    if (!await ReceiveAndSaveAsync().ConfigureAwait(false) || !await QuietAsync().ConfigureAwait(false))
                        return false;
                    await SaveOneAsync(uid).ConfigureAwait(false);
                    continue;
                }
                if (batch.Count > 0 && batchBytes + size > DownloadBatchBytes)
                {
                    if (!await ReceiveAndSaveAsync().ConfigureAwait(false))
                        return false;
                }
                batch.Add(uid);
                batchBytes += size;
            }
            if (!await ReceiveAndSaveAsync().ConfigureAwait(false))
                return false;
        }
        return true;
    }

    private static void TryDeleteTemp(string temp)
    {
        try
        {
            File.Delete(temp);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // This run's folder; deleted at the next start.
        }
    }

    // Debug timing of one background batch (claude/handoff-2026-11-29-body-files-steps-6-8.md): how
    // much is waiting for the server versus saving, before deciding on batched downloads.
    private sealed class BodyFillStats
    {
        public long ServerTicks;
        public long SavingTicks;
        public long WaitedTicks;
        public long Bytes;
        public int Messages;
        private readonly long _started = System.Diagnostics.Stopwatch.GetTimestamp();

        public void Server(long since) => ServerTicks += System.Diagnostics.Stopwatch.GetTimestamp() - since;

        public void Saved(long since, uint size)
        {
            SavingTicks += System.Diagnostics.Stopwatch.GetTimestamp() - since;
            Bytes += size;
            Messages++;
        }

        private static string Seconds(long ticks) => (ticks / (double)System.Diagnostics.Stopwatch.Frequency).ToString("F1");

        public void Log(string folderName)
        {
            if (Messages == 0)
                return;
            var total = System.Diagnostics.Stopwatch.GetTimestamp() - _started;
            System.Diagnostics.Debug.WriteLine(
                $"[BodyFill] {folderName}: {Messages} messages, {Bytes / 1048576.0:F1} MB in {Seconds(total)} s " +
                $"(server {Seconds(ServerTicks)} s, saving {Seconds(SavingTicks)} s, paused {Seconds(WaitedTicks)} s; " +
                $"{ServerTicks / (double)System.Diagnostics.Stopwatch.Frequency * 1000 / Messages:F0} ms server per message)");
        }
    }

    private async Task<StoredMailBody> BodyFromMimeAsync(
        MimeMessage mime, string accountKey, string folderName, string uidl, CancellationToken cancellationToken)
    {
        var attachments = mime.Attachments.OfType<MimePart>().ToList();
        var storedAttachments = new List<StoredMailAttachment>();
        var referenced = InlineImages.ReferencedContentIds(mime.HtmlBody);
        var inlineParts = InlinePartsOf(mime, referenced);
        for (var a = 0; a < attachments.Count + inlineParts.Count; a++)
        {
            // Attachments first, then the pictures inside the email (claude/plan-embedded-images.md).
            var inline = a >= attachments.Count;
            var part = inline ? inlineParts[a - attachments.Count] : attachments[a];
            var contentId = InlineImages.IsWanted(part.ContentId, part.ContentType?.MimeType, referenced)
                ? InlineImages.NormalizeContentId(part.ContentId)
                : string.Empty;
            var stored = new StoredMailAttachment
            {
                PartSpecifier = inline ? $"inline-{a - attachments.Count}" : a.ToString(),
                FileName = part.FileName ?? (inline ? contentId : "attachment"),
                ContentType = part.ContentType?.MimeType ?? "application/octet-stream",
                ContentId = contentId,
            };
            // Through a temporary file, not memory: fewer large allocations on phones.
            await SaveDecodedPartAsync(part, accountKey, folderName, uidl, stored, cancellationToken).ConfigureAwait(false);
            storedAttachments.Add(stored);
        }

        return new StoredMailBody
        {
            To = mime.To?.ToString() ?? string.Empty,
            TextBody = mime.TextBody,
            HtmlBody = mime.HtmlBody,
            Attachments = storedAttachments,
            InlinePartsChecked = true,
        };
    }

    // A big message: its text, HTML and small attachments only; big attachments wait until opened.
    private async Task<StoredMailBody> BodyFromPartsAsync(
        IMailFolder folder, IMessageSummary info, string accountKey, string folderName, string uidl,
        CancellationToken cancellationToken)
    {
        var uid = info.UniqueId;
        string? text = null, html = null;
        if (info.TextBody is { } textPart
            && await folder.GetBodyPartAsync(uid, textPart, cancellationToken).ConfigureAwait(false) is TextPart plain)
            text = plain.Text;
        if (info.HtmlBody is { } htmlPart
            && await folder.GetBodyPartAsync(uid, htmlPart, cancellationToken).ConfigureAwait(false) is TextPart rich)
            html = rich.Text;

        var parts = info.Attachments.Where(p => p is not BodyPartMessage).ToList();
        var storedAttachments = new List<StoredMailAttachment>();
        var referenced = InlineImages.ReferencedContentIds(html);
        var inlineParts = InlinePartsOf(info, referenced, parts);
        for (var a = 0; a < parts.Count + inlineParts.Count; a++)
        {
            // Attachments first, then the pictures inside the email (claude/plan-embedded-images.md);
            // the same 5 MB rule: a bigger one is fetched when the email is opened.
            var inline = a >= parts.Count;
            var part = inline ? inlineParts[a - parts.Count] : parts[a];
            var contentId = InlineImages.IsWanted(part.ContentId, part.ContentType?.MimeType, referenced)
                ? InlineImages.NormalizeContentId(part.ContentId)
                : string.Empty;
            var stored = new StoredMailAttachment
            {
                PartSpecifier = inline ? $"inline-{a - parts.Count}" : a.ToString(),
                FileName = part.FileName ?? (inline ? contentId : "attachment"),
                ContentType = part.ContentType?.MimeType ?? "application/octet-stream",
                Size = DecodedSize(part),
                ServerPart = part.PartSpecifier,
                ContentId = contentId,
            };
            if (stored.Size <= MaxSavedAttachmentBytes)
                await SaveServerPartAsync(folder, uid, part, accountKey, folderName, uidl, stored, cancellationToken)
                    .ConfigureAwait(false);
            storedAttachments.Add(stored);
        }

        return new StoredMailBody
        {
            To = info.Envelope?.To?.ToString() ?? string.Empty,
            TextBody = text,
            HtmlBody = html,
            Attachments = storedAttachments,
            InlinePartsChecked = true,
        };
    }

    /// <summary>The email's inline pictures that its HTML shows (cid:), one per Content-ID, not attachments.</summary>
    internal static List<MimePart> InlinePartsOf(MimeMessage mime, IReadOnlySet<string> referenced)
    {
        var result = new List<MimePart>();
        if (referenced.Count == 0)
            return result;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in mime.BodyParts.OfType<MimePart>())
        {
            if (!part.IsAttachment
                && InlineImages.IsWanted(part.ContentId, part.ContentType?.MimeType, referenced)
                && seen.Add(InlineImages.NormalizeContentId(part.ContentId)))
                result.Add(part);
        }
        return result;
    }

    /// <summary>The same from the server's description of a message, leaving out parts listed as attachments.</summary>
    internal static List<BodyPartBasic> InlinePartsOf(
        IMessageSummary info, IReadOnlySet<string> referenced, IReadOnlyCollection<BodyPartBasic> attachments)
    {
        var result = new List<BodyPartBasic>();
        if (referenced.Count == 0 || info.BodyParts is null)
            return result;
        var listed = new HashSet<string>(attachments.Select(p => p.PartSpecifier), StringComparer.Ordinal);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var part in info.BodyParts)
        {
            if (part is not BodyPartMessage
                && !listed.Contains(part.PartSpecifier)
                && InlineImages.IsWanted(part.ContentId, part.ContentType?.MimeType, referenced)
                && seen.Add(InlineImages.NormalizeContentId(part.ContentId)))
                result.Add(part);
        }
        return result;
    }

    /// <summary>
    /// Older IMAP mail was saved without its inline pictures (claude/plan-embedded-images.md): when such
    /// an email is opened, its server description is fetched once and the pictures its HTML shows are
    /// added to the saved attachments (their bytes are fetched when shown, like big attachments).
    /// Offline or any failure: left for the next time it's opened.
    /// </summary>
    private async Task<StoredMailBody> AddInlinePartsFromServerAsync(
        MailAccount account, string accountKey, string folderFullName, uint uid, string uidl,
        StoredMailBody body, CancellationToken cancellationToken)
    {
        try
        {
            var referenced = InlineImages.ReferencedContentIds(body.HtmlBody);
            var have = new HashSet<string>(body.Attachments.Select(a => a.ContentId).Where(id => id.Length > 0), StringComparer.Ordinal);
            using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
            var folder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadOnly, cancellationToken)
                .ConfigureAwait(false);
            var info = (await folder.FetchAsync(new[] { new UniqueId(uid) },
                    MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault();
            var added = 0;
            if (info is not null)
            {
                var next = body.Attachments.Count(a => a.PartSpecifier.StartsWith("inline-", StringComparison.Ordinal));
                foreach (var part in InlinePartsOf(info, referenced, Array.Empty<BodyPartBasic>()))
                {
                    var id = InlineImages.NormalizeContentId(part.ContentId);
                    if (!have.Add(id))
                        continue;
                    body.Attachments.Add(new StoredMailAttachment
                    {
                        PartSpecifier = $"inline-{next++}",
                        FileName = part.FileName ?? id,
                        ContentType = part.ContentType?.MimeType ?? "application/octet-stream",
                        Size = DecodedSize(part),
                        ServerPart = part.PartSpecifier,
                        ContentId = id,
                    });
                    added++;
                }
            }
            await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            body.InlinePartsChecked = true;
            await _syncStore.UpsertBodyAsync(accountKey, folderFullName, uidl, body, cancellationToken, inOwnFile: true)
                .ConfigureAwait(false);
            System.Diagnostics.Debug.WriteLine($"[Inline] {folderFullName}/{uid}: {added} inline picture(s) found on the server");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            System.Diagnostics.Debug.WriteLine($"[Inline] {folderFullName}/{uid}: inline pictures not looked up ({ex.GetType().Name}: {ex.Message})");
        }
        return body;
    }

    /// <summary>A part's size once decoded, from its size on the server (base64 is about 4/3 bigger).</summary>
    internal static long DecodedSize(BodyPartBasic part) =>
        string.Equals(part.ContentTransferEncoding, "base64", StringComparison.OrdinalIgnoreCase)
            ? (long)part.Octets * 3 / 4
            : part.Octets;

    // Downloads one attachment part into the attachment cache (through a temporary file, so a
    // big one is never held in memory) and fills in the stored attachment's path and real size.
    private async Task SaveServerPartAsync(
        IMailFolder folder, UniqueId uid, BodyPart part, string accountKey, string folderName, string uidl,
        StoredMailAttachment stored, CancellationToken cancellationToken)
    {
        var entity = await folder.GetBodyPartAsync(uid, part, cancellationToken).ConfigureAwait(false);
        await SaveDecodedPartAsync(entity as MimePart, accountKey, folderName, uidl, stored, cancellationToken)
            .ConfigureAwait(false);
    }

    // Decodes a part into a temporary file, saves it in the attachment cache, and fills in the
    // stored attachment's path and size. A part without content (malformed mail) is kept empty.
    private async Task SaveDecodedPartAsync(
        MimePart? mimePart, string accountKey, string folderName, string uidl,
        StoredMailAttachment stored, CancellationToken cancellationToken)
    {
        var temp = NewTempFile();
        try
        {
            await using (var file = new FileStream(temp, FileMode.Create, FileAccess.ReadWrite, FileShare.None))
            {
                if (mimePart?.Content is { } content)
                    await content.DecodeToAsync(file, cancellationToken).ConfigureAwait(false);
                file.Position = 0;
                stored.CachePath = await _syncStore.SaveAttachmentAsync(
                    accountKey, folderName, uidl, stored.PartSpecifier, stored.FileName, file, cancellationToken)
                    .ConfigureAwait(false);
                stored.Size = file.Length;
            }
        }
        finally
        {
            try
            {
                File.Delete(temp);
            }
            catch
            {
                // A temp file left behind is cleaned up by the system.
            }
        }
    }

    /// <summary>
    /// The stored body of a message; an IMAP message listed but not downloaded yet (headers first)
    /// is downloaded now. Local-only mail and goCORA's Sent copies can't be fetched again.
    /// </summary>
    private async Task<StoredMailBody> GetOrFetchBodyAsync(
        MailAccount account, string accountKey, string folderFullName, uint uid, string uidl,
        CancellationToken cancellationToken)
    {
        var body = await _syncStore.GetBodyAsync(accountKey, folderFullName, uidl, cancellationToken).ConfigureAwait(false);
        if (body is not null)
            return body;

        if (!IsDeviceFolder(account, folderFullName)
            && await GetCachedSummaryForUidAsync(accountKey, folderFullName, uid, cancellationToken).ConfigureAwait(false)
                is { IsLocalOnly: false })
        {
            using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
            var folder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadOnly, cancellationToken)
                .ConfigureAwait(false);
            await SaveBodyAsync(folder, accountKey, folderFullName, new UniqueId(uid), cancellationToken).ConfigureAwait(false);
            await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            body = await _syncStore.GetBodyAsync(accountKey, folderFullName, uidl, cancellationToken).ConfigureAwait(false);
            if (body is not null)
                return body;
        }

        throw await BodyMissingAsync(accountKey, folderFullName, uid, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Streams an attachment to <paramref name="destination"/>; one that wasn't saved with the
    /// message (bigger than 5 MB) is downloaded from the server first and kept.
    /// </summary>
    private async Task CopyAttachmentAsync(
        MailAccount account, string accountKey, string folderFullName, uint uid, string uidl,
        string partSpecifier, Stream destination, CancellationToken cancellationToken)
    {
        var body = await GetOrFetchBodyAsync(account, accountKey, folderFullName, uid, uidl, cancellationToken)
            .ConfigureAwait(false);
        var attachment = body.Attachments.FirstOrDefault(a => a.PartSpecifier == partSpecifier);
        if (attachment is null)
            return;

        if (string.IsNullOrEmpty(attachment.CachePath) && !string.IsNullOrEmpty(attachment.ServerPart))
        {
            using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
            var folder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadOnly, cancellationToken)
                .ConfigureAwait(false);
            var info = (await folder.FetchAsync(new[] { new UniqueId(uid) },
                    MessageSummaryItems.UniqueId | MessageSummaryItems.BodyStructure, cancellationToken).ConfigureAwait(false))
                .FirstOrDefault()
                ?? throw new MessageNoLongerOnServerException();
            var part = info.BodyParts.FirstOrDefault(p => p.PartSpecifier == attachment.ServerPart)
                ?? throw new InvalidOperationException("The attachment is no longer on the server.");
            // Over the encryption limit (50 MB): not kept on this device; streamed from the server
            // straight to the caller each time it's opened (claude/design-mail-body-files.md, step 5).
            if (DecodedSize(part) > MailSyncDatabase.MaxEncryptedAttachmentBytes)
            {
                var entity = await folder.GetBodyPartAsync(info.UniqueId, part, cancellationToken).ConfigureAwait(false);
                if (entity is MimePart { Content: { } content })
                    await content.DecodeToAsync(destination, cancellationToken).ConfigureAwait(false);
                await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
                return;
            }
            await SaveServerPartAsync(folder, info.UniqueId, part, accountKey, folderFullName, uidl, attachment, cancellationToken)
                .ConfigureAwait(false);
            await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            await _syncStore.UpsertBodyAsync(accountKey, folderFullName, uidl, body, cancellationToken, inOwnFile: true).ConfigureAwait(false);
        }

        if (string.IsNullOrEmpty(attachment.CachePath))
            return;
        await using var source = _syncStore.OpenAttachment(attachment.CachePath);
        await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// IMAP counterpart to the POP3 sync above: connects to the server, diffs the folder's
    /// current UID list against what is already cached locally (using the IMAP UID as the
    /// stable identifier, analogous to a POP3 UIDL), lists the new ones (headers only), and
    /// starts saving their full copies in the background (see <see cref="StartBodyFill"/>).
    /// </summary>

    private async Task<bool> SyncImapFolderAsync(
        MailAccount account, string folderFullName, CancellationToken cancellationToken, bool olderMail = false)
    {
        var imapFolderName = string.IsNullOrWhiteSpace(folderFullName) ? "INBOX" : folderFullName;
        var accountKey = AccountKey(account);

        // How long each step took, written when the sync ends (Joe 2026-11-28: a sync of the
        // Inbox took 14 s, and once never reported back).
        var stageClock = System.Diagnostics.Stopwatch.StartNew();
        var stages = new System.Text.StringBuilder();
        void Stage(string name)
        {
            stages.Append(name).Append(' ').Append(stageClock.ElapsedMilliseconds).Append(" ms, ");
            stageClock.Restart();
        }
        System.Diagnostics.Debug.WriteLine($"[Sync] {imapFolderName}: start");

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
        Stage("connect");

        var folder = await OpenFolderAsync(imap, imapFolderName, FolderAccess.ReadOnly, cancellationToken)
            .ConfigureAwait(false);
        Stage("open");

        var serverUids = await folder.SearchAsync(SearchQuery.All, cancellationToken).ConfigureAwait(false);
        Stage($"search ({serverUids.Count} on server)");
        var serverUidls = serverUids.Select(u => u.Id.ToString()).ToList();

        // Known: saved summaries plus deleted-message records (never listed again).
        var knownUidls = await _syncStore.GetKnownUidlsAsync(accountKey, imapFolderName, cancellationToken)
            .ConfigureAwait(false);

        // What this device has for the folder. Read once: the read-state refresh, the pruning and
        // which mail counts as "newer" all work from it (Joe 2026-11-28, Android: a sync of a big
        // mailbox took 40 s rewriting every saved message's read flag and re-deleting records).
        var cached = await _syncStore.GetCachedSummariesAsync(accountKey, imapFolderName, cancellationToken)
            .ConfigureAwait(false);
        var serverCached = cached.Where(s => !s.IsLocalOnly).ToList();   // rows with a server UID
        Stage($"saved rows ({cached.Count})");
        var unreadCachedUidls = serverCached.Where(s => !s.IsRead).Select(s => s.Uidl).ToHashSet();

        // Flags of the saved messages only (not the whole mailbox): what the read-state refresh needs.
        // New messages bring their flags with their headers.
        var cachedServerUidSet = serverCached.Select(s => s.Uid).ToHashSet();
        var flagsByUid = new Dictionary<UniqueId, MessageFlags>();
        var uidsForFlags = serverUids.Where(u => unreadCachedUidls.Contains(u.Id.ToString())).ToList();
        if (uidsForFlags.Count > 0)
        {
            var flagItems = await folder.FetchAsync(uidsForFlags, MessageSummaryItems.Flags, cancellationToken)
                .ConfigureAwait(false);
            foreach (var item in flagItems)
                flagsByUid[item.UniqueId] = item.Flags ?? MessageFlags.None;
        }
        Stage($"flags ({uidsForFlags.Count})");

        // Headers first (claude/design-imap-headers-first.md, Joe 2026-11-27): a sync only lists
        // messages (envelope, flags, structure), newest first, so the list shows in seconds even
        // for a big mailbox. Full copies are saved afterwards in the background (StartBodyFill),
        // or straight away when a message is opened (GetOrFetchBodyAsync).
        // Which messages: the first sync of a folder, its newest MaxHeadersPerSync; after that a
        // refresh lists only mail newer than the newest saved message, and "Load more"
        // (ListOlderMailAsync) the mail just older than the oldest. Keep all mail: everything.
        var headerLimit = KeepsAllMail(account) ? int.MaxValue : MaxHeadersPerSync;
        var uidsNeedingHeaders = serverUids
            .Where(u => !knownUidls.Contains(u.Id.ToString()))
            .ToList();
        IEnumerable<UniqueId> candidates = uidsNeedingHeaders;
        if (!KeepsAllMail(account) && cachedServerUidSet.Count > 0)
        {
            var newestSaved = cachedServerUidSet.Max();
            var oldestSaved = cachedServerUidSet.Min();
            candidates = olderMail
                ? uidsNeedingHeaders.Where(u => u.Id < oldestSaved)
                : uidsNeedingHeaders.Where(u => u.Id > newestSaved);
        }
        var uidsToListAll = candidates
            .OrderByDescending(u => u.Id)
            .Take(headerLimit)
            .ToList();
        // The newest FirstListing now; the rest by the background fill (StartBodyFill, below).
        var uidsToList = uidsToListAll.Take(FirstListing).ToList();
        _headersToList[$"{accountKey}|{imapFolderName}"] = uidsToListAll.Skip(FirstListing).ToList();
        // What stays on the server only after this run: "Load more" offers it (GetServerOnlyCount).
        // The background listing lowers it as it goes.
        _serverOnlyCounts[$"{accountKey}|{imapFolderName}"] = ServerOnlyAfterSync(uidsNeedingHeaders.Count, uidsToList.Count);

        var newSummaries = new List<StoredMailSummary>();
        foreach (var chunk in uidsToList.Chunk(HeaderChunkSize))
        {
            var items = await folder.FetchAsync(chunk, HeaderItems, cancellationToken).ConfigureAwait(false);
            var batch = items
                .Where(item => item.Envelope is not null)
                .Select(item => SummaryFromHeaders(item, item.Flags ?? MessageFlags.None))
                .ToList();
            if (batch.Count == 0)
                continue;
            // Stored chunk by chunk, so a big first listing is usable even if the connection drops.
            await _syncStore.UpsertAsync(accountKey, imapFolderName, batch, cancellationToken).ConfigureAwait(false);
            newSummaries.AddRange(batch);
        }
        Stage($"headers ({newSummaries.Count} new)");

        // Auto-route newly-synced mail from blacklisted senders/domains to the server's junk folder.
        await AutoJunkBlacklistedImapAsync(imap, folder, accountKey, imapFolderName, newSummaries, cancellationToken)
            .ConfigureAwait(false);

        // Refresh the local read state of every already-cached message from the server's
        // authoritative flags (messages just seeded above already have the right state via
        // newSummaries, but re-applying is harmless and keeps this simple).
        // Only messages unread here (flagsByUid holds just those): one that's already read needs
        // no write, and rewriting it is what made every sync slow and report "new mail".
        var readStateRefreshCount = 0;
        foreach (var uniqueId in uidsForFlags)
        {
            var uidl = uniqueId.Id.ToString();

            // Only ever let this passive refresh upgrade a message to read, never downgrade
            // it back to unread. The read flag is pushed to the server via a separate,
            // best-effort connection (see MarkReadEverywhereAsync) that can occasionally
            // fail or lag; if it hasn't propagated yet, treating the server's stale
            // "unseen" flag as authoritative here would revert a message the user just
            // read back to unread as soon as they return to the mailbox list.
            if (flagsByUid.TryGetValue(uniqueId, out var flags) && flags.HasFlag(MessageFlags.Seen))
            {
                await _syncStore.SetReadStateAsync(accountKey, imapFolderName, uidl, true, cancellationToken)
                    .ConfigureAwait(false);
                readStateRefreshCount++;
            }
        }

        // Prune local rows for messages that are no longer on the server (e.g. deleted from
        // another client), same reasoning as the POP3 orphan-pruning above. Locally-moved rows
        // (e.g. blacklisted mail filed under "Junk") carry a uidl from another folder that this
        // folder's server list will never contain, so they are excluded, as on POP3; the cached
        // rows are only read when there is something to prune.
        // Only saved messages are checked: the deleted-message records in knownUidls are never on
        // the server, and deleting them again on every sync counted as a change each time.
        var serverUidlSet = serverUidls.ToHashSet();
        var localOnlyUidls = cached.Where(s => s.IsLocalOnly).Select(s => s.Uidl).ToHashSet();
        var staleUidls = FindStaleUidls(cached.Select(s => s.Uidl), serverUidlSet, localOnlyUidls);
        Stage($"read state ({readStateRefreshCount})");
        foreach (var uidl in staleUidls)
            await _syncStore.DeleteAsync(accountKey, imapFolderName, uidl, cancellationToken).ConfigureAwait(false);
        Stage($"removed ({staleUidls.Count})");

        await folder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
        Stage("close");
        System.Diagnostics.Debug.WriteLine($"[Sync] {imapFolderName}: {stages.ToString().TrimEnd(' ', ',')}");

        var imapChanged = newSummaries.Count > 0 || staleUidls.Count > 0 || readStateRefreshCount > 0;
        if (imapChanged)
            OnFoldersChanged();

        // Save the full copies (newest 500, or everything with Keep all mail) in the background.
        StartBodyFill(account, imapFolderName);

        return imapChanged;
    }


    /// <summary>
    /// The cached uidls an IMAP folder sync should prune: known locally, absent from the server,
    /// and not a locally-moved row (those never appear in the server's list).
    /// </summary>
    internal static List<string> FindStaleUidls(
        IEnumerable<string> knownUidls, ISet<string> serverUidls, ISet<string> localOnlyUidls) =>
        knownUidls.Where(uidl => !serverUidls.Contains(uidl) && !localOnlyUidls.Contains(uidl)).ToList();

    public async Task<EmailMessage> GetMessageAsync(
        string folderFullName, uint uid, CancellationToken cancellationToken = default)
    {
        var account = RequireAccount();
        var accountKey = AccountKey(account);

        var uidl = await GetUidlForUidWithResyncAsync(account, accountKey, folderFullName, uid, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Message not found in local cache.");

        // Headers first: an IMAP message not saved yet is downloaded now.
        var body = await GetOrFetchBodyAsync(account, accountKey, folderFullName, uid, uidl, cancellationToken)
            .ConfigureAwait(false);

        // Older IMAP mail was saved without its inline pictures: looked up on the server once.
        if (!account.IsPop3 && !body.InlinePartsChecked && InlineImages.ReferencedContentIds(body.HtmlBody).Count > 0)
            body = await AddInlinePartsFromServerAsync(account, accountKey, folderFullName, uid, uidl, body, cancellationToken)
                .ConfigureAwait(false);

        // Persist the read state locally so it survives a reload of the mailbox list
        // (which rebuilds from the local cache), and for IMAP also mark the message Seen
        // on the server so other clients see it as read too.
        await MarkReadEverywhereAsync(account, accountKey, folderFullName, uid, uidl, cancellationToken)
            .ConfigureAwait(false);

        var summary = await GetCachedSummaryForUidAsync(accountKey, folderFullName, uid, cancellationToken)
            .ConfigureAwait(false);
        return BuildMessageFromCache(uid, folderFullName, summary, body);
    }

    // Local-only mail can't be fetched again: its body is gone for good, which is not an error.
    private async Task<Exception> BodyMissingAsync(
        string accountKey, string folderFullName, uint uid, CancellationToken cancellationToken)
    {
        var summary = await GetCachedSummaryForUidAsync(accountKey, folderFullName, uid, cancellationToken)
            .ConfigureAwait(false);
        return summary is { IsLocalOnly: true }
            ? new MessageNoLongerOnServerException()
            : new InvalidOperationException("Message body not yet synced locally.");
    }

    /// <summary>
    /// Resolves a message's UIDL from the local cache, and, for POP3 accounts only, falls
    /// back to a one-time re-sync of the folder and retries the lookup before giving up.
    /// POP3 uids are locally-assigned (see <see cref="SyncFolderAsync"/>) and a message the
    /// user just tapped from a freshly-loaded mailbox list can occasionally not yet be
    /// reflected in the cache read used here (e.g. it arrived in the same refresh cycle, or
    /// the background flag/orphan-repair maintenance reassigned uids concurrently) - without
    /// this retry that race surfaces to the user as "Message not found in local cache." even
    /// though the message is genuinely present. IMAP uids are the server's own stable
    /// identifiers, so a resync cannot change the outcome and is skipped.
    /// </summary>
    private async Task<string?> GetUidlForUidWithResyncAsync(
        MailAccount account, string accountKey, string folderFullName, uint uid, CancellationToken cancellationToken)
    {
        var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
            .ConfigureAwait(false);
        if (uidl is not null || !account.IsPop3)
            return uidl;

        try
        {
            await SyncFolderAsync(folderFullName, cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort: fall through to the retry below, which will simply fail again
            // with the original "not found" error if the resync itself couldn't help.
        }

        return await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
            .ConfigureAwait(false);
    }

    /// <summary>
    /// Marks a message read in the local cache (awaited, since it's just a fast db write) and,
    /// for IMAP accounts, also sets the \Seen flag on the server so the read state is reflected
    /// on other clients/webmail. POP3 has no server-side flags, so only the local cache is
    /// updated for it.
    /// </summary>
    /// <remarks>
    /// The server-side IMAP flag update is intentionally fire-and-forget (not awaited): it
    /// requires its own connect/open-folder/disconnect round-trip, which would otherwise block
    /// message display for however long that takes even though the message body itself already
    /// came from the local cache. It's best-effort anyway (see catch below and the next sync's
    /// flag refresh), so there is nothing useful gained by making the caller wait for it.
    /// </remarks>
    private async Task MarkReadEverywhereAsync(
        MailAccount account, string accountKey, string folderFullName, uint uid, string uidl,
        CancellationToken cancellationToken)
    {
        await _syncStore.SetReadStateAsync(accountKey, folderFullName, uidl, true, cancellationToken)
            .ConfigureAwait(false);

        if (IsDeviceFolder(account, folderFullName))
            return;

        // Deliberately not awaited by the caller — see remarks above. Uses CancellationToken.None
        // since this outlives the caller's request (e.g. a page navigating away shouldn't cancel
        // a flag update that's already in flight).
        _ = Task.Run(async () =>
        {
            try
            {
                using var imap = await ConnectImapAsync(account, CancellationToken.None).ConfigureAwait(false);
                var folder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadWrite, CancellationToken.None)
                    .ConfigureAwait(false);
                await folder.AddFlagsAsync(new UniqueId(uid), MessageFlags.Seen, true, CancellationToken.None)
                    .ConfigureAwait(false);
                await folder.CloseAsync(false, CancellationToken.None).ConfigureAwait(false);
                await imap.DisconnectAsync(true, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                // Best-effort: the local cache is already updated, so reading the message still
                // works offline; the next sync's flag refresh will reconcile if this failed.
            }
        });
    }

    /// <summary>Looks up a single cached POP3 summary by its exposed uid, used to fill From/Subject/Date on message detail.</summary>
    private async Task<StoredMailSummary?> GetCachedSummaryForUidAsync(
        string accountKey, string folderFullName, uint uid, CancellationToken cancellationToken)
    {
        var summaries = await _syncStore.GetCachedSummariesAsync(accountKey, folderFullName, cancellationToken)
            .ConfigureAwait(false);
        return summaries.FirstOrDefault(s => s.Uid == uid);
    }

    /// <summary>
    /// Opens a long-lived session that keeps the IMAP connection and folder open
    /// for the lifetime of the returned object, so multiple attachment downloads
    /// reuse the same connection. Dispose the session to release it.
    /// </summary>
    public async Task<IMessageSession> OpenMessageAsync(
        string folderFullName, uint uid, CancellationToken cancellationToken = default)
    {
        var account = RequireAccount();
        var accountKey = AccountKey(account);

        var uidl = await GetUidlForUidWithResyncAsync(account, accountKey, folderFullName, uid, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Message not found in local cache.");

        // Headers first: an IMAP message not saved yet is downloaded now.
        var body = await GetOrFetchBodyAsync(account, accountKey, folderFullName, uid, uidl, cancellationToken)
            .ConfigureAwait(false);

        // Older IMAP mail was saved without its inline pictures: looked up on the server once.
        if (!account.IsPop3 && !body.InlinePartsChecked && InlineImages.ReferencedContentIds(body.HtmlBody).Count > 0)
            body = await AddInlinePartsFromServerAsync(account, accountKey, folderFullName, uid, uidl, body, cancellationToken)
                .ConfigureAwait(false);

        // Persist the read state locally so it survives a reload of the mailbox list
        // (which rebuilds from the local cache), and for IMAP also mark the message Seen
        // on the server so other clients see it as read too.
        await MarkReadEverywhereAsync(account, accountKey, folderFullName, uid, uidl, cancellationToken)
            .ConfigureAwait(false);

        var summary = await GetCachedSummaryForUidAsync(accountKey, folderFullName, uid, cancellationToken)
            .ConfigureAwait(false);
        var msg = BuildMessageFromCache(uid, folderFullName, summary, body);
        // An attachment over 5 MB isn't saved with the message: fetched from the server when opened.
        return new CachedMessageSession(msg, _syncStore,
            (part, destination, ct) => CopyAttachmentAsync(account, accountKey, folderFullName, uid, uidl, part, destination, ct));
    }

    /// <summary>
    /// POP3 has no stable per-message identifier other than UIDL, and message positions
    /// on the server can shift between connections (new mail arriving, other messages
    /// deleted, etc.). This resolves the correct current server index for a message we
    /// previously cached by looking up its UIDL against the live server UIDL list, so
    /// callers never act on the wrong message due to a stale positional index.
    /// </summary>
    private static async Task<int?> ResolvePop3IndexAsync(
        Pop3Client pop3, string? uidl, int fallbackIndex, CancellationToken cancellationToken)
    {
        var serverUidls = await GetMessageUidsResilientAsync(pop3, cancellationToken).ConfigureAwait(false);
        return ResolvePop3Index(serverUidls, uidl, fallbackIndex);
    }

    /// <summary>
    /// Same resolution as <see cref="ResolvePop3IndexAsync"/> but against an already-fetched
    /// UIDL snapshot, for batch operations that must not re-issue UIDL per message.
    /// Returns null when the message can no longer be resolved to a valid position on the
    /// server (e.g. it was already deleted elsewhere, so neither the UIDL lookup nor the
    /// stale fallback index fall within the server's current message count) — callers
    /// should treat this as "already gone from the server" rather than crash.
    /// </summary>
    private static int? ResolvePop3Index(IList<string> serverUidls, string? uidl, int fallbackIndex)
    {
        if (uidl is not null)
        {
            var index = serverUidls.IndexOf(uidl);
            if (index >= 0)
                return index;
        }

        // Only trust the positional fallback if it actually falls within the server's
        // current message count; otherwise the message is no longer there to delete.
        if (fallbackIndex >= 0 && fallbackIndex < serverUidls.Count)
            return fallbackIndex;

        return null;
    }

    /// <summary>
    /// Fetches the full UIDL snapshot for a session using the bulk "UIDL" (no argument) command,
    /// falling back to per-message "UIDL n" calls if the server rejects the bulk form (some POP3
    /// servers - notably several shared-hosting/cPanel style servers - only implement the
    /// single-message form and return an error response to the bulk list command).
    /// </summary>
    private static async Task<IList<string>> GetMessageUidsResilientAsync(
        Pop3Client pop3, CancellationToken cancellationToken)
    {
        try
        {
            return await pop3.GetMessageUidsAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Pop3ProtocolException)
        {
            var count = await pop3.GetMessageCountAsync(cancellationToken).ConfigureAwait(false);
            var uidls = new List<string>(count);
            for (var i = 0; i < count; i++)
                uidls.Add(await pop3.GetMessageUidAsync(i, cancellationToken).ConfigureAwait(false));

            return uidls;
        }
    }

    /// <summary>
    /// Fetches envelope + structure, marks the message read, pulls text/html body
    /// parts individually, and records attachment metadata plus their body parts.
    /// Attachment bytes are never downloaded here.
    /// </summary>
    internal static async Task<(EmailMessage Message, Dictionary<string, BodyPart> Parts)> BuildMessageAsync(
        IMailFolder folder, uint uid, CancellationToken cancellationToken)
    {
        var uniqueId = new UniqueId(uid);

        var items = await folder.FetchAsync(new[] { uniqueId },
            MessageSummaryItems.Envelope | MessageSummaryItems.Flags | MessageSummaryItems.BodyStructure |
            MessageSummaryItems.References,
            cancellationToken).ConfigureAwait(false);
        var summary = items.FirstOrDefault();

        // Mark as read on open.
        await folder.AddFlagsAsync(uniqueId, MessageFlags.Seen, true, cancellationToken)
            .ConfigureAwait(false);

        var envelope = summary?.Envelope;
        var message = new EmailMessage
        {
            Uid = uid,
            FolderName = folder.FullName,
            From = envelope?.From?.ToString() ?? string.Empty,
            To = envelope?.To?.ToString() ?? string.Empty,
            Subject = envelope?.Subject ?? string.Empty,
            Date = envelope?.Date ?? summary?.Date ?? DateTimeOffset.MinValue,
            MessageId = envelope?.MessageId ?? string.Empty,
            References = summary?.References is { Count: > 0 } refs
                ? string.Join(' ', refs)
                : string.Empty,
        };

        if (summary?.TextBody is not null)
            message.TextBody = await FetchTextAsync(folder, uniqueId, summary.TextBody, cancellationToken)
                .ConfigureAwait(false);

        if (summary?.HtmlBody is not null)
            message.HtmlBody = await FetchTextAsync(folder, uniqueId, summary.HtmlBody, cancellationToken)
                .ConfigureAwait(false);

        var parts = new Dictionary<string, BodyPart>();
        if (summary is not null)
        {
            foreach (var part in summary.Attachments)
            {
                message.Attachments.Add(new AttachmentInfo
                {
                    FolderName = folder.FullName,
                    Uid = uid,
                    PartSpecifier = part.PartSpecifier,
                    FileName = part.ContentDisposition?.FileName
                        ?? part.ContentType?.Name
                        ?? "attachment",
                    ContentType = part.ContentType?.MimeType ?? "application/octet-stream",
                    Size = (long)part.Octets,
                });
                parts[part.PartSpecifier] = part;
            }
        }

        return (message, parts);
    }

    public async Task DownloadAttachmentAsync(
        string folderFullName, uint uid, string partSpecifier, Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        var account = RequireAccount();
        var accountKey = AccountKey(account);

        var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Message not found in local cache.");

        // A message or attachment not saved yet (headers first, attachments over 5 MB) is downloaded now.
        await CopyAttachmentAsync(account, accountKey, folderFullName, uid, uidl, partSpecifier, destination, cancellationToken)
            .ConfigureAwait(false);
    }


    public async Task DeleteMessageAsync(
        string folderFullName, uint uid, CancellationToken cancellationToken = default)
    {
        var account = RequireAccount();

        if (IsLocalFolderName(folderFullName))
        {
            var sentAccountKey = AccountKey(account);
            var sentUidl = await _syncStore.GetUidlForUidAsync(sentAccountKey, folderFullName, uid, cancellationToken)
                .ConfigureAwait(false);
            if (sentUidl is not null)
                await _syncStore.DeleteAsync(sentAccountKey, folderFullName, sentUidl, cancellationToken)
                    .ConfigureAwait(false);
            return;
        }

        if (account.IsPop3)
        {
            var accountKey = AccountKey(account);

            // Repair any duplicate Uids in this folder before resolving uid -> uidl below.
            // Without this, a stale duplicate Uid could make GetUidlForUidAsync resolve to
            // the wrong (or an already-processed) cached row, silently deleting the wrong
            // message or leaving the intended one behind.
            await _syncStore.RepairDuplicateUidsAsync(accountKey, folderFullName, cancellationToken)
                .ConfigureAwait(false);

            var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
                .ConfigureAwait(false);

            // Trash is local-only for POP3: every message in it was already DELE'd from the
            // server when it was originally trashed (or was an orphan that never had a live
            // server copy), and its "uidl" is a locally-generated id, not a real server UIDL.
            // Resolving it against the server here would, at best, find nothing and at worst
            // match an unrelated real message at the same positional index and delete it by
            // mistake. So a delete from Trash never touches the server — just purge locally.
            if (string.Equals(folderFullName, TrashFolderName, StringComparison.OrdinalIgnoreCase))
            {
                if (uidl is not null)
                    await _syncStore.DeleteAsync(accountKey, folderFullName, uidl, cancellationToken)
                        .ConfigureAwait(false);
                OnFoldersChanged();
                return;
            }

            using var pop3 = await ConnectPop3Async(account, cancellationToken).ConfigureAwait(false);
            // Do not trust the positional fallback index when resolving a POP3 message
            // for deletion: if the UIDL lookup fails, skip server-side DELE to avoid
            // accidentally deleting the wrong message. Use -1 so ResolvePop3IndexAsync
            // will not accept a positional fallback.
            var index = await ResolvePop3IndexAsync(pop3, uidl, -1, cancellationToken)
                .ConfigureAwait(false);

            // A null index means the message is no longer resolvable on the server (already
            // deleted elsewhere, or the cached positional index no longer fits the current
            // mailbox) — nothing to DELE, just clean up the local cache below.
            if (index is not null)
                await pop3.DeleteMessageAsync(index.Value, cancellationToken).ConfigureAwait(false);
            await pop3.DisconnectAsync(true, cancellationToken).ConfigureAwait(false); // QUIT expunges

            if (uidl is not null)
                await _syncStore.MoveToTrashAsync(accountKey, folderFullName, uidl, cancellationToken)
                    .ConfigureAwait(false);
            OnFoldersChanged();
            return;
        }

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);

        var folder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadWrite, cancellationToken)
            .ConfigureAwait(false);

        await DeleteOrMoveToTrashAsync(imap, folder, [new UniqueId(uid)], cancellationToken).ConfigureAwait(false);

        await folder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        // Keep the local cache/db in sync so the mailbox list (which reads from the
        // cache) no longer shows the deleted message.
        await _syncStore.DeleteAsync(AccountKey(account), folderFullName, uid.ToString(), cancellationToken)
            .ConfigureAwait(false);
        OnFoldersChanged();
    }


    public async Task DeleteMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, CancellationToken cancellationToken = default)
    {
        var uidList = uids as IReadOnlyCollection<uint> ?? uids.ToList();
        if (uidList.Count == 0)
            return;

        var account = RequireAccount();

        if (IsLocalFolderName(folderFullName))
        {
            var sentAccountKey = AccountKey(account);
            foreach (var uid in uidList)
            {
                var sentUidl = await _syncStore.GetUidlForUidAsync(sentAccountKey, folderFullName, uid, cancellationToken)
                    .ConfigureAwait(false);
                if (sentUidl is not null)
                    await _syncStore.DeleteAsync(sentAccountKey, folderFullName, sentUidl, cancellationToken)
                        .ConfigureAwait(false);
            }
            return;
        }

        if (account.IsPop3)
        {
            var accountKey = AccountKey(account);

            // Repair any duplicate Uids in this folder before resolving uid -> uidl below.
            // Without this, multiple selected messages sharing a stale duplicate Uid would
            // all resolve to the same cached row's Uidl, so only one unique message would
            // actually be removed from the folder's cache even though the UI optimistically
            // removes every selected row from the list.
            await _syncStore.RepairDuplicateUidsAsync(accountKey, folderFullName, cancellationToken)
                .ConfigureAwait(false);

            // Resolve all UIDLs up front, then use a single POP3 session for every
            // DELE command instead of reconnecting once per message.
            var uidls = new Dictionary<uint, string?>();
            foreach (var uid in uidList)
                uidls[uid] = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
                    .ConfigureAwait(false);

            // Trash is local-only for POP3 (see DeleteMessageAsync for the full explanation):
            // its "uidls" are locally-generated ids, not real server UIDLs, so resolving them
            // against the server could match and delete an unrelated real message. Deleting
            // from Trash never touches the server — just purge the local rows.
            if (string.Equals(folderFullName, TrashFolderName, StringComparison.OrdinalIgnoreCase))
            {
                foreach (var uid in uidList)
                {
                    var uidl = uidls[uid];
                    if (uidl is not null)
                        await _syncStore.DeleteAsync(accountKey, folderFullName, uidl, cancellationToken)
                            .ConfigureAwait(false);
                }
                OnFoldersChanged();
                return;
            }

            using (var pop3 = await ConnectPop3Async(account, cancellationToken).ConfigureAwait(false))
            {
                // Fetch the UIDL list once for the whole session. Message numbers stay stable
                // for the lifetime of a POP3 session even after DELE, so there is no need (and
                // some servers actively reject the need) to re-issue UIDL per message.
                var serverUidls = await GetMessageUidsResilientAsync(pop3, cancellationToken).ConfigureAwait(false);

                foreach (var uid in uidList)
                {
                    // Do not fall back to the positional uid index here. If the UIDL cannot
                    // be resolved against the server snapshot, skip issuing DELE for that
                    // message to avoid removing the wrong server message.
                    var index = ResolvePop3Index(serverUidls, uidls[uid], -1);

                    // Null means this message can no longer be resolved on the server (already
                    // deleted elsewhere, or the cached positional index no longer fits the
                    // current mailbox) — skip the DELE and just clean up the local cache below.
                    if (index is not null)
                        await pop3.DeleteMessageAsync(index.Value, cancellationToken).ConfigureAwait(false);
                }

                await pop3.DisconnectAsync(true, cancellationToken).ConfigureAwait(false); // QUIT expunges
            }

            foreach (var uid in uidList)
            {
                var uidl = uidls[uid];
                if (uidl is not null)
                    await _syncStore.MoveToTrashAsync(accountKey, folderFullName, uidl, cancellationToken)
                        .ConfigureAwait(false);
            }
            OnFoldersChanged();
            return;
        }

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);

        var folderImap = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadWrite, cancellationToken)
            .ConfigureAwait(false);

        var uniqueIds = new UniqueIdSet(uidList.Select(uid => new UniqueId(uid)));
        await DeleteOrMoveToTrashAsync(imap, folderImap, uniqueIds, cancellationToken).ConfigureAwait(false);

        await folderImap.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        // Keep the local cache/db in sync so the mailbox list (which reads from the
        // cache) no longer shows the deleted messages.
        var imapAccountKey = AccountKey(account);
        foreach (var uid in uidList)
            await _syncStore.DeleteAsync(imapAccountKey, folderFullName, uid.ToString(), cancellationToken)
                .ConfigureAwait(false);
        OnFoldersChanged();
    }

    /// <summary>
    /// Flattens a message's RFC 5322 <c>References</c> chain into a single space-separated
    /// string for storage, preserving the sender's original ordering (oldest ancestor first).
    /// </summary>
    private static string FormatReferences(MimeMessage mime) =>
        mime.References is { Count: > 0 } ? string.Join(' ', mime.References) : string.Empty;

    /// <summary>
    /// Splits a stored space-separated <c>References</c> chain back into individual message ids,
    /// trimming the angle brackets MailKit's <see cref="MessageIdList"/> does not expect.
    /// </summary>
    private static IEnumerable<string> SplitReferences(string? references)
    {
        if (string.IsNullOrWhiteSpace(references))
            yield break;

        foreach (var part in references.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            yield return part.Trim('<', '>');
    }



    public async Task MoveToJunkAsync(
        string folderFullName, uint uid, CancellationToken cancellationToken = default)
    {
        var account = RequireAccount();

        if (IsDeviceFolder(account, folderFullName))
        {
            const string junkFolder = "Junk";
            var accountKey = AccountKey(account);
            var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
                .ConfigureAwait(false)
                ?? throw new InvalidOperationException("Message not found in local cache.");

            await _syncStore.MoveLocalMessageAsync(accountKey, folderFullName, junkFolder, uidl, cancellationToken)
                .ConfigureAwait(false);
            OnFoldersChanged();
            return;
        }

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);

        var sourceFolder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadWrite, cancellationToken)
            .ConfigureAwait(false);

        var destinationFolder = await FindJunkFolderAsync(imap, cancellationToken).ConfigureAwait(false);

        if (destinationFolder is null)
        {
            await sourceFolder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
            await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("No Junk/Spam folder was found on the server.");
        }

        await sourceFolder.MoveToAsync(new UniqueId(uid), destinationFolder, cancellationToken)
            .ConfigureAwait(false);

        await sourceFolder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        // The message now lives under a new UID in the destination folder; drop the stale
        // local cache row here and let the destination folder's next sync pick it up fresh.
        await _syncStore.DeleteAsync(AccountKey(account), folderFullName, uid.ToString(), cancellationToken)
            .ConfigureAwait(false);
        OnFoldersChanged();
    }

    public async Task MoveToJunkMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, CancellationToken cancellationToken = default)
    {
        var uidList = uids as IReadOnlyCollection<uint> ?? uids.ToList();
        if (uidList.Count == 0)
            return;

        var account = RequireAccount();

        if (IsDeviceFolder(account, folderFullName))
        {
            const string junkFolder = "Junk";
            var accountKey = AccountKey(account);

            foreach (var uid in uidList)
            {
                var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Message not found in local cache.");

                await _syncStore.MoveLocalMessageAsync(accountKey, folderFullName, junkFolder, uidl, cancellationToken)
                    .ConfigureAwait(false);
            }
            OnFoldersChanged();
            return;
        }

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);

        var sourceFolder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadWrite, cancellationToken)
            .ConfigureAwait(false);

        var destinationFolder = await FindJunkFolderAsync(imap, cancellationToken).ConfigureAwait(false);

        if (destinationFolder is null)
        {
            await sourceFolder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
            await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("No Junk/Spam folder was found on the server.");
        }

        var uniqueIds = new UniqueIdSet(uidList.Select(uid => new UniqueId(uid)));
        await sourceFolder.MoveToAsync(uniqueIds, destinationFolder, cancellationToken)
            .ConfigureAwait(false);

        await sourceFolder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        var junkAccountKey = AccountKey(account);
        foreach (var uid in uidList)
            await _syncStore.DeleteAsync(junkAccountKey, folderFullName, uid.ToString(), cancellationToken)
                .ConfigureAwait(false);
        OnFoldersChanged();
    }

    public async Task BlacklistSenderAsync(
        string folderFullName, uint uid, string senderEmail, CancellationToken cancellationToken = default)
    {
        await _blacklistStore.BlacklistSenderAsync(senderEmail, cancellationToken).ConfigureAwait(false);
        await MoveToJunkAsync(folderFullName, uid, cancellationToken).ConfigureAwait(false);
    }

    public async Task BlacklistDomainAsync(
        string folderFullName, uint uid, string senderEmail, CancellationToken cancellationToken = default)
    {
        var domain = BlacklistDatabase.ExtractDomain(senderEmail);
        if (!string.IsNullOrEmpty(domain))
            await _blacklistStore.BlacklistDomainAsync(domain, cancellationToken).ConfigureAwait(false);
        await MoveToJunkAsync(folderFullName, uid, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns whether the given sender should be auto-routed to Junk, based on the local
    /// blacklist (either the exact sender address or its domain is blacklisted).
    /// </summary>
    private async Task<bool> IsBlacklistedAsync(string from, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(from))
            return false;

        if (await _blacklistStore.IsSenderBlacklistedAsync(from, cancellationToken).ConfigureAwait(false))
            return true;

        var domain = BlacklistDatabase.ExtractDomain(from);
        return !string.IsNullOrEmpty(domain)
            && await _blacklistStore.IsDomainBlacklistedAsync(domain, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether auto-junk looks at newly-synced mail in this folder. Only the Inbox: mail in any
    /// other folder (custom folders, Junk, Trash, Sent, ...) is there on purpose or already
    /// handled, so it is never moved.
    /// </summary>
    internal static bool IsAutoJunkFolder(string folderFullName) =>
        string.Equals(folderFullName, "INBOX", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The blacklisted messages auto-junk may actually move: not the ones the user moved into the
    /// Inbox themselves (<paramref name="rescuedMessageIds"/>, normalized Message-Ids).
    /// </summary>
    internal static List<StoredMailSummary> ExcludeRescued(
        IEnumerable<StoredMailSummary> blacklisted, ISet<string> rescuedMessageIds) =>
        blacklisted
            .Where(s => !rescuedMessageIds.Contains(MailSyncDatabase.NormalizeMessageId(s.MessageId)))
            .ToList();

    /// <summary>
    /// POP3 only: after a sync caches a batch of newly-seen messages, moves any of them that are
    /// from a blacklisted sender/domain into the local virtual "Junk" folder. IMAP accounts use
    /// <see cref="AutoJunkBlacklistedImapAsync"/>, which moves the mail on the server instead.
    /// </summary>
    private async Task AutoJunkBlacklistedAsync(
        string accountKey, string folderFullName, IReadOnlyList<StoredMailSummary> newSummaries,
        CancellationToken cancellationToken)
    {
        if (newSummaries.Count == 0)
            return;

        if (!IsAutoJunkFolder(folderFullName))
            return;

        const string junkFolder = "Junk";
        foreach (var summary in newSummaries)
        {
            if (!await IsBlacklistedAsync(summary.From, cancellationToken).ConfigureAwait(false))
                continue;

            await _syncStore.MoveLocalMessageAsync(accountKey, folderFullName, junkFolder, summary.Uidl, cancellationToken)
                .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// IMAP only: after a sync caches a batch of newly-seen messages, moves any of them that are
    /// from a blacklisted sender/domain into the server's junk folder (see
    /// <see cref="JunkFolderDetection"/>) and drops their cached rows here; the junk folder's own
    /// sync picks them up. If the server has no junk folder, or the move fails, the mail simply
    /// stays where it is. Nothing is ever filed in a local-only folder on IMAP.
    /// </summary>
    private async Task AutoJunkBlacklistedImapAsync(
        ImapClient imap, IMailFolder folder, string accountKey, string folderFullName,
        IReadOnlyList<StoredMailSummary> newSummaries, CancellationToken cancellationToken)
    {
        if (newSummaries.Count == 0 || !IsAutoJunkFolder(folderFullName))
            return;

        var blacklisted = new List<StoredMailSummary>();
        foreach (var summary in newSummaries)
        {
            if (await IsBlacklistedAsync(summary.From, cancellationToken).ConfigureAwait(false))
                blacklisted.Add(summary);
        }

        if (blacklisted.Count == 0)
            return;

        try
        {
            // Mail the user moved into the Inbox themselves stays, even if the sender is still blocked.
            var rescued = await _syncStore.GetRescuedAsync(accountKey, blacklisted.Select(s => s.MessageId), cancellationToken)
                .ConfigureAwait(false);
            blacklisted = ExcludeRescued(blacklisted, rescued);
            if (blacklisted.Count == 0)
                return;

            var junk = await FindJunkFolderAsync(imap, cancellationToken).ConfigureAwait(false);
            if (junk is null)
                return;

            // The sync opened the folder read-only; moving needs write access.
            await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
            var uniqueIds = new UniqueIdSet(blacklisted.Select(s => new UniqueId(s.Uid)));
            await folder.MoveToAsync(uniqueIds, junk, cancellationToken).ConfigureAwait(false);

            foreach (var summary in blacklisted)
                await _syncStore.DeleteAsync(accountKey, folderFullName, summary.Uidl, cancellationToken)
                    .ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Best-effort: the mail stays in this folder and is tried again only if it is seen as
            // new again; a failed junk move must never fail the sync itself.
            System.Diagnostics.Debug.WriteLine($"[AutoJunk] could not move blacklisted mail out of {folderFullName}: {ex.Message}");
        }
    }

    /// <summary>
    /// Move messages from one folder to another. This is a generic implementation used by the UI
    /// when the user selects an arbitrary destination folder.
    /// </summary>
    public async Task MoveMessagesAsync(
        string sourceFolderFullName, IEnumerable<uint> uids, string destinationFolderFullName,
        bool initiatedByAi = false, CancellationToken cancellationToken = default)
    {
        var uidList = uids as IReadOnlyCollection<uint> ?? uids.ToList();
        if (uidList.Count == 0)
            return;

        var account = RequireAccount();

        // From POP3 only holds mail kept from POP3 days; server mail can't be filed there.
        if (!account.IsPop3 && string.Equals(destinationFolderFullName, KeptFromPop3FolderName, StringComparison.OrdinalIgnoreCase)
            && !IsDeviceFolder(account, sourceFolderFullName))
            throw new InvalidOperationException("Mail from the server can't be moved into the From POP3 folder.");

        if (IsDeviceFolder(account, sourceFolderFullName))
        {
            var acctKey = AccountKey(account);
            foreach (var uid in uidList)
            {
                var uidl = await _syncStore.GetUidlForUidAsync(acctKey, sourceFolderFullName, uid, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Message not found in local cache.");

                await _syncStore.MoveLocalMessageAsync(acctKey, sourceFolderFullName, destinationFolderFullName, uidl, cancellationToken)
                    .ConfigureAwait(false);
            }
            OnFoldersChanged();
            return;
        }

        // The user's own move into the Inbox must stick: read the Message-Ids from the cache
        // before the rows are removed below, and remember them once the server move succeeded.
        var rescueMessageIds = ShouldRecordRescue(destinationFolderFullName, initiatedByAi)
            ? await GetCachedMessageIdsAsync(AccountKey(account), sourceFolderFullName, uidList, cancellationToken).ConfigureAwait(false)
            : [];

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
        var sourceFolder = await OpenFolderAsync(imap, sourceFolderFullName, FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);

        IMailFolder? destinationFolder = null;
        var personal = imap.GetFolder(imap.PersonalNamespaces[0]);
        var subfolders = await personal.GetSubfoldersAsync(false, cancellationToken).ConfigureAwait(false);
        // Try to find a subfolder matching the display name; fall back to exact name match.
        destinationFolder = subfolders.FirstOrDefault(f => f.Name.Equals(destinationFolderFullName, StringComparison.OrdinalIgnoreCase))
            ?? subfolders.FirstOrDefault(f => f.FullName.Equals(destinationFolderFullName, StringComparison.OrdinalIgnoreCase));

        if (destinationFolder is null)
        {
            await sourceFolder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
            await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
            throw new InvalidOperationException("Destination folder not found on server.");
        }

        var uniqueIds = new UniqueIdSet(uidList.Select(uid => new UniqueId(uid)));
        var uidMap = await sourceFolder.MoveToAsync(uniqueIds, destinationFolder, cancellationToken).ConfigureAwait(false);

        await sourceFolder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        var syncAccountKey = AccountKey(account);
        if (rescueMessageIds.Count > 0)
            await _syncStore.MarkRescuedAsync(syncAccountKey, rescueMessageIds, cancellationToken).ConfigureAwait(false);
        await MoveCachedRowsAfterServerMoveAsync(syncAccountKey, sourceFolderFullName, destinationFolder.FullName, uidList, uidMap, cancellationToken)
            .ConfigureAwait(false);
        OnFoldersChanged();
    }

    /// <summary>
    /// Updates the local cache after a server move. Messages whose new UID the server reported
    /// (UIDPLUS, which Gmail and most servers support) keep their cached summary and body and are
    /// filed under the destination folder at once; the rest are removed here and arrive with the
    /// destination folder's next sync, as before.
    /// </summary>
    private async Task MoveCachedRowsAfterServerMoveAsync(
        string accountKey, string sourceFolderFullName, string destinationFolderFullName,
        IReadOnlyCollection<uint> uids, UniqueIdMap? uidMap, CancellationToken cancellationToken)
    {
        foreach (var uid in uids)
        {
            if (uidMap is not null && uidMap.TryGetValue(new UniqueId(uid), out var destinationId))
                await _syncStore.MoveSyncedMessageAsync(accountKey, sourceFolderFullName, uid.ToString(),
                    destinationFolderFullName, destinationId.Id, cancellationToken).ConfigureAwait(false);
            else
                await _syncStore.DeleteAsync(accountKey, sourceFolderFullName, uid.ToString(), cancellationToken)
                    .ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether a move should be remembered as the user rescuing mail. Auto-junk only ever looks
    /// at the Inbox, so only a user-made move into the Inbox can be undone by it; anything the
    /// AI assistant moves must never count as the user's decision.
    /// </summary>
    internal static bool ShouldRecordRescue(string destinationFolderFullName, bool initiatedByAi) =>
        !initiatedByAi && string.Equals(destinationFolderFullName, "INBOX", StringComparison.OrdinalIgnoreCase);

    /// <summary>The Message-Ids of the cached messages with these UIDs in a folder (blank ones left out).</summary>
    private async Task<List<string>> GetCachedMessageIdsAsync(
        string accountKey, string folderFullName, IReadOnlyCollection<uint> uids, CancellationToken cancellationToken)
    {
        var wanted = uids.ToHashSet();
        var cached = await _syncStore.GetCachedSummariesAsync(accountKey, folderFullName, cancellationToken).ConfigureAwait(false);
        return cached
            .Where(s => wanted.Contains(s.Uid) && !string.IsNullOrWhiteSpace(s.MessageId))
            .Select(s => s.MessageId)
            .ToList();
    }

    public async Task MoveToInboxMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, bool initiatedByAi = false, CancellationToken cancellationToken = default)
    {
        var uidList = uids as IReadOnlyCollection<uint> ?? uids.ToList();
        if (uidList.Count == 0)
            return;

        var account = RequireAccount();

        if (IsDeviceFolder(account, folderFullName))
        {
            const string inboxFolder = "INBOX";
            var accountKey = AccountKey(account);

            foreach (var uid in uidList)
            {
                var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
                    .ConfigureAwait(false)
                    ?? throw new InvalidOperationException("Message not found in local cache.");

                await _syncStore.MoveLocalMessageAsync(accountKey, folderFullName, inboxFolder, uidl, cancellationToken)
                    .ConfigureAwait(false);
            }
            OnFoldersChanged();
            return;
        }

        // Read before the rows are removed below; see MoveMessagesAsync.
        var rescueMessageIds = ShouldRecordRescue("INBOX", initiatedByAi)
            ? await GetCachedMessageIdsAsync(AccountKey(account), folderFullName, uidList, cancellationToken).ConfigureAwait(false)
            : [];

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);

        var sourceFolder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadWrite, cancellationToken)
            .ConfigureAwait(false);

        var uniqueIds = new UniqueIdSet(uidList.Select(uid => new UniqueId(uid)));
        var uidMap = await sourceFolder.MoveToAsync(uniqueIds, imap.Inbox, cancellationToken)
            .ConfigureAwait(false);
        var inboxFullName = imap.Inbox.FullName;

        await sourceFolder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

        var inboxAccountKey = AccountKey(account);
        if (rescueMessageIds.Count > 0)
            await _syncStore.MarkRescuedAsync(inboxAccountKey, rescueMessageIds, cancellationToken).ConfigureAwait(false);
        await MoveCachedRowsAfterServerMoveAsync(inboxAccountKey, folderFullName, inboxFullName, uidList, uidMap, cancellationToken)
            .ConfigureAwait(false);
        OnFoldersChanged();
    }

    public async Task SetReadStateAsync(
        string folderFullName, uint uid, bool isRead, CancellationToken cancellationToken = default)
    {
        var account = RequireAccount();

        // POP3 has no server-side flags, and the Sent folder is local-only for every
        // account; persist the read state in the local cache instead in both cases.
        if (IsDeviceFolder(account, folderFullName))
        {
            var accountKey = AccountKey(account);
            var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
                .ConfigureAwait(false);
            if (uidl is not null)
                await _syncStore.SetReadStateAsync(accountKey, folderFullName, uidl, isRead, cancellationToken)
                    .ConfigureAwait(false);
            OnFoldersChanged();
            return;
        }

        var imapAccountKey = AccountKey(account);

        // Persist the read state locally first and unconditionally, so it is never lost
        // even if the subsequent server round-trip below fails or throws (e.g. a
        // transient network issue) — the local cache is the source of truth for the
        // mailbox list, and the server flag push below is best-effort on top of it.
        await _syncStore.SetReadStateAsync(imapAccountKey, folderFullName, uid.ToString(), isRead, cancellationToken)
            .ConfigureAwait(false);
        OnFoldersChanged();

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);

        var folder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadWrite, cancellationToken)
            .ConfigureAwait(false);

        if (isRead)
            await folder.AddFlagsAsync(new UniqueId(uid), MessageFlags.Seen, true, cancellationToken)
                .ConfigureAwait(false);
        else
            await folder.RemoveFlagsAsync(new UniqueId(uid), MessageFlags.Seen, true, cancellationToken)
                .ConfigureAwait(false);

        await folder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetReadStateMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, bool isRead, CancellationToken cancellationToken = default)
    {
        var uidList = uids as IReadOnlyCollection<uint> ?? uids.ToList();
        if (uidList.Count == 0)
            return;

        var account = RequireAccount();

        // POP3 has no server-side flags, and the Sent folder is local-only for every
        // account; persist the read state in the local cache instead in both cases.
        if (IsDeviceFolder(account, folderFullName))
        {
            var accountKey = AccountKey(account);
            foreach (var uid in uidList)
            {
                var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
                    .ConfigureAwait(false);
                if (uidl is not null)
                    await _syncStore.SetReadStateAsync(accountKey, folderFullName, uidl, isRead, cancellationToken)
                        .ConfigureAwait(false);
            }
            OnFoldersChanged();
            return;
        }

        using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);

        var folder = await OpenFolderAsync(imap, folderFullName, FolderAccess.ReadWrite, cancellationToken)
            .ConfigureAwait(false);

        var uniqueIds = new UniqueIdSet(uidList.Select(uid => new UniqueId(uid)));

        // Persist locally first and unconditionally, so it is never lost even if the
        // server round-trip below fails or throws.
        var readStateAccountKey = AccountKey(account);
        foreach (var uid in uidList)
            await _syncStore.SetReadStateAsync(readStateAccountKey, folderFullName, uid.ToString(), isRead, cancellationToken)
                .ConfigureAwait(false);
        OnFoldersChanged();

        if (isRead)
            await folder.AddFlagsAsync(uniqueIds, MessageFlags.Seen, true, cancellationToken)
                .ConfigureAwait(false);
        else
            await folder.RemoveFlagsAsync(uniqueIds, MessageFlags.Seen, true, cancellationToken)
                .ConfigureAwait(false);

        await folder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
        await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
    }

    public async Task SetImportantAsync(
        string folderFullName, uint uid, bool isImportant, CancellationToken cancellationToken = default)
    {
        var account = RequireAccount();
        var accountKey = AccountKey(account);

        var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
            .ConfigureAwait(false)
            ?? uid.ToString();

        await _syncStore.SetImportantAsync(accountKey, folderFullName, uidl, isImportant, cancellationToken)
            .ConfigureAwait(false);
        OnFoldersChanged();
    }

    public async Task SetImportantMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, bool isImportant, CancellationToken cancellationToken = default)
    {
        var uidList = uids as IReadOnlyCollection<uint> ?? uids.ToList();
        if (uidList.Count == 0)
            return;

        var account = RequireAccount();
        var accountKey = AccountKey(account);

        foreach (var uid in uidList)
        {
            var uidl = await _syncStore.GetUidlForUidAsync(accountKey, folderFullName, uid, cancellationToken)
                .ConfigureAwait(false)
                ?? uid.ToString();

            await _syncStore.SetImportantAsync(accountKey, folderFullName, uidl, isImportant, cancellationToken)
                .ConfigureAwait(false);
        }

        OnFoldersChanged();
    }

    public async Task SendMessageAsync(OutgoingMessage message, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        var account = message.SenderAccount ?? RequireAccount();

        var mime = new MimeMessage();
        mime.From.Add(new MailboxAddress(account.DisplayName, account.EmailAddress));
        foreach (var recipient in SplitAddresses(message.To))
            mime.To.Add(MailboxAddress.Parse(recipient));
        // Include Bcc recipients so messages with only Bcc are valid for SMTP servers
        foreach (var recipient in SplitAddresses(message.Bcc))
            mime.Bcc.Add(MailboxAddress.Parse(recipient));
        mime.Subject = message.Subject;

        // Build the Message-ID from the sender's own domain. Left unset, MimeKit uses the
        // device's host name (e.g. <...@cora-l>), which spam filters score heavily against
        // (SmarterMail's MessageAI rejected such mail outright) and which leaks the user's
        // PC/phone name to every recipient.
        mime.MessageId = MimeKit.Utils.MimeUtils.GenerateMessageId(SenderDomain(account.EmailAddress));

        // RFC 5322 section 3.6.4 threading. Without these a reply arrives at the recipient as a
        // brand-new conversation rather than threading under the message it answers, which is a
        // correctness problem in what we emit - not merely a local display issue.
        if (!string.IsNullOrWhiteSpace(message.InReplyTo))
            mime.InReplyTo = message.InReplyTo;

        foreach (var reference in SplitReferences(message.References))
            mime.References.Add(reference);

        var builder = new BodyBuilder { TextBody = message.Body };
        if (!message.PlainTextOnly && !string.IsNullOrWhiteSpace(message.Body))
        {
            builder.HtmlBody = $"<div dir=\"auto\">{System.Net.WebUtility.HtmlEncode(message.Body).Replace("\r\n", "<br>").Replace("\n", "<br>")}</div>";
        }

        // Open the attachment files as streams so large payloads are read from disk
        // during transmission instead of being buffered on the managed heap.
        var streams = new List<Stream>();
        try
        {
            foreach (var attachment in message.Attachments)
            {
                var stream = File.OpenRead(attachment.FilePath);
                streams.Add(stream);
                builder.Attachments.Add(
                    attachment.FileName,
                    stream,
                    ContentType.Parse(attachment.ContentType));
            }
            mime.Body = builder.ToMessageBody();

            using var smtp = await ConnectSmtpAsync(account, cancellationToken).ConfigureAwait(false);

            var sendTask = smtp.SendAsync(mime, cancellationToken);
            using var sendDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var sendTimeout = Task.Delay(Timeout.Infinite, sendDeadline.Token);

            if (await Task.WhenAny(sendTask, sendTimeout).ConfigureAwait(false) != sendTask)
            {
                throw new TimeoutException(
                    $"SMTP send to {account.SmtpHost}:{account.SmtpPort} timed out after 30 s.");
            }

            await sendTask.ConfigureAwait(false);
            await smtp.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);

            await SaveSentCopyAsync(account, message, mime, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            foreach (var stream in streams)
                await stream.DisposeAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Caches a locally-synthesized copy of a just-sent message into the virtual
    /// <see cref="SentFolderName"/> folder so it shows up in <see cref="GetMessagesAsync"/>
    /// without ever needing a server round-trip (SMTP submission does not itself save a
    /// copy anywhere). Failures here are swallowed since the message was already sent
    /// successfully; not being able to cache a local copy should not surface as a send error.
    /// </summary>
    private async Task SaveSentCopyAsync(
        MailAccount account, OutgoingMessage message, MimeMessage mime, CancellationToken cancellationToken)
    {
        try
        {
            var accountKey = AccountKey(account);
            var uid = NextLocalUid();
            var uidl = uid.ToString();
            var now = DateTimeOffset.UtcNow;

            var storedAttachments = new List<StoredMailAttachment>();
            foreach (var attachment in message.Attachments)
            {
                using var stream = File.OpenRead(attachment.FilePath);
                var cachePath = await _syncStore.SaveAttachmentAsync(
                    accountKey, SentFolderName, uidl, storedAttachments.Count.ToString(),
                    attachment.FileName, stream, cancellationToken).ConfigureAwait(false);

                storedAttachments.Add(new StoredMailAttachment
                {
                    PartSpecifier = storedAttachments.Count.ToString(),
                    FileName = attachment.FileName,
                    ContentType = attachment.ContentType,
                    Size = stream.Length,
                    CachePath = cachePath,
                });
            }

            var fromDisplay = string.IsNullOrWhiteSpace(account.DisplayName)
                ? account.EmailAddress
                : $"{account.DisplayName} <{account.EmailAddress}>";

            await _syncStore.UpsertAsync(accountKey, SentFolderName,
                new[]
                {
                    new StoredMailSummary
                    {
                        Uidl = uidl,
                        Uid = uid,
                        From = fromDisplay,
                        To = message.To,
                        Subject = message.Subject,
                        Date = now,
                        IsRead = true,
                        HasAttachments = storedAttachments.Count > 0,
                        IsLocalOnly = true,

                        // Storing our own Message-Id lets an incoming reply - whose References
                        // will name it - group with this sent copy, and echoing the reply's own
                        // threading chain puts this copy in the right conversation locally too.
                        MessageId = mime.MessageId ?? string.Empty,
                        InReplyTo = message.InReplyTo,
                        References = FormatReferences(mime),
                    },
                }, cancellationToken).ConfigureAwait(false);

            await _syncStore.UpsertBodyAsync(accountKey, SentFolderName, uidl, new StoredMailBody
            {
                TextBody = message.Body,
                HtmlBody = !string.IsNullOrWhiteSpace(message.Body)
                    ? $"<div dir=\"auto\">{System.Net.WebUtility.HtmlEncode(message.Body).Replace("\r\n", "<br>").Replace("\n", "<br>")}</div>"
                    : null,
                To = message.To,
                Attachments = storedAttachments,
            }, cancellationToken, inOwnFile: true).ConfigureAwait(false);   // design step 6: backups carry it
        }
        catch
        {
            // Best-effort local caching only; the message has already been sent.
        }
    }

    private MailAccount RequireAccount() =>
        _accountForThisCall.Value ?? CurrentAccount ?? throw new InvalidOperationException("No account is signed in.");

    // See UseAccount: set only for the code that runs inside one using block (it flows with awaits).
    private static readonly AsyncLocal<MailAccount?> _accountForThisCall = new();

    public IDisposable UseAccount(MailAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        var previous = _accountForThisCall.Value;
        _accountForThisCall.Value = account;
        return new AccountScope(previous);
    }

    private sealed class AccountScope(MailAccount? previous) : IDisposable
    {
        private bool _disposed;

        public void Dispose()
        {
            if (_disposed)
                return;
            _disposed = true;
            _accountForThisCall.Value = previous;
        }
    }

    private static async Task<string?> FetchTextAsync(
        IMailFolder folder, UniqueId uid, BodyPart bodyPart, CancellationToken cancellationToken)
    {
        var entity = await folder.GetBodyPartAsync(uid, bodyPart, cancellationToken).ConfigureAwait(false);
        return entity is TextPart textPart ? textPart.Text : null;
    }

    internal static async Task DecodeEntityAsync(
        MimeEntity entity, Stream destination, CancellationToken cancellationToken)
    {
        // A part without content (malformed mail) gives an empty file.
        if (entity is MimePart { Content: { } content })
            await content.DecodeToAsync(destination, cancellationToken).ConfigureAwait(false);
        else if (entity is MessagePart { Message: { } message })
            await message.WriteToAsync(destination, cancellationToken).ConfigureAwait(false);
    }

    // ---- goCORA mailbox registration (claude/design-secure-email-m4-app.md) ------------------

    private const string VerifySender = "noreply@gocora.com";
    private const string VerifySubjectStart = "goCORA verification code:";
    private static readonly System.Text.RegularExpressions.Regex VerifySubject =
        new(@"^goCORA verification code: (\d{6})\s*$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    // The code in a goCORA verification email, or null if it isn't one. A look-alike sent by someone
    // else gains nothing: the code must match the one goCORA's service issued for this address.
    private static string? VerificationCodeOf(HeaderList headers)
    {
        if (!string.Equals(headers["X-goCORA-Verify"]?.Trim(), "1", StringComparison.Ordinal))
            return null;
        if (!InternetAddressList.TryParse(headers[HeaderId.From] ?? string.Empty, out var from)
            || !from.Mailboxes.Any(m => string.Equals(m.Address, VerifySender, StringComparison.OrdinalIgnoreCase)))
            return null;
        var match = VerifySubject.Match(headers[HeaderId.Subject] ?? string.Empty);
        return match.Success ? match.Groups[1].Value : null;
    }

    private static DateTimeOffset DateOf(HeaderList headers) =>
        MimeKit.Utils.DateUtils.TryParse(headers[HeaderId.Date] ?? string.Empty, out var date) ? date : DateTimeOffset.MinValue;

    /// <inheritdoc />
    // ---- An account that was POP3 and is now IMAP (Joe 2026-11-27) --------------------------------

    /// <summary>
    /// The mail an IMAP account still has on this device from when it was POP3: Inbox messages
    /// kept as device-only (the server no longer has them) and goCORA's POP3 folders. Empty for
    /// a POP3 account. Per folder: the uidls.
    /// </summary>
    private async Task<Dictionary<string, List<string>>> Pop3LeftoversAsync(MailAccount account, CancellationToken cancellationToken)
    {
        var leftovers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        if (account.IsPop3)
            return leftovers;
        var accountKey = AccountKey(account);

        // An IMAP Inbox never marks its own mail device-only (mail gone from the server is
        // removed), so a device-only Inbox message was kept by the POP3 sync.
        var inbox = (await _syncStore.GetCachedSummariesAsync(accountKey, "INBOX", cancellationToken).ConfigureAwait(false))
            .Where(s => s.IsLocalOnly).Select(s => s.Uidl).ToList();
        if (inbox.Count > 0)
            leftovers["INBOX"] = inbox;

        // Folders the user made while the account was POP3 (an IMAP account's folders are on the server).
        foreach (var folder in await _syncStore.GetCustomFoldersAsync(accountKey, cancellationToken).ConfigureAwait(false))
        {
            var uidls = (await _syncStore.GetCachedSummariesAsync(accountKey, folder, cancellationToken).ConfigureAwait(false))
                .Select(s => s.Uidl).ToList();
            leftovers[folder] = uidls;
        }
        return leftovers;
    }

    public async Task<int> CountPop3LeftoversAsync(MailAccount account, CancellationToken cancellationToken = default) =>
        (await Pop3LeftoversAsync(account, cancellationToken).ConfigureAwait(false)).Values.Sum(u => u.Count);

    public async Task<int> SettlePop3LeftoversAsync(MailAccount account, bool keep, CancellationToken cancellationToken = default)
    {
        var leftovers = await Pop3LeftoversAsync(account, cancellationToken).ConfigureAwait(false);
        if (leftovers.Count == 0)
            return 0;
        var accountKey = AccountKey(account);
        var count = 0;
        foreach (var (folder, uidls) in leftovers)
        {
            foreach (var uidl in uidls)
            {
                if (keep)
                    await _syncStore.MoveLocalMessageAsync(accountKey, folder, KeptFromPop3FolderName, uidl, cancellationToken).ConfigureAwait(false);
                else
                    await _syncStore.DeleteAsync(accountKey, folder, uidl, cancellationToken).ConfigureAwait(false);
                count++;
            }
            if (!string.Equals(folder, "INBOX", StringComparison.OrdinalIgnoreCase))
                await _syncStore.RemoveCustomFolderAsync(accountKey, folder, cancellationToken).ConfigureAwait(false);
        }
        OnFoldersChanged();
        return count;
    }

    public async Task<string?> FindVerificationCodeAsync(MailAccount account, DateTimeOffset sentAfter, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(account);
        // A little slack for clock differences between goCORA's service and the mail server.
        var after = sentAfter - TimeSpan.FromMinutes(2);
        string? code = null;
        var newest = DateTimeOffset.MinValue;
        void Consider(string candidate, DateTimeOffset date)
        {
            if (date >= after && date >= newest)
            {
                newest = date;
                code = candidate;
            }
        }

        if (account.IsPop3)
        {
            using var pop3 = await ConnectPop3Async(account, cancellationToken).ConfigureAwait(false);
            var count = await pop3.GetMessageCountAsync(cancellationToken).ConfigureAwait(false);
            // The code email is new, so only the most recent messages are looked at.
            for (var i = count - 1; i >= Math.Max(0, count - 30); i--)
            {
                var headers = await pop3.GetMessageHeadersAsync(i, cancellationToken).ConfigureAwait(false);
                if (VerificationCodeOf(headers) is not { } found)
                    continue;
                Consider(found, DateOf(headers));
                await pop3.DeleteMessageAsync(i, cancellationToken).ConfigureAwait(false);
            }
            await pop3.DisconnectAsync(true, cancellationToken).ConfigureAwait(false); // QUIT deletes
        }
        else
        {
            using var imap = await ConnectImapAsync(account, cancellationToken).ConfigureAwait(false);
            var folders = new List<IMailFolder> { imap.Inbox };
            try
            {
                if (await FindJunkFolderAsync(imap, cancellationToken).ConfigureAwait(false) is { } junk)
                    folders.Add(junk);
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"FindVerificationCode: junk folder not checked: {ex.Message}");
            }

            foreach (var folder in folders)
            {
                await folder.OpenAsync(FolderAccess.ReadWrite, cancellationToken).ConfigureAwait(false);
                var query = SearchQuery.SubjectContains(VerifySubjectStart)
                    .And(SearchQuery.DeliveredAfter(after.UtcDateTime.Date.AddDays(-1)));
                var uids = await folder.SearchAsync(query, cancellationToken).ConfigureAwait(false);
                if (uids.Count > 0)
                {
                    var summaries = await folder.FetchAsync(uids, MessageSummaryItems.UniqueId | MessageSummaryItems.Headers, cancellationToken)
                        .ConfigureAwait(false);
                    var toDelete = new List<UniqueId>();
                    foreach (var summary in summaries)
                    {
                        if (summary.Headers is null || VerificationCodeOf(summary.Headers) is not { } found)
                            continue;
                        Consider(found, DateOf(summary.Headers));
                        toDelete.Add(summary.UniqueId);
                    }
                    if (toDelete.Count > 0)
                    {
                        await folder.AddFlagsAsync(toDelete, MessageFlags.Deleted, true, cancellationToken).ConfigureAwait(false);
                        await folder.ExpungeAsync(cancellationToken).ConfigureAwait(false);
                    }
                }
                await folder.CloseAsync(false, cancellationToken).ConfigureAwait(false);
            }
            await imap.DisconnectAsync(true, cancellationToken).ConfigureAwait(false);
        }

        if (code is not null)
            OnFoldersChanged();
        return code;
    }

    /// <summary>How long connecting to an IMAP server (TCP + TLS) may take before giving up.</summary>
    internal static readonly TimeSpan ImapConnectTimeout = TimeSpan.FromSeconds(20);

    internal static async Task<ImapClient> ConnectImapAsync(
        MailAccount account, CancellationToken cancellationToken)
    {
        var certificateCheck = new MailCertificateCheck();
        var imap = new ImapClient
        {
            CheckCertificateRevocation = false,
            // Strict: only a certificate with no errors is accepted (see MailCertificateCheck).
            ServerCertificateValidationCallback = certificateCheck.Validate,
        };
        // Connecting (including the TLS handshake) gets 20 s, like POP3 and SMTP. Without a limit
        // MailKit waited 2 minutes per step, so a mail server that doesn't answer (a provider
        // outage) kept the mailbox spinner going for minutes (Joe 2026-11-12). Unlike the
        // Task.WhenAny pattern, cancelling also stops the attempt itself.
        using var connectDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        connectDeadline.CancelAfter(ImapConnectTimeout);
        try
        {
            // "Refuse unencrypted connections" upgrades None to STARTTLS-required.
            await imap.ConnectAsync(account.ImapHost, account.ImapPort,
                MailConnectionPolicy.Apply(ToSecureSocketOptions(account.ImapSecurity)),
                connectDeadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (connectDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            imap.Dispose();
            throw new TimeoutException(
                $"IMAP connection to {account.ImapHost}:{account.ImapPort} timed out after {ImapConnectTimeout.TotalSeconds:0} s.");
        }
        catch (Exception ex) when (certificateCheck.ToException(
            "IMAP", account.ImapHost, account.ImapPort, account.EmailAddress, ex) is { } certificateError)
        {
            imap.Dispose();
            throw certificateError;
        }
        catch (Exception ex) when (MailConnectionPolicy.ToException(
            ex, "IMAP", account.ImapHost, account.ImapPort, account.EmailAddress) is { } unencryptedError)
        {
            imap.Dispose();
            throw unencryptedError;
        }

        // Never send the password over a plain-text connection while encryption is required.
        MailConnectionPolicy.EnsureSecure(imap, "IMAP", account.ImapHost, account.ImapPort, account.EmailAddress);
        await AuthenticateAsync(imap, account, cancellationToken).ConfigureAwait(false);
        return imap;
    }

    /// <summary>
    /// Writes MailKit's raw protocol traffic to the Debug output window (Debug builds only:
    /// Debug.WriteLine is compiled out of Release). Passwords and tokens are masked: the client
    /// sets its own secret detector here, and every secret it finds in a command (AUTH, LOGIN,
    /// USER/PASS) is replaced with '*' before the line is written. Until 2026-11-08 the detector
    /// was ignored, so a Debug build logged sign-in credentials (Base64) to the output/logcat.
    /// </summary>
    private sealed class DebugProtocolLogger : IProtocolLogger
    {
        private sealed class NoSecrets : IAuthenticationSecretDetector
        {
            public IList<AuthenticationSecret> DetectSecrets(byte[] buffer, int offset, int count) =>
                Array.Empty<AuthenticationSecret>();
        }

        private IAuthenticationSecretDetector _secrets = new NoSecrets();

        [System.Diagnostics.CodeAnalysis.AllowNull]
        public IAuthenticationSecretDetector AuthenticationSecretDetector
        {
            get => _secrets;
            set => _secrets = value ?? new NoSecrets();
        }

        private readonly string _tag;

        public DebugProtocolLogger(string tag) => _tag = tag;

        public void LogConnect(Uri uri) =>
            System.Diagnostics.Debug.WriteLine($"[{_tag}-WIRE] Connect: {uri}");

        public void LogClient(byte[] buffer, int offset, int count) =>
            System.Diagnostics.Debug.WriteLine($"[{_tag}-WIRE] C: {System.Text.Encoding.ASCII.GetString(Masked(buffer, offset, count)).TrimEnd()}");

        /// <summary>A copy of the command with every detected secret replaced by '*'.</summary>
        private byte[] Masked(byte[] buffer, int offset, int count)
        {
            var copy = buffer.AsSpan(offset, count).ToArray();
            foreach (var secret in _secrets.DetectSecrets(buffer, offset, count))
            {
                var start = Math.Max(secret.StartIndex - offset, 0);
                var end = Math.Min(secret.StartIndex - offset + secret.Length, copy.Length);
                for (var i = start; i < end; i++)
                    copy[i] = (byte)'*';
            }
            return copy;
        }

        public void LogServer(byte[] buffer, int offset, int count) =>
            System.Diagnostics.Debug.WriteLine($"[{_tag}-WIRE] S: {System.Text.Encoding.ASCII.GetString(buffer, offset, count).TrimEnd()}");

        public void Dispose() { }
    }

    internal static async Task<Pop3Client> ConnectPop3Async(
        MailAccount account, CancellationToken cancellationToken)
    {
        var certificateCheck = new MailCertificateCheck();
        var pop3 = new Pop3Client(new DebugProtocolLogger("POP3"))
        {

            // TLS 1.2 and 1.3 only, like IMAP and SMTP (MailKit's default). TLS 1.0/1.1 were
            // allowed here until 2026-11-08: both have known weaknesses and mail providers have
            // dropped them (Joe 2026-11-08: remove).
            SslProtocols = System.Security.Authentication.SslProtocols.Tls12
                         | System.Security.Authentication.SslProtocols.Tls13,
            // Strict: only a certificate with no errors is accepted. This previously accepted
            // ANY certificate, which let anyone on the network impersonate the mail server.
            ServerCertificateValidationCallback = certificateCheck.Validate,
        };

        // Honour the account's Security setting, exactly like IMAP: SSL = implicit TLS,
        // TLS = STARTTLS, None = plain (upgraded to STARTTLS-required below while
        // "Refuse unencrypted connections" is on). This used to be derived from the port and
        // silently ignored the setting, so the sign-in screen could say "None" for what was
        // really an encrypted connection. The sign-in screen's auto-port keeps the two in step
        // (SSL -> 995, TLS/None -> 110); a mismatch such as TLS on 995 now fails with an error
        // pointing the user at the account settings rather than being guessed around.
        var secureOpts = ToSecureSocketOptions(account.ImapSecurity);
        // "Refuse unencrypted connections": Auto could silently fall back to plain text.
        secureOpts = MailConnectionPolicy.Apply(secureOpts);

        System.Diagnostics.Debug.WriteLine(
            $"[POP3] Connecting to {account.ImapHost}:{account.ImapPort} security={secureOpts}");

        var connectTask = pop3.ConnectAsync(
            account.ImapHost, account.ImapPort, secureOpts, cancellationToken);

        // Use an independent (non-linked) CancellationTokenSource for the deadline so the
        // delay task always fires after exactly 20 s regardless of what connectTask does with
        // the shared cancellationToken.  When both race to complete at the same time the
        // linked-token approach lets connectTask win and bypass the timeout branch.
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var timeoutTask = Task.Delay(Timeout.Infinite, deadline.Token);

        if (await Task.WhenAny(connectTask, timeoutTask).ConfigureAwait(false) != connectTask)
        {
            deadline.Cancel(); // clean up
            throw new TimeoutException(
                $"POP3 connection to {account.ImapHost}:{account.ImapPort} " +
                $"(security={secureOpts}) timed out after 20 s. " +
                "Check that Security matches the port: SSL for 995, TLS for 110.");
        }

        deadline.Cancel(); // stop the deadline timer

        try
        {
            await connectTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (certificateCheck.ToException(
            "POP3", account.ImapHost, account.ImapPort, account.EmailAddress, ex) is { } certificateError)
        {
            pop3.Dispose();
            throw certificateError;
        }
        catch (Exception ex) when (MailConnectionPolicy.ToException(
            ex, "POP3", account.ImapHost, account.ImapPort, account.EmailAddress) is { } unencryptedError)
        {
            pop3.Dispose();
            throw unencryptedError;
        }

        // Never send the password over a plain-text connection while encryption is required.
        MailConnectionPolicy.EnsureSecure(pop3, "POP3", account.ImapHost, account.ImapPort, account.EmailAddress);

        // Basic shared-hosting POP3 servers only support USER/PASS. MailKit will try SASL
        // mechanisms (GSSAPI, NTLM, ...) first if the server advertises them, and those
        // negotiations can stall indefinitely on servers that partially implement them.
        // Clearing the set forces MailKit to use the plain USER/PASS sequence instead.
        var mechanisms = string.Join(", ", pop3.AuthenticationMechanisms);
        System.Diagnostics.Debug.WriteLine($"[POP3] Connected. SASL mechanisms: {(mechanisms.Length > 0 ? mechanisms : "(none)")}");
        pop3.AuthenticationMechanisms.Clear();

        System.Diagnostics.Debug.WriteLine("[POP3] Authenticating with USER/PASS");

        using var authDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // authTask uses the outer cancellationToken — NOT authDeadline.Token — so the
        // deadline timer and the auth operation are fully independent.  If authDeadline
        // fires first, Task.WhenAny returns the timeout task unconditionally.
        var authTask    = AuthenticateAsync(pop3, account, cancellationToken);
        var authTimeout = Task.Delay(Timeout.Infinite, authDeadline.Token);

        if (await Task.WhenAny(authTask, authTimeout).ConfigureAwait(false) != authTask)
        {
            throw new TimeoutException(
                $"POP3 authentication with {account.ImapHost} timed out after 20 s. " +
                "Check username and password, or try a different authentication method.");
        }

        await authTask.ConfigureAwait(false);

        System.Diagnostics.Debug.WriteLine("[POP3] Authenticated successfully");
        return pop3;
    }

    /// <summary>
    /// The domain part of an email address ("joe@piev.com" gives "piev.com"), lower-cased, used
    /// for the SMTP EHLO name and generated Message-IDs so neither reveals the device name.
    /// Falls back to "localhost.localdomain" if the address has no usable domain.
    /// </summary>
    internal static string SenderDomain(string? emailAddress)
    {
        var at = emailAddress?.LastIndexOf('@') ?? -1;
        var domain = at >= 0 ? emailAddress![(at + 1)..].Trim().TrimEnd('>').ToLowerInvariant() : string.Empty;
        return domain.Contains('.') ? domain : "localhost.localdomain";
    }

    internal static async Task<SmtpClient> ConnectSmtpAsync(
        MailAccount account, CancellationToken cancellationToken)
    {
        var certificateCheck = new MailCertificateCheck();
        var smtp = new SmtpClient(new DebugProtocolLogger("SMTP"))
        {
            CheckCertificateRevocation = false,
            // Strict: only a certificate with no errors is accepted. This previously accepted
            // ANY certificate, which let anyone on the network impersonate the mail server.
            ServerCertificateValidationCallback = certificateCheck.Validate,
        };

        // Honour the account's Security setting, exactly like IMAP and POP3: SSL = implicit TLS
        // (SMTPS, normally port 465), TLS = STARTTLS (normally 587 or 25), None = plain
        // (upgraded to STARTTLS-required below while "Refuse unencrypted connections" is on).
        // This used to be derived from the port and silently ignored the setting. The sign-in
        // screen's auto-port keeps the two in step; a mismatch (e.g. TLS on 465, where the
        // server expects TLS immediately) fails with an error pointing at the account settings.
        var secureOpts = ToSecureSocketOptions(account.SmtpSecurity);
        // "Refuse unencrypted connections": Auto could silently fall back to plain text.
        secureOpts = MailConnectionPolicy.Apply(secureOpts);

        System.Diagnostics.Debug.WriteLine(
            $"[SMTP] Connecting to {account.SmtpHost}:{account.SmtpPort} security={secureOpts}");

        // Name used in the SMTP EHLO greeting. MailKit defaults to the device's host name
        // (e.g. "EHLO CORA-L"): a bare, non-domain name is a strong spam signal and exposes
        // the device name in the Received header of every message. Use the sender's domain.
        smtp.LocalDomain = SenderDomain(account.EmailAddress);

        var connectTask = smtp.ConnectAsync(
            account.SmtpHost, account.SmtpPort, secureOpts, cancellationToken);

        using var connectDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var connectTimeout = Task.Delay(Timeout.Infinite, connectDeadline.Token);

        if (await Task.WhenAny(connectTask, connectTimeout).ConfigureAwait(false) != connectTask)
        {
            throw new TimeoutException(
                $"SMTP connection to {account.SmtpHost}:{account.SmtpPort} " +
                $"(security={secureOpts}) timed out after 20 s. " +
                "Check that Security matches the port: SSL for 465, TLS for 587 or 25.");
        }

        try
        {
            await connectTask.ConfigureAwait(false);
        }
        catch (Exception ex) when (certificateCheck.ToException(
            "SMTP", account.SmtpHost, account.SmtpPort, account.EmailAddress, ex) is { } certificateError)
        {
            smtp.Dispose();
            throw certificateError;
        }
        catch (Exception ex) when (MailConnectionPolicy.ToException(
            ex, "SMTP", account.SmtpHost, account.SmtpPort, account.EmailAddress) is { } unencryptedError)
        {
            smtp.Dispose();
            throw unencryptedError;
        }

        // Never send the password over a plain-text connection while encryption is required.
        MailConnectionPolicy.EnsureSecure(smtp, "SMTP", account.SmtpHost, account.SmtpPort, account.EmailAddress);

        System.Diagnostics.Debug.WriteLine("[SMTP] Connected, authenticating");

        var authTask = AuthenticateAsync(smtp, account, cancellationToken);

        using var authDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var authTimeout = Task.Delay(Timeout.Infinite, authDeadline.Token);

        if (await Task.WhenAny(authTask, authTimeout).ConfigureAwait(false) != authTask)
        {
            throw new TimeoutException(
                $"SMTP authentication with {account.SmtpHost} timed out after 20 s.");
        }

        await authTask.ConfigureAwait(false);

        System.Diagnostics.Debug.WriteLine("[SMTP] Authenticated successfully");
        return smtp;
    }

    /// <summary>Builds an <see cref="EmailMessage"/> entirely from cached data.</summary>
    private static EmailMessage BuildMessageFromCache(
        uint uid, string folderName, StoredMailSummary? summary, StoredMailBody body)
    {
        var message = new EmailMessage
        {
            Uid = uid,
            FolderName = folderName,
            From = summary?.From ?? string.Empty,
            To = body.To,
            Subject = summary?.Subject ?? string.Empty,
            Date = summary?.Date ?? DateTimeOffset.MinValue,
            TextBody = body.TextBody,
            HtmlBody = body.HtmlBody,
            MessageId = summary?.MessageId ?? string.Empty,
            References = summary?.References ?? string.Empty,
        };

        // A picture the HTML shows through cid: goes with the email's pictures, not its attachments
        // (claude/plan-embedded-images.md).
        var referenced = InlineImages.ReferencedContentIds(body.HtmlBody);
        foreach (var attachment in body.Attachments)
        {
            var info = new AttachmentInfo
            {
                FolderName = folderName,
                Uid = uid,
                PartSpecifier = attachment.PartSpecifier,
                FileName = attachment.FileName,
                ContentType = attachment.ContentType,
                Size = attachment.Size,
                CachePath = attachment.CachePath,
                ContentId = attachment.ContentId,
            };
            if (attachment.ContentId.Length > 0 && referenced.Contains(attachment.ContentId))
                message.InlineImages.Add(info);
            else
                message.Attachments.Add(info);
        }

        return message;
    }

    /// <summary>
    /// Lightweight session for a POP3 message where all data (including attachments)
    /// is already served from the local cache/db; never reconnects to the server.
    /// </summary>
    private sealed class CachedMessageSession : IMessageSession
    {
        private readonly IMailSyncStore _syncStore;
        private readonly Func<string, Stream, CancellationToken, Task>? _fetchFromServer;

        public CachedMessageSession(
            EmailMessage message, IMailSyncStore syncStore,
            Func<string, Stream, CancellationToken, Task>? fetchFromServer = null)
        {
            Message = message;
            _syncStore = syncStore;
            _fetchFromServer = fetchFromServer;
        }

        public EmailMessage Message { get; }

        public async Task DownloadAttachmentAsync(
            string partSpecifier, Stream destination, CancellationToken cancellationToken = default)
        {
            var attachment = Message.Attachments.FirstOrDefault(a => a.PartSpecifier == partSpecifier)
                ?? Message.InlineImages.FirstOrDefault(a => a.PartSpecifier == partSpecifier);
            if (attachment is null)
                return;
            if (string.IsNullOrEmpty(attachment.CachePath))
            {
                // IMAP attachment over 5 MB: not saved with the message (claude/design-imap-headers-first.md).
                if (_fetchFromServer is not null)
                    await _fetchFromServer(partSpecifier, destination, cancellationToken).ConfigureAwait(false);
                return;
            }

            await using var source = _syncStore.OpenAttachment(attachment.CachePath);
            await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    /// <summary>
    /// Authenticates a connected MailKit client using either a password or an
    /// OAuth 2.0 (XOAUTH2) access token, refreshing the token first when needed.
    /// </summary>
    internal static async Task AuthenticateAsync(
        MailKit.MailService client, MailAccount account, CancellationToken cancellationToken)
    {
        if (account.IsOAuth)
        {
            await EnsureAccessTokenAsync(account, cancellationToken).ConfigureAwait(false);
            var oauth2 = new SaslMechanismOAuth2(account.EffectiveUserName, account.AccessToken);
            await client.AuthenticateAsync(oauth2, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            var userName = account.EffectiveUserName;
            var now = DateTime.UtcNow;
            if (PasswordPausedUntil(userName, account.Password, now) is { } pausedUntil)
                throw new MailPasswordRejectedException(userName, pausedUntil);
            try
            {
                await client.AuthenticateAsync(userName, account.Password, cancellationToken)
                    .ConfigureAwait(false);
                ForgetRejectedPassword(userName);
            }
            catch (AuthenticationException ex)
            {
                RecordRejectedPassword(userName, account.Password, now);
                if (IsGmailAppPasswordFailure(userName, ex))
                    throw new InvalidOperationException(
                        "Google rejected the password because this account requires an App Password " +
                        "(or sign-in with Google/OAuth). Generate one at " +
                        "https://myaccount.google.com/apppasswords and use it here instead of your " +
                        "regular Gmail password, or use \"Sign in with Google\" instead.",
                        ex);
                throw new MailPasswordRejectedException(userName, null, ex);
            }
            catch (Exception ex) when (IsGmailAppPasswordFailure(account.EffectiveUserName, ex))
            {
                throw new InvalidOperationException(
                    "Google rejected the password because this account requires an App Password " +
                    "(or sign-in with Google/OAuth). Generate one at " +
                    "https://myaccount.google.com/apppasswords and use it here instead of your " +
                    "regular Gmail password, or use \"Sign in with Google\" instead.",
                    ex);
            }
        }
    }

    // ---- A refused password isn't retried (Joe 2026-11-28) ------------------------------------
    // After the password was changed on the server, goCORA kept trying the old one in the
    // background on every device, and the host's firewall blocked Joe's whole home address
    // (all mail from it then failed with TLS errors). Once a server refuses a password, that same
    // password isn't sent again for RejectedPasswordPause; a different one (the user entered the
    // new password) is tried at once. Only a fingerprint is kept, in memory.

    internal static readonly TimeSpan RejectedPasswordPause = TimeSpan.FromMinutes(30);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Fingerprint, DateTime AtUtc)> _rejectedPasswords =
        new(StringComparer.OrdinalIgnoreCase);

    private static string PasswordFingerprint(string userName, string password) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes(userName.Trim().ToLowerInvariant() + "\n" + password)));

    internal static void RecordRejectedPassword(string userName, string password, DateTime nowUtc) =>
        _rejectedPasswords[userName.Trim()] = (PasswordFingerprint(userName, password), nowUtc);

    internal static void ForgetRejectedPassword(string userName) =>
        _rejectedPasswords.TryRemove(userName.Trim(), out _);

    /// <summary>When this exact password was refused less than <see cref="RejectedPasswordPause"/> ago: until when it's paused.</summary>
    internal static DateTime? PasswordPausedUntil(string userName, string password, DateTime nowUtc)
    {
        if (!_rejectedPasswords.TryGetValue(userName.Trim(), out var rejected)
            || rejected.Fingerprint != PasswordFingerprint(userName, password))
            return null;
        var until = rejected.AtUtc + RejectedPasswordPause;
        return nowUtc < until ? until : null;
    }

    /// <summary>
    /// Detects a Gmail account authentication failure that is most likely caused by using a
    /// regular account password instead of an App Password or OAuth 2.0 token. Gmail reports
    /// this clearly as "5.7.9 Application-specific password required" on SMTP, but on IMAP it
    /// often just closes the connection abruptly (surfacing as an IOException/"unexpectedly
    /// disconnected" from MailKit) instead of returning readable text, so for Gmail accounts
    /// any auth-adjacent failure while using a plain password is treated as this cause.
    /// </summary>
    private static bool IsGmailAppPasswordFailure(string userName, Exception ex)
    {
        if (!userName.EndsWith("@gmail.com", StringComparison.OrdinalIgnoreCase) &&
            !userName.EndsWith("@googlemail.com", StringComparison.OrdinalIgnoreCase))
            return false;

        return ex is MailKit.Security.AuthenticationException
            || ex is IOException
            || (ex.Message?.Contains("disconnected", StringComparison.OrdinalIgnoreCase) ?? false)
            || (ex.Message?.Contains("5.7.9", StringComparison.Ordinal) ?? false);
    }

    /// <summary>
    /// Refreshes the OAuth access token when it is missing, expired, or within a
    /// two-minute window of expiring, using the account's refresh token.
    /// </summary>
    internal static async Task EnsureAccessTokenAsync(
        MailAccount account, CancellationToken cancellationToken)
    {
        var needsRefresh =
            string.IsNullOrEmpty(account.AccessToken) ||
            account.AccessTokenExpiresUtc <= DateTimeOffset.UtcNow.AddMinutes(2);

        if (!needsRefresh || string.IsNullOrEmpty(account.RefreshToken) ||
            string.IsNullOrEmpty(account.OAuthTokenEndpoint))
        {
            return;
        }

        var parameters = new Dictionary<string, string>
        {
            ["client_id"] = account.OAuthClientId,
            ["refresh_token"] = account.RefreshToken,
            ["grant_type"] = "refresh_token",
        };
        if (!string.IsNullOrEmpty(account.OAuthClientSecret))
            parameters["client_secret"] = account.OAuthClientSecret;

        using var http = new HttpClient();
        using var content = new FormUrlEncodedContent(parameters);
        using var response = await http.PostAsync(account.OAuthTokenEndpoint, content, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        var token = await response.Content
            .ReadFromJsonAsync<OAuthTokenResponse>(cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidOperationException("Empty token response from the OAuth server.");

        if (!string.IsNullOrEmpty(token.AccessToken))
            account.AccessToken = token.AccessToken;
        if (!string.IsNullOrEmpty(token.RefreshToken))
            account.RefreshToken = token.RefreshToken;
        if (token.ExpiresIn > 0)
            account.AccessTokenExpiresUtc = DateTimeOffset.UtcNow.AddSeconds(token.ExpiresIn);
    }

    private sealed class OAuthTokenResponse
    {
        [JsonPropertyName("access_token")]
        public string? AccessToken { get; set; }

        [JsonPropertyName("refresh_token")]
        public string? RefreshToken { get; set; }

        [JsonPropertyName("expires_in")]
        public int ExpiresIn { get; set; }
    }

    internal static async Task<IMailFolder> OpenFolderAsync(
        ImapClient imap, string folderFullName, FolderAccess access, CancellationToken cancellationToken)
    {
        IMailFolder folder;
        if (string.IsNullOrWhiteSpace(folderFullName) ||
            folderFullName.Equals("INBOX", StringComparison.OrdinalIgnoreCase))
        {
            folder = imap.Inbox;
        }
        else
        {
            folder = await imap.GetFolderAsync(folderFullName, cancellationToken).ConfigureAwait(false);
        }

        await folder.OpenAsync(access, cancellationToken).ConfigureAwait(false);
        return folder;
    }

    private static IEnumerable<string> SplitAddresses(string addresses) =>
        (addresses ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    internal static SecureSocketOptions ToSecureSocketOptions(MailSecurity security) => security switch
    {
        MailSecurity.Ssl  => SecureSocketOptions.SslOnConnect,
        MailSecurity.Tls  => SecureSocketOptions.StartTls,
        _                 => SecureSocketOptions.None,
    };
}
