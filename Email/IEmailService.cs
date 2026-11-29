namespace CORA.Data.Email;

/// <summary>
/// A live view over a single message that keeps its IMAP connection open so
/// attachments can be streamed on demand. Dispose to release the connection.
/// </summary>
public interface IMessageSession : IAsyncDisposable
{
    /// <summary>The loaded message (headers + body, without attachment bytes).</summary>
    EmailMessage Message { get; }

    /// <summary>Streams the given attachment part into <paramref name="destination"/>.</summary>
    Task DownloadAttachmentAsync(
        string partSpecifier, Stream destination, CancellationToken cancellationToken = default);
}

/// <summary>
/// Abstraction over an email backend (IMAP for reading, SMTP for sending).
/// A single instance holds all signed-in accounts and tracks the active one.
/// </summary>
public interface IEmailService
{
    /// <summary>Raised whenever <see cref="CurrentAccount"/> changes.</summary>
    event EventHandler? CurrentAccountChanged;

    /// <summary>Raised whenever folder metadata (counts/unread) may have changed.</summary>
    event EventHandler? FoldersChanged;

    /// <summary>An account was added to or removed from <see cref="Accounts"/>. May be raised on any thread.</summary>
    event EventHandler? AccountsChanged;

    /// <summary>
    /// An account with no saved folder list got its folder names saved, before their counts (the
    /// argument is the account's address, lower case). The side menu shows them at once instead of
    /// waiting for the whole listing (Joe 2026-11-29). Raised on a background thread.
    /// </summary>
    event EventHandler<string>? FolderNamesListed { add { } remove { } }

    /// <summary>
    /// Lists the account's folders in the background if they were never listed on this device and
    /// the account can sign in (has a password, or a Microsoft sign-in): called when an account
    /// joins, and again when its password arrives (sync, the password pop-up).
    /// </summary>
    void ListFoldersAheadIfNeeded(MailAccount account) { }

    /// <summary>
    /// IMAP: how far the background saving of a folder's full copies has got (headers first,
    /// claude/design-imap-headers-first.md). Raised on a background thread; Saved == Total when done.
    /// </summary>
    event EventHandler<MailDownloadStatus>? MailDownloadProgress;

    /// <summary>
    /// Set by the app: for an account key (lower-case address), whether this device keeps all of
    /// that account's mail now (Keep all mail on this device, and on phones only on Wi-Fi). Null or
    /// false: the newest 500 messages per folder are saved in full, older ones when opened.
    /// </summary>
    Func<string, bool>? KeepAllMailLookup { get; set; }

    /// <summary>
    /// Holds the background downloads (listing and saving messages) for <paramref name="duration"/>,
    /// e.g. while the user scrolls: on phones they make the screen stutter. Called often; cheap.
    /// </summary>
    void PauseBackgroundDownloads(TimeSpan duration) { }

    /// <summary>Ends a pause at once (e.g. goCORA back on screen after <c>PauseBackgroundDownloads</c> on sleep).</summary>
    void ResumeBackgroundDownloads() { }

    /// <summary>
    /// The folder on screen: only its background saving runs (Keep all mail accounts excepted), so a
    /// phone never downloads several folders at once (Joe 2026-11-28). Null: none.
    /// </summary>
    void SetForegroundFolder(string? accountKey, string? folderFullName) { }

    /// <summary>How many of a folder's newest messages are saved in full in the background (default 500; phones 100).</summary>
    int SavedInFullCount { get => 500; set { } }

    /// <summary>Set by the app: whether background saving may run now (phones: Wi-Fi only). Null: always.</summary>
    Func<bool>? BackgroundDownloadsAllowed { get => null; set { } }

    /// <summary>
    /// An IMAP account that used to be POP3: how many messages this device still has from then
    /// that the server no longer has (device-only Inbox mail, and goCORA's POP3 folders). 0 for POP3.
    /// </summary>
    Task<int> CountPop3LeftoversAsync(MailAccount account, CancellationToken cancellationToken = default);

    /// <summary>
    /// Keeps that mail in the device-only folder "From POP3" (<paramref name="keep"/>), or deletes
    /// it from this device. Returns how many messages it handled.
    /// </summary>
    Task<int> SettlePop3LeftoversAsync(MailAccount account, bool keep, CancellationToken cancellationToken = default);

    /// <summary>The account currently active, or null.</summary>
    MailAccount? CurrentAccount { get; }

    /// <summary>All accounts that have been signed in during this session.</summary>
    IReadOnlyList<MailAccount> Accounts { get; }

    bool IsSignedIn { get; }

    /// <summary>Validates the account by connecting to both IMAP and SMTP, then adds it to <see cref="Accounts"/>.</summary>
    Task SignInAsync(MailAccount account, CancellationToken cancellationToken = default);

    /// <summary>
    /// Signs in once to the account's incoming server with <paramref name="newPassword"/>; when the
    /// server accepts it, the account uses it from now on (incoming and outgoing). Throws (a refused
    /// sign-in, a connection problem) when it doesn't, and the account keeps its old password. The
    /// caller saves the account. Not for accounts that sign in with Google or Microsoft.
    /// </summary>
    Task ChangePasswordAsync(MailAccount account, string newPassword, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    /// <summary>
    /// Moves saved message text out of the database into its own encrypted files
    /// (claude/design-mail-body-files.md, steps 4 and 6: IMAP first, then all mail).
    /// </summary>
    Task<int> MoveSavedMailIntoFilesAsync(Func<Task>? waitForQuiet = null, CancellationToken cancellationToken = default) =>
        Task.FromResult(0);

    /// <summary>
    /// Registers an account without validating server connectivity.
    /// Use when credentials are saved manually and a live connection is not required.
    /// </summary>
    void AddAccount(MailAccount account);

    /// <summary>
    /// Same as <see cref="AddAccount(MailAccount)"/>, but puts the account at <paramref name="position"/>
    /// in <see cref="Accounts"/> (clamped to the list). Used by Undo to put a removed account back where it was.
    /// </summary>
    void AddAccount(MailAccount account, int position);

    /// <summary>
    /// OAuth accounts: renews the sign-in token if it has expired or is about to (one call to the
    /// provider's token service; no mail-server connection). Returns true when the account's
    /// tokens changed, so the caller can save them. Never switches or adds accounts.
    /// </summary>
    Task<bool> RefreshSignInTokenAsync(MailAccount account, CancellationToken cancellationToken = default);

    /// <summary>Removes the current account from <see cref="Accounts"/> and switches to another if available.</summary>
    void SignOut();

    /// <summary>Switches the active account without disconnecting others.</summary>
    void SwitchAccount(MailAccount account);

    /// <summary>Removes the specified account from <see cref="Accounts"/>. If it was the current account, switches to another or clears.</summary>
    void RemoveAccount(MailAccount account);

    /// <summary>Deactivate the given account as the active account without removing its saved credentials.</summary>
    void DeactivateAccount(MailAccount account);

    /// <summary>
    /// Runs the mailbox actions awaited inside the returned scope (delete, move, junk, read state,
    /// flags) on <paramref name="account"/> instead of <see cref="CurrentAccount"/>, without switching
    /// accounts and without raising <see cref="CurrentAccountChanged"/>. Used by Undo: an action the
    /// user can still undo runs a few seconds later, when they may have switched to another account.
    /// The scope covers only the code that awaits inside it (async-local), so other work running at
    /// the same time keeps using the current account. Dispose the scope when the action is done.
    /// </summary>
    IDisposable UseAccount(MailAccount account);

    Task<IReadOnlyList<MailFolderInfo>> GetFoldersAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Same as <see cref="GetFoldersAsync(CancellationToken)"/> but fetches folders for the
    /// given account explicitly, without relying on (or mutating) <see cref="CurrentAccount"/>.
    /// Use this when fetching folders for an account that may not be the active one (e.g. to
    /// populate a multi-account flyout), so concurrent fetches for different accounts cannot
    /// race on the shared current-account state.
    /// </summary>
    Task<IReadOnlyList<MailFolderInfo>> GetFoldersAsync(MailAccount account, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates a new top-level folder on the server for the current (IMAP) account.
    /// Throws <see cref="NotSupportedException"/> for POP3 accounts, which have no
    /// server-side folders.
    /// </summary>
    Task CreateFolderAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the given folder from the server for the current (IMAP) account. Refuses to
    /// delete well-known system/virtual folders (Inbox, Sent, Junk, Trash). Throws
    /// <see cref="NotSupportedException"/> for POP3 accounts, which have no server-side folders.
    /// </summary>
    Task DeleteFolderAsync(string folderFullName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Renames the given folder. For IMAP accounts this renames the folder on the server.
    /// For POP3 accounts only user-created custom folders may be renamed (there is no
    /// server to rename them on); the app's cached messages under that folder are moved
    /// along with the rename. Refuses to rename well-known system/virtual folders
    /// (Inbox, Sent, Junk, Trash).
    /// </summary>
    Task RenameFolderAsync(string folderFullName, string newName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the last-known folder list for the current account from the local cache,
    /// without contacting the server. Used to populate the Shell flyout instantly when an
    /// account is expanded; callers should follow up with <see cref="GetFoldersAsync"/> to
    /// refresh the list in the background.
    /// </summary>
    Task<IReadOnlyList<MailFolderInfo>> GetCachedFoldersAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Same as <see cref="GetCachedFoldersAsync(CancellationToken)"/> but reads the cache for
    /// the given account explicitly, without relying on <see cref="CurrentAccount"/>.
    /// </summary>
    Task<IReadOnlyList<MailFolderInfo>> GetCachedFoldersAsync(MailAccount account, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the message list for the given folder. Both POP3 and IMAP accounts read
    /// straight from the local cache/db (no network round-trip); use
    /// <see cref="SyncFolderAsync"/> to refresh the cache from the server.
    /// </summary>
    /// <param name="folderFullName">The folder to read messages from.</param>
    /// <param name="take">The maximum number of messages to return, starting after <paramref name="skip"/>.</param>
    /// <param name="skip">The number of newest-first cached messages to skip, for paging ("Load More").</param>
    Task<IReadOnlyList<EmailSummary>> GetMessagesAsync(
        string folderFullName, int take = 50, int skip = 0, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the total number of cached messages for the given folder, used to determine
    /// whether a "Load More" action should be offered.
    /// </summary>
    Task<int> GetMessageCountAsync(
        string folderFullName, CancellationToken cancellationToken = default);

    /// <summary>
    /// How many messages of the folder are on the server but not downloaded here yet, as of this
    /// session's last sync of that folder (0 when unknown or none). An IMAP sync downloads at most
    /// 50 messages per run, newest first, so a new device starts with only the newest mail;
    /// "Load more" uses this to fetch the older mail once everything stored here is shown.
    /// POP3 syncs download everything, so this is always 0 for POP3.
    /// </summary>
    int GetServerOnlyCount(string folderFullName) => 0;

    /// <summary>
    /// IMAP "Load more": lists the mail just older than the oldest saved message of the folder (50
    /// at once, the rest of 500 in the background). False for POP3 (it downloads everything).
    /// </summary>
    Task<bool> ListOlderMailAsync(string folderFullName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Connects to the server (POP3 via UIDL, IMAP via UID), diffs the server's message
    /// identifiers against the local cache and brings in what's new. IMAP (headers first):
    /// the first sync of a folder lists its newest 500 (50 at once, the rest in the background);
    /// later syncs only mail newer than the newest saved message — older mail comes from
    /// <see cref="ListOlderMailAsync"/>. Returns true if something changed.
    /// </summary>
    Task<bool> SyncFolderAsync(
        string folderFullName, CancellationToken cancellationToken = default);

    Task<EmailMessage> GetMessageAsync(
        string folderFullName, uint uid, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a message and keeps the underlying IMAP connection/folder open for the
    /// lifetime of the returned session, so repeated attachment downloads reuse it.
    /// Dispose the session when done (e.g. when leaving the detail view).
    /// </summary>
    Task<IMessageSession> OpenMessageAsync(
        string folderFullName, uint uid, CancellationToken cancellationToken = default);

    /// <summary>
    /// Streams a single attachment's decoded content into <paramref name="destination"/>
    /// without buffering the whole payload in memory.
    /// </summary>
    Task DownloadAttachmentAsync(
        string folderFullName, uint uid, string partSpecifier, Stream destination,
        CancellationToken cancellationToken = default);

    Task DeleteMessageAsync(
        string folderFullName, uint uid, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes multiple messages using a single connection for the whole batch instead
    /// of reconnecting per message, which is significantly faster for both IMAP (one
    /// UID set expunge) and POP3 (one session, N DELE commands, one QUIT/expunge).
    /// </summary>
    Task DeleteMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves a message to Junk/Spam. For IMAP accounts this moves the message on the
    /// server to its junk/spam folder: the one flagged \Junk by the server, else a folder with a
    /// well-known name such as "Junk", "Junk Mail" or "Spam" (see JunkFolderDetection). For
    /// POP3 accounts, which have no server-side folders, the message is moved locally
    /// into a virtual "Junk" folder in the local cache/db (see <see cref="GetFoldersAsync"/>).
    /// </summary>
    Task MoveToJunkAsync(
        string folderFullName, uint uid, CancellationToken cancellationToken = default);

    /// <summary>Moves multiple messages to Junk/Spam using a single connection for the whole batch.</summary>
    Task MoveToJunkMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, CancellationToken cancellationToken = default);

    /// <summary>
    /// Blacklists the given sender's email address and immediately moves the specified
    /// message to Junk/Spam. Future synced mail from this sender is auto-routed to Junk.
    /// </summary>
    Task BlacklistSenderAsync(
        string folderFullName, uint uid, string senderEmail, CancellationToken cancellationToken = default);

    /// <summary>
    /// Blacklists the domain of the given sender's email address and immediately moves the
    /// specified message to Junk/Spam. Future synced mail from this domain is auto-routed
    /// to Junk.
    /// </summary>
    Task BlacklistDomainAsync(
        string folderFullName, uint uid, string senderEmail, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves multiple messages from one folder to another. For IMAP accounts this
    /// moves the messages on the server; for POP3 accounts this updates the local
    /// cache to place the message under the destination virtual folder.
    /// <para>
    /// A move into the Inbox that the user made themselves (<paramref name="initiatedByAi"/>
    /// false) is remembered, so auto-junk never moves that mail out again even if its sender is
    /// still blocked. Callers must pass true for anything the AI assistant did, and never for a
    /// human tap (same rule as <c>IEmailActionGateway</c>).
    /// </para>
    /// </summary>
    Task MoveMessagesAsync(
        string sourceFolderFullName, IEnumerable<uint> uids, string destinationFolderFullName,
        bool initiatedByAi = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves multiple messages out of Junk/Spam back to the Inbox using a single connection
    /// for the whole batch. For POP3 accounts this moves the cached rows from the local
    /// virtual "Junk" folder back to "INBOX". For IMAP accounts this moves the messages on
    /// the server from the current folder back to the Inbox. Unless <paramref name="initiatedByAi"/>
    /// is true, the user's decision is remembered so auto-junk does not undo it (see
    /// <see cref="MoveMessagesAsync"/>).
    /// </summary>
    Task MoveToInboxMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, bool initiatedByAi = false, CancellationToken cancellationToken = default);

    Task SetReadStateAsync(
        string folderFullName, uint uid, bool isRead, CancellationToken cancellationToken = default);

    /// <summary>Sets the read state for multiple messages using a single connection for the whole batch.</summary>
    Task SetReadStateMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, bool isRead, CancellationToken cancellationToken = default);

    /// <summary>Sets the local "flagged/important" state for a single message.</summary>
    Task SetImportantAsync(
        string folderFullName, uint uid, bool isImportant, CancellationToken cancellationToken = default);

    /// <summary>Sets the local "flagged/important" state for multiple messages.</summary>
    Task SetImportantMessagesAsync(
        string folderFullName, IEnumerable<uint> uids, bool isImportant, CancellationToken cancellationToken = default);

    Task SendMessageAsync(OutgoingMessage message, CancellationToken cancellationToken = default);

    /// <summary>
    /// goCORA mailbox registration: looks in <paramref name="account"/>'s inbox (and junk folder) on the
    /// server for goCORA's verification-code emails (from noreply@gocora.com, subject
    /// "goCORA verification code: 123456", header X-goCORA-Verify: 1), deletes every one it finds and
    /// returns the code of the newest one received after <paramref name="sentAfter"/>, or null.
    /// Works on any account, not only the current one.
    /// </summary>
    Task<string?> FindVerificationCodeAsync(MailAccount account, DateTimeOffset sentAfter, CancellationToken cancellationToken = default);
}

/// <summary>Background saving of an IMAP folder's messages: <paramref name="Saved"/> of <paramref name="Total"/>.</summary>
public sealed record MailDownloadStatus(string AccountKey, string Folder, int Saved, int Total)
{
    public bool IsDone => Saved >= Total;
}
