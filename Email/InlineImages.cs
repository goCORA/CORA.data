using System.Text.RegularExpressions;

namespace CORA.Data.Email;

/// <summary>
/// Pictures carried inside an email and shown by its HTML through <c>cid:</c> references
/// (claude/plan-embedded-images.md): a signature logo, a photo pasted into the text. They're saved
/// with the message like attachments (with their Content-ID) and shown in place, not listed.
/// </summary>
public static class InlineImages
{
   // Kinds shown in place. Not SVG: it's a document, not a picture, and isn't needed for this.
   private static readonly HashSet<string> ShownTypes = new(StringComparer.OrdinalIgnoreCase)
   {
      "image/png", "image/jpeg", "image/jpg", "image/pjpeg", "image/gif", "image/webp", "image/bmp",
   };

   // cid:<id> in an attribute or a CSS url(...): the id runs to the next quote, space, ")" or ">".
   private static readonly Regex CidReference = new(@"cid:([^""'\s>)]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

   /// <summary>A Content-ID as compared here: without angle brackets or spaces, lower case.</summary>
   public static string NormalizeContentId(string? contentId) =>
      (contentId ?? string.Empty).Trim().Trim('<', '>').Trim().ToLowerInvariant();

   /// <summary>The Content-IDs the HTML refers to (cid: references, URL-decoded, normalized).</summary>
   public static HashSet<string> ReferencedContentIds(string? html)
   {
      var ids = new HashSet<string>(StringComparer.Ordinal);
      if (string.IsNullOrEmpty(html) || html.IndexOf("cid:", StringComparison.OrdinalIgnoreCase) < 0)
         return ids;
      foreach (Match m in CidReference.Matches(html))
      {
         var id = NormalizeContentId(Uri.UnescapeDataString(m.Groups[1].Value));
         if (id.Length > 0)
            ids.Add(id);
      }
      return ids;
   }

   /// <summary>A part worth keeping as an inline picture: a picture type, with a Content-ID the HTML refers to.</summary>
   public static bool IsWanted(string? contentId, string? mimeType, IReadOnlySet<string> referenced)
   {
      var id = NormalizeContentId(contentId);
      return id.Length > 0 && referenced.Contains(id) && mimeType is not null && ShownTypes.Contains(mimeType);
   }

   /// <summary>
   /// Replaces each <c>cid:</c> reference whose picture is known by its <c>data:</c> address
   /// (keys: normalized Content-IDs). Unknown references are left as they are.
   /// </summary>
   public static string ReplaceReferences(string html, IReadOnlyDictionary<string, string> dataUriByContentId)
   {
      if (dataUriByContentId.Count == 0 || html.IndexOf("cid:", StringComparison.OrdinalIgnoreCase) < 0)
         return html;
      return CidReference.Replace(html, m =>
         dataUriByContentId.TryGetValue(NormalizeContentId(Uri.UnescapeDataString(m.Groups[1].Value)), out var uri) ? uri : m.Value);
   }

   /// <summary>A <c>data:</c> address for a picture's bytes.</summary>
   public static string ToDataUri(string mimeType, ReadOnlySpan<byte> bytes) =>
      $"data:{mimeType.ToLowerInvariant()};base64,{Convert.ToBase64String(bytes)}";
}
