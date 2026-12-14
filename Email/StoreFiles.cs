namespace CORA.Data.Email;

/// <summary>
/// The on-disk layout of CORA's local stores, kept in one place: <see cref="SecureDataStores"/>
/// opens these files, <see cref="Backup.DatabaseBackupService"/> archives/restores them, and
/// <see cref="IDataStores.WipeAllAsync"/> deletes them. Adding a store means adding it here.
/// </summary>
internal static class StoreFiles
{
    public const string Tags = "tags.litedb";
    public const string MailSync = "mailsync.litedb";
    public const string Accounts = "accounts.litedb";
    public const string Contacts = "contacts.litedb";
    public const string TrustedImageSenders = "trustedImageSenders.litedb";
    public const string Blacklist = "blacklist.litedb";
    public const string AiAutonomy = "ai_autonomy.litedb";
    public const string HiddenFolders = "hidden_folders.litedb";
    public const string AiResultCache = "ai_result_cache.litedb";
    public const string FolderOrder = "folder_order.litedb";
    public const string SecureMessageKeys = "secure_message_keys.litedb";

    /// <summary>
    /// Sync bookkeeping. Belongs to this device, so it is deliberately not in <see cref="Databases"/>:
    /// no backup carries it. <see cref="IDataStores.WipeAllAsync"/> deletes it too.
    /// </summary>
    public const string SyncState = "sync_state.litedb";

    /// <summary>
    /// Addresses sent to that weren't contacts. Deliberately not in <see cref="Databases"/>: no
    /// backup carries it (subscribers' cloud sync does). <see cref="IDataStores.WipeAllAsync"/> deletes it too.
    /// </summary>
    public const string RecentRecipients = "recent_recipients.litedb";

    /// <summary>
    /// This device's cache of the shared pins and of contacts' identity records (Lite readiness R1,
    /// appendix C.16). Deliberately not in <see cref="Databases"/>: no backup carries it, so a restore
    /// can never roll pins back (readiness B9). <see cref="IDataStores.WipeAllAsync"/> deletes it too.
    /// </summary>
    public const string IdentityPins = "identity_pins.litedb";

    /// <summary>
    /// Mail waiting to merge after an online restore, and its attachments. Not in
    /// <see cref="Databases"/>: they exist only between the restore and the next start.
    /// </summary>
    public const string PendingLocalMail = "local_mail.litedb";
    public const string PendingMailAttachments = "local_mail_attachments";

    /// <summary>
    /// A restored backup's secure-email key file, set aside instead of replacing the live one
    /// (Lite R2 stage 6, readiness B9). Merged into <see cref="SecureMessageKeys"/> of the same
    /// folder at the next start, then deleted: keys are added, nothing on this device is replaced,
    /// and a recorded identity (B8) never goes back to "first contact". Not in <see cref="Databases"/>.
    /// </summary>
    public const string RestoredSecureMessageKeys = "restore_secure_message_keys.litedb";
    /// <summary>Subdirectory of the app data directory holding synced (POP3) attachments.</summary>
    public const string AttachmentsDirectory = "mail_attachments";

    /// <summary>
    /// Subdirectory of the app data directory holding message text, one encrypted file per message
    /// (claude/design-mail-body-files.md). Not in <see cref="Databases"/>: the per-account and
    /// online backups carry the text in their exported mail file; the full backup takes this folder
    /// along (step 6). <see cref="IDataStores.WipeAllAsync"/> deletes it.
    /// </summary>
    public const string BodiesDirectory = "mail_bodies";

    /// <summary>Every encrypted database file, in the order they are opened/archived.</summary>
    public static readonly string[] Databases =
    [
        Tags,
        MailSync,
        Accounts,
        Contacts,
        TrustedImageSenders,
        Blacklist,
        AiAutonomy,
        HiddenFolders,
        AiResultCache,
        FolderOrder,
        SecureMessageKeys,
    ];
}
