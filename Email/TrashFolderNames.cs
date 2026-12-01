namespace CORA.Data.Email;

/// <summary>
/// Names a mail server's deleted-items folder commonly has, for servers that don't flag it with
/// IMAP SPECIAL-USE \Trash (most do: Gmail, Outlook, SmarterMail…), and goCORA's own POP3 "Trash".
/// Deleting a message elsewhere moves it there; deleting it there is permanent (Joe 2026-12-01).
/// </summary>
public static class TrashFolderNames
{
    private static readonly string[] Names =
    [
        "Trash", "Deleted Items", "Deleted Messages", "Deleted", "Bin",
        "Corbeille", "Éléments supprimés", "Papelera", "Elementos eliminados",
    ];

    /// <summary>True when <paramref name="folderFullName"/>'s last part is one of those names.</summary>
    public static bool IsTrashName(string? folderFullName)
    {
        if (string.IsNullOrWhiteSpace(folderFullName))
            return false;
        var name = folderFullName.Split('/', '.').Last().Trim();
        return Names.Any(n => n.Equals(name, StringComparison.OrdinalIgnoreCase));
    }
}
