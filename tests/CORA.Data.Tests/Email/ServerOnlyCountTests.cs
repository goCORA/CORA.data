using CORA.Data.Email;

namespace CORA.Data.Tests.Email;

/// <summary>
/// "Load more" fetches older IMAP mail from the server once everything cached is shown; it relies
/// on how many messages a sync leaves on the server (a sync lists at most 500, newest first; MaxHeadersPerSync).
/// </summary>
public class ServerOnlyCountTests
{
   [Fact]
   public void A_new_device_with_a_large_folder_leaves_the_older_mail_on_the_server()
   {
      // 230 messages not downloaded yet; this sync takes the newest 50.
      Assert.Equal(180, MailKitEmailService.ServerOnlyAfterSync(needingFetch: 230, fetching: 50));
   }

   [Fact]
   public void The_last_batch_leaves_nothing_on_the_server()
   {
      Assert.Equal(0, MailKitEmailService.ServerOnlyAfterSync(needingFetch: 30, fetching: 30));
   }

   [Fact]
   public void Nothing_to_download_means_nothing_on_the_server()
   {
      Assert.Equal(0, MailKitEmailService.ServerOnlyAfterSync(needingFetch: 0, fetching: 0));
   }

   [Fact]
   public void Never_negative()
   {
      Assert.Equal(0, MailKitEmailService.ServerOnlyAfterSync(needingFetch: 3, fetching: 5));
   }
}
