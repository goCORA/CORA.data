using CORA.Data.Email;
using MailKit;

namespace CORA.Data.Tests.Email;

/// <summary>
/// IMAP headers first (claude/design-imap-headers-first.md): a sync lists messages, and the
/// newest 500 per folder (all with Keep all mail) are saved in full in the background.
/// </summary>
public class HeadersFirstTests
{
   private static StoredMailSummary Mail(uint uid, bool localOnly = false) =>
      new() { Uidl = uid.ToString(), Uid = uid, IsLocalOnly = localOnly };

   [Fact]
   public void Only_the_newest_500_are_saved_newest_first()
   {
      var summaries = Enumerable.Range(1, 800).Select(i => Mail((uint)i)).ToList();
      var missing = summaries.Select(s => s.Uidl).ToHashSet();

      var (pending, total) = MailKitEmailService.PlanBodyFill(summaries, missing, new HashSet<string>(), keepAll: false);

      Assert.Equal(500, total);
      Assert.Equal(500, pending.Count);
      Assert.Equal(800u, pending[0]);
      Assert.Equal(301u, pending[^1]);
   }

   [Fact]
   public void Phones_save_the_newest_100()
   {
      var summaries = Enumerable.Range(1, 800).Select(i => Mail((uint)i)).ToList();
      var missing = summaries.Select(s => s.Uidl).ToHashSet();

      var (pending, total) = MailKitEmailService.PlanBodyFill(summaries, missing, new HashSet<string>(), keepAll: false, newest: 100);

      Assert.Equal(100, total);
      Assert.Equal(800u, pending[0]);
      Assert.Equal(701u, pending[^1]);
   }

   [Fact]
   public void Keep_all_mail_saves_everything()
   {
      var summaries = Enumerable.Range(1, 800).Select(i => Mail((uint)i)).ToList();
      var missing = summaries.Select(s => s.Uidl).ToHashSet();

      var (pending, total) = MailKitEmailService.PlanBodyFill(summaries, missing, new HashSet<string>(), keepAll: true);

      Assert.Equal(800, total);
      Assert.Equal(800, pending.Count);
   }

   [Fact]
   public void Saved_skipped_and_local_only_messages_are_not_downloaded()
   {
      var summaries = new List<StoredMailSummary> { Mail(1), Mail(2), Mail(3), Mail(4, localOnly: true) };
      var missing = new HashSet<string> { "1", "3", "4" };   // 2 is saved already
      var skipped = new HashSet<string> { "3" };              // gone from the server earlier in this run

      var (pending, total) = MailKitEmailService.PlanBodyFill(summaries, missing, skipped, keepAll: false);

      Assert.Equal(3, total);   // local-only mail isn't counted
      Assert.Equal(new uint[] { 1 }, pending);
   }

   [Fact]
   public void A_base64_part_is_about_three_quarters_of_its_size_on_the_server()
   {
      var part = new BodyPartBasic { ContentTransferEncoding = "base64", Octets = 8_000_000 };
      Assert.Equal(6_000_000, MailKitEmailService.DecodedSize(part));
      Assert.True(MailKitEmailService.DecodedSize(part) > MailKitEmailService.MaxSavedAttachmentBytes);
   }

   [Fact]
   public void Other_parts_keep_their_size()
   {
      var part = new BodyPartBasic { ContentTransferEncoding = "7bit", Octets = 1200 };
      Assert.Equal(1200, MailKitEmailService.DecodedSize(part));
   }
}
