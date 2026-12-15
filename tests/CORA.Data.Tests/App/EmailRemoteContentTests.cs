using System.Text.Json;
using CORA.App.Services;

namespace CORA.Data.Tests.App;

/// <summary>Outside content of emails (claude/plan-email-images.md, revised 15 Dec); EmailRemoteContent and MessageCacheCleanup are linked from CORA.App.</summary>
public class EmailRemoteContentTests
{
   [Theory]
   [InlineData("https://www.bmo.com/icons/compass-24.png", true)]
   [InlineData("http://example.com/a.png", true)]
   [InlineData("HTTPS://EXAMPLE.COM/A.PNG", true)]
   [InlineData("file:///data/user/0/com.gocora.app/cache/message_1_1.html", false)]
   [InlineData("data:image/png;base64,AAAA", false)]
   [InlineData("about:blank", false)]
   [InlineData(null, false)]
   public void Remote_means_http_or_https(string? url, bool expected) =>
      Assert.Equal(expected, EmailRemoteContent.IsRemote(url));

   [Fact]
   public void Blocked_refuses_every_outside_request_and_nothing_local()
   {
      Assert.True(EmailRemoteContent.ShouldBlock("https://www.bmo.com/logo.png", RemoteContentMode.Blocked));
      Assert.True(EmailRemoteContent.ShouldBlock("https://fonts.example.com/font.woff2", RemoteContentMode.Blocked));
      Assert.False(EmailRemoteContent.ShouldBlock("file:///cache/message_1_1.html", RemoteContentMode.Blocked));
   }

   [Fact]
   public void Allowed_lets_images_through_but_not_known_trackers()
   {
      Assert.False(EmailRemoteContent.ShouldBlock("https://www.bmo.com/logo.png", RemoteContentMode.ImagesAllowed));
      Assert.False(EmailRemoteContent.ShouldBlock("https://bmo.bynder.com/transform/abc/alert-48", RemoteContentMode.ImagesAllowed));
      Assert.True(EmailRemoteContent.ShouldBlock("https://mailtrack.io/trace/mail/abc.png", RemoteContentMode.ImagesAllowed));
      Assert.False(EmailRemoteContent.ShouldBlock("file:///cache/a.png", RemoteContentMode.ImagesAllowed));
   }

   [Theory]
   [InlineData("https://mailtrack.io/trace/mail/123.png")]
   [InlineData("https://t.yesware.com/t/abc/open.gif")]
   [InlineData("https://t.sidekickopen01.com/e1t/o/abc")]
   [InlineData("https://example.us1.list-manage.com/track/open.php?u=1&id=2")]
   [InlineData("https://u123.ct.sendgrid.net/wf/open?upn=abc")]
   [InlineData("https://cl.s7.exct.net/open.aspx?ffcb10-abc")]
   [InlineData("https://r20.rs6.net/on.jsp?a=1")]
   [InlineData("https://track.hubspot.com/__ptq.gif?a=1")]
   public void Known_trackers(string url) => Assert.True(EmailRemoteContent.IsKnownTracker(url));

   [Theory]
   [InlineData("https://www.bmo.com/icons/email-templates/compass-24.png")]
   [InlineData("https://image.e-news.bmo.com/lib/fe98/m/1/7b28.png")]
   [InlineData("https://notmailtrack.io/logo.png")]          // only the host and its subdomains
   [InlineData("https://cdn.example.com/opening-hours.png")]
   [InlineData("not a url")]
   public void Ordinary_images_are_not_trackers(string url) => Assert.False(EmailRemoteContent.IsKnownTracker(url));

   [Theory]
   [InlineData("<div style=\"background-image:url('https://x.com/bg.jpg')\">", true)]
   [InlineData("<style>@import url(//fonts.example.com/a.css);</style>", true)]
   [InlineData("<link rel=\"stylesheet\" href=\"https://x.com/a.css\">", true)]
   [InlineData("<td background=\"http://x.com/bg.gif\">", true)]
   [InlineData("<div style=\"background:url(data:image/png;base64,AAAA)\">", false)]
   [InlineData("<a href=\"https://x.com\">link</a><img src=\"cid:part1\">", false)]
   public void Finds_outside_styling(string html, bool expected) =>
      Assert.Equal(expected, EmailRemoteContent.HasRemoteStyling(html));

   [Fact]
   public void WebKit_rules_block_everything_or_only_trackers()
   {
      using var blocked = JsonDocument.Parse(EmailRemoteContent.ContentRuleListJson(RemoteContentMode.Blocked));
      var rule = Assert.Single(blocked.RootElement.EnumerateArray());
      Assert.Equal("^https?://", rule.GetProperty("trigger").GetProperty("url-filter").GetString());
      Assert.Equal("block", rule.GetProperty("action").GetProperty("type").GetString());

      using var trackers = JsonDocument.Parse(EmailRemoteContent.ContentRuleListJson(RemoteContentMode.ImagesAllowed));
      var filters = trackers.RootElement.EnumerateArray()
         .Select(r => r.GetProperty("trigger").GetProperty("url-filter").GetString()!)
         .ToList();
      Assert.Contains("^https?://([^/]*\\.)?mailtrack\\.io[:/]", filters);
      Assert.DoesNotContain("^https?://", filters);
      Assert.All(filters, f => Assert.DoesNotContain("|", f));   // WebKit has no alternation
   }

   [Fact]
   public void Transparent_gif_is_a_gif() =>
      Assert.Equal("GIF89a"u8.ToArray(), EmailRemoteContent.TransparentGif[..6]);
}

public class MessageCacheCleanupTests
{
   [Theory]
   [InlineData("0123456789ABCDEF0123456789ABCDEF.png", true)]
   [InlineData("0123456789ABCDEF0123456789ABCDEF.img", true)]
   [InlineData("0123456789abcdef0123456789abcdef.png", false)]
   [InlineData("photo.png", false)]
   public void Recognises_old_saved_images(string name, bool expected) =>
      Assert.Equal(expected, MessageCacheCleanup.IsOldCachedImage(name));

   [Fact]
   public void Deletes_old_images_at_once_and_pages_after_an_hour()
   {
      var now = new DateTime(2026, 12, 15, 12, 0, 0, DateTimeKind.Utc);
      Assert.True(MessageCacheCleanup.ShouldDelete("0123456789ABCDEF0123456789ABCDEF.jpg", now, now));
      Assert.False(MessageCacheCleanup.ShouldDelete("message_42_3.html", now.AddMinutes(-30), now));
      Assert.True(MessageCacheCleanup.ShouldDelete("message_42_3.html", now.AddHours(-2), now));
      Assert.False(MessageCacheCleanup.ShouldDelete("preferences.dat", now.AddYears(-1), now));
   }

   [Fact]
   public void Sweep_deletes_only_its_own_files()
   {
      var dir = Path.Combine(Path.GetTempPath(), "gocora-msgcache-" + Guid.NewGuid().ToString("N"));
      Directory.CreateDirectory(dir);
      try
      {
         var now = DateTime.UtcNow;
         string Make(string name, DateTime written)
         {
            var p = Path.Combine(dir, name);
            File.WriteAllText(p, "x");
            File.SetLastWriteTimeUtc(p, written);
            return p;
         }
         var oldImage = Make("0123456789ABCDEF0123456789ABCDEF.png", now.AddMinutes(-1));
         var oldPage = Make("message_7_1.html", now.AddHours(-3));
         var newPage = Make("message_7_2.html", now.AddMinutes(-5));
         var other = Make("something-else.png", now.AddDays(-30));
         Directory.CreateDirectory(Path.Combine(dir, "opened-attachments"));

         Assert.Equal(2, MessageCacheCleanup.Sweep(dir, now));
         Assert.False(File.Exists(oldImage));
         Assert.False(File.Exists(oldPage));
         Assert.True(File.Exists(newPage));
         Assert.True(File.Exists(other));
         Assert.True(Directory.Exists(Path.Combine(dir, "opened-attachments")));
      }
      finally
      {
         Directory.Delete(dir, recursive: true);
      }
   }
}
