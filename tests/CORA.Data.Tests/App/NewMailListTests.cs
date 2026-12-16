using CORA.App.Services;
using CORA.Data.Email;

namespace CORA.Data.Tests.App;

/// <summary>The New list (claude/plan-new-folder.md, stage 2); NewMailList is linked from CORA.App.</summary>
public class NewMailListTests
{
   private const string A = "a@example.com";
   private const string B = "b@example.com";

   private static EmailSummary Mail(uint uid, int minutesAgo, bool read = false, string folder = "INBOX") => new()
   {
      Uid = uid,
      FolderName = folder,
      Subject = $"m{uid}",
      Date = new DateTimeOffset(2026, 12, 16, 12, 0, 0, TimeSpan.Zero).AddMinutes(-minutesAgo),
      IsRead = read,
   };

   private static NewMailInbox Inbox(string account, params EmailSummary[] messages) => new(account, messages);

   [Fact]
   public void Snapshot_takes_only_unread_mail()
   {
      var rows = NewMailList.Snapshot([Inbox(A, Mail(1, 5), Mail(2, 4, read: true)), Inbox(B, Mail(1, 3))]);

      Assert.Equal(2, rows.Count);
      Assert.Contains(rows, r => r.AccountKey == A && r.Message.Uid == 1);
      Assert.Contains(rows, r => r.AccountKey == B && r.Message.Uid == 1);   // same uid, other account: both kept
   }

   [Fact]
   public void Groups_follow_the_menu_order_and_put_the_newest_first()
   {
      var rows = NewMailList.Snapshot([Inbox(B, Mail(7, 1)), Inbox(A, Mail(1, 30), Mail(2, 10), Mail(3, 20))]);

      var groups = NewMailList.Group(rows, [A, B]);

      Assert.Equal(new[] { A, B }, groups.Select(g => g.Key));
      Assert.Equal(new[] { 2u, 3u, 1u }, groups[0].Items.Select(m => m.Uid));
   }

   [Fact]
   public void Accounts_not_in_the_menu_order_come_last()
   {
      var rows = NewMailList.Snapshot([Inbox("z@example.com", Mail(1, 1)), Inbox(B, Mail(2, 1))]);

      Assert.Equal(new[] { B, "z@example.com" }, NewMailList.Group(rows, [A, B]).Select(g => g.Key));
   }

   [Fact]
   public void A_read_message_stays_while_in_New()
   {
      var shown = NewMailList.Snapshot([Inbox(A, Mail(1, 5), Mail(2, 4))]);
      var row = shown.Single(r => r.Message.Uid == 1);

      var merged = NewMailList.Merge(shown, [Inbox(A, Mail(1, 5, read: true), Mail(2, 4))], [A]);

      Assert.Equal(2, merged.Count);
      Assert.Same(row.Message, merged.Single(r => r.Message.Uid == 1).Message);   // same object: the list doesn't jump
      Assert.True(row.Message.IsRead);
   }

   [Fact]
   public void Coming_back_to_New_drops_the_read_ones()
   {
      var rows = NewMailList.Snapshot([Inbox(A, Mail(1, 5, read: true), Mail(2, 4))]);

      Assert.Equal(new[] { 2u }, rows.Select(r => r.Message.Uid));
   }

   [Fact]
   public void New_mail_is_added_into_its_group()
   {
      var shown = NewMailList.Snapshot([Inbox(A, Mail(1, 10)), Inbox(B, Mail(5, 10))]);

      var merged = NewMailList.Merge(shown, [Inbox(A, Mail(1, 10), Mail(2, 1)), Inbox(B, Mail(5, 10))], [A, B]);
      var groups = NewMailList.Group(merged, [A, B]);

      Assert.Equal(new[] { 2u, 1u }, groups[0].Items.Select(m => m.Uid));
      Assert.Equal(new[] { 5u }, groups[1].Items.Select(m => m.Uid));
   }

   [Fact]
   public void Read_mail_that_arrives_is_not_added()
   {
      var shown = NewMailList.Snapshot([Inbox(A, Mail(1, 10))]);

      var merged = NewMailList.Merge(shown, [Inbox(A, Mail(1, 10), Mail(2, 1, read: true))], [A]);

      Assert.Equal(new[] { 1u }, merged.Select(r => r.Message.Uid));
   }

   [Fact]
   public void A_message_gone_from_its_inbox_leaves()
   {
      var shown = NewMailList.Snapshot([Inbox(A, Mail(1, 10), Mail(2, 5))]);

      var merged = NewMailList.Merge(shown, [Inbox(A, Mail(2, 5))], [A]);

      Assert.Equal(new[] { 2u }, merged.Select(r => r.Message.Uid));
   }

   [Fact]
   public void An_account_that_could_not_be_read_keeps_its_rows()
   {
      var shown = NewMailList.Snapshot([Inbox(A, Mail(1, 10)), Inbox(B, Mail(2, 5))]);

      var merged = NewMailList.Merge(shown, [Inbox(A, Mail(1, 10))], [A, B]);

      Assert.Contains(merged, r => r.AccountKey == B && r.Message.Uid == 2);
   }

   [Fact]
   public void A_removed_account_loses_its_rows()
   {
      var shown = NewMailList.Snapshot([Inbox(A, Mail(1, 10)), Inbox(B, Mail(2, 5))]);

      var merged = NewMailList.Merge(shown, [Inbox(A, Mail(1, 10))], [A]);

      Assert.DoesNotContain(merged, r => r.AccountKey == B);
   }

   [Fact]
   public void The_filter_applies_inside_the_groups()
   {
      var shown = NewMailList.Snapshot([Inbox(A, Mail(1, 10), Mail(2, 5))]);
      shown[0].Message.IsRead = true;

      var groups = NewMailList.Group(shown, [A], m => !m.IsRead);

      Assert.Equal(new[] { 2u }, groups.Single().Items.Select(m => m.Uid));
   }

   [Theory]
   [InlineData("joe@example.com", "Joe", "Joe")]
   [InlineData("joe@example.com", "", "")]
   [InlineData("joe@example.com", null, "")]
   [InlineData("joe@example.com", " JOE@example.com ", "")]
   public void The_header_name_is_left_out_when_it_adds_nothing(string address, string? name, string expected) =>
      Assert.Equal(expected, NewMailList.HeaderName(address, name));

   [Fact]
   public void The_account_key_is_trimmed_lower_case() =>
      Assert.Equal("joe@example.com", NewMailList.AccountKey(" Joe@Example.com "));
}
