using CORA.Data.Email;

namespace CORA.Data.Tests.Email;

public class TrashFolderNamesTests
{
    [Theory]
    [InlineData("Trash")]
    [InlineData("Deleted Items")]
    [InlineData("deleted items")]
    [InlineData("INBOX/Trash")]
    [InlineData("INBOX.Deleted Messages")]
    [InlineData("Corbeille")]
    [InlineData("Papelera")]
    public void Usual_Deleted_Items_Names_Are_Recognised(string name) =>
        Assert.True(TrashFolderNames.IsTrashName(name));

    [Theory]
    [InlineData("INBOX")]
    [InlineData("Sent")]
    [InlineData("Junk")]
    [InlineData("Trash talk")]
    [InlineData("Deleted Items/Archive")]
    [InlineData("")]
    [InlineData(null)]
    public void Other_Folders_Are_Not(string? name) =>
        Assert.False(TrashFolderNames.IsTrashName(name));
}
