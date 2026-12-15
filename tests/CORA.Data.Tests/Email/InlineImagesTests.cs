using CORA.Data.Email;
using MimeKit;

namespace CORA.Data.Tests.Email;

/// <summary>Pictures inside emails (cid:), claude/plan-embedded-images.md.</summary>
public class InlineImagesTests
{
   private static readonly byte[] Png = Convert.FromBase64String(
      "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=");

   [Theory]
   [InlineData("<image001.png@01DA>", "image001.png@01da")]
   [InlineData("  Logo@Example.COM ", "logo@example.com")]
   [InlineData(null, "")]
   public void Normalizes_content_ids(string? id, string expected) =>
      Assert.Equal(expected, InlineImages.NormalizeContentId(id));

   [Fact]
   public void Finds_references_in_attributes_and_css()
   {
      var html = "<img src=\"cid:image001.png@01DA\"><img src='CID:logo%40example.com'>"
         + "<td style=\"background:url(cid:bg@x)\"><img src=cid:bare@x>";
      var ids = InlineImages.ReferencedContentIds(html);
      Assert.Equal(new[] { "bare@x", "bg@x", "image001.png@01da", "logo@example.com" }, ids.OrderBy(x => x, StringComparer.Ordinal));
      Assert.Empty(InlineImages.ReferencedContentIds("<img src=\"https://x.com/a.png\">"));
      Assert.Empty(InlineImages.ReferencedContentIds(null));
   }

   [Theory]
   [InlineData("<logo@x>", "image/png", true)]
   [InlineData("logo@x", "image/jpeg", true)]
   [InlineData("logo@x", "image/svg+xml", false)]          // not shown in place
   [InlineData("logo@x", "application/pdf", false)]
   [InlineData("other@x", "image/png", false)]             // not referenced
   [InlineData("", "image/png", false)]
   public void Wanted_parts(string id, string type, bool expected) =>
      Assert.Equal(expected, InlineImages.IsWanted(id, type, new HashSet<string> { "logo@x" }));

   [Fact]
   public void Replaces_known_references_and_leaves_the_rest()
   {
      var html = "<img src=\"cid:logo@x\"><img src=\"cid:LOGO@X\"><img src=\"cid:missing@x\">";
      var result = InlineImages.ReplaceReferences(html, new Dictionary<string, string> { ["logo@x"] = "data:image/png;base64,AAAA" });
      Assert.Equal("<img src=\"data:image/png;base64,AAAA\"><img src=\"data:image/png;base64,AAAA\"><img src=\"cid:missing@x\">", result);
   }

   [Fact]
   public void Data_uri_has_the_type_and_base64()
   {
      Assert.Equal("data:image/png;base64,AQID", InlineImages.ToDataUri("IMAGE/PNG", new byte[] { 1, 2, 3 }));
   }

   [Fact]
   public void Picks_the_referenced_inline_pictures_of_a_real_message()
   {
      var builder = new BodyBuilder
      {
         HtmlBody = "<p>Hello</p><img src=\"cid:photo@test\"><p>Regards</p><img src=\"cid:logo@test\">",
      };
      var photo = builder.LinkedResources.Add("photo.png", Png, new ContentType("image", "png"));
      photo.ContentId = "photo@test";
      var logo = builder.LinkedResources.Add("logo.png", Png, new ContentType("image", "png"));
      logo.ContentId = "logo@test";
      var unused = builder.LinkedResources.Add("unused.png", Png, new ContentType("image", "png"));
      unused.ContentId = "unused@test";                       // not shown by the HTML
      builder.Attachments.Add("report.pdf", new byte[] { 1, 2, 3 }, new ContentType("application", "pdf"));
      var message = new MimeMessage { Body = builder.ToMessageBody() };

      var referenced = InlineImages.ReferencedContentIds(message.HtmlBody);
      var parts = MailKitEmailService.InlinePartsOf(message, referenced);

      Assert.Equal(new[] { "logo@test", "photo@test" }, parts.Select(p => InlineImages.NormalizeContentId(p.ContentId)).OrderBy(x => x));
      Assert.Single(message.Attachments);                     // the PDF stays the only attachment
   }

   [Fact]
   public void No_references_no_inline_pictures()
   {
      var builder = new BodyBuilder { HtmlBody = "<p>No pictures</p>" };
      var logo = builder.LinkedResources.Add("logo.png", Png, new ContentType("image", "png"));
      logo.ContentId = "logo@test";
      var message = new MimeMessage { Body = builder.ToMessageBody() };

      Assert.Empty(MailKitEmailService.InlinePartsOf(message, InlineImages.ReferencedContentIds(message.HtmlBody)));
   }
}
