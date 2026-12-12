using System.Text;
using MimeKit;

namespace CORA.Data.Email;

/// <summary>
/// The text layout of a secure (CORA-encrypted) email body, as agreed for goCORA:
/// <code>
/// This is an encrypted email that requires the goCORA app to decrypt.   (notice, readable anywhere)
/// -----------------------------------------------------------------------------
///
/// -----BEGIN CORA MESSAGE-----
/// (Base64, 76 characters per line, of: "CK" version | Key-Id (16 bytes) | encrypted body)
/// -----END CORA MESSAGE-----
/// </code>
/// Since 2026-11-02 (claude/design-secure-email-key-routes.md) the email names no sending device:
/// goCORA's key service finds it from the Key-Id. The Key-Id travels inside the Base64 block (not
/// encrypted: the recipient needs it before having any key), so a mail program shows only the notice
/// and one block. Older emails had readable <c>Key-Id:</c> / <c>Sender-Id:</c> lines; they are still read.
/// Block version 3 (CORA Lite, Rust core 0.22.0): the "CLE2" body of a key package version 4 (outer
/// AES-256-GCM around CORA4, bound to the Key-Id). Version 2 (full CORA, 0.19.0): the body of a key
/// package version 3, i.e. [2 mup length][mup][wrapped commitment + CORA4]; version 1: a plain CORA4
/// body (32-byte keys). Use <see cref="BlockVersionFor"/> to pick it. A CORA Lite app reads only
/// version 3; <see cref="IsOlderFormat"/> tells which emails it can't open.
/// goCORA finds the encrypted part by the BEGIN/END markers only, so the notice and separator lines
/// can be reworded later without breaking messages already sent.
/// </summary>
public static class SecureMessageFormat
{
    // Wording to be finalized (Joe); only the markers below must never change.
    public const string NoticeLine = "This is an encrypted email that requires the goCORA app to decrypt.";
    public const string SeparatorLine = "-----------------------------------------------------------------------------";

    public const string BeginMarker = "-----BEGIN CORA MESSAGE-----";
    public const string EndMarker = "-----END CORA MESSAGE-----";
    public const int LineLength = 76;

    // Older emails (before 2026-11-02): readable lines inside the block.
    public const string KeyIdPrefix = "Key-Id: ";
    public const string SenderIdPrefix = "Sender-Id: ";

    // The block's binary header: "CK", the block version (1 to 3), then the 16-byte Key-Id.
    private const int BlockHeaderBytes = 3;
    private const int KeyIdBytes = 16;

    /// <summary>Plain CORA4 body (32-byte message keys).</summary>
    public const byte BlockVersion1 = 1;
    /// <summary>The Rust 0.19.0 body (full CORA, 64-byte message keys: mup, mupActual wrap, key commitment).</summary>
    public const byte BlockVersion2 = 2;
    /// <summary>The CORA Lite body (Rust 0.22.0, "CLE2": 64-byte message keys, key package version 4).</summary>
    public const byte BlockVersion3 = 3;

    /// <summary>The block version for a body encrypted with <paramref name="keyPackage"/>: 3 for a
    /// version-4 key package (CORA Lite), 2 for version 3 (full CORA), 1 for older ones.</summary>
    public static byte BlockVersionFor(ReadOnlySpan<byte> keyPackage) =>
        keyPackage.Length == 0 ? BlockVersion1
        : keyPackage[0] >= 4 ? BlockVersion3
        : keyPackage[0] == 3 ? BlockVersion2
        : BlockVersion1;

    /// <summary>
    /// True when a secure email is in a format this build can't open: in CORA Lite
    /// (<paramref name="fullCora"/> false, pass <c>CoraRust.IsFullBuild</c>) anything but block
    /// version 3, i.e. emails sent before 0.22.0, including the older readable Key-Id lines; never in
    /// full CORA. Decided from the block header alone, without decrypting.
    /// </summary>
    public static bool IsOlderFormat(string? body, bool fullCora)
    {
        if (fullCora || !TryParse(body, out _, out _, out _, out var blockVersion))
            return false;
        return blockVersion != BlockVersion3;
    }

    /// <summary>
    /// Lite readiness R1 (A1): true when the email's encrypted block was made by a newer version of
    /// goCORA (full CORA) that this build can't read: the block starts with the full-format byte F1,
    /// or is a "CK" block of a version above 3, or a version 3 block whose body starts with F1 (a
    /// CORA Lite body always starts "CLE2"). Decided from the block alone, without decrypting or
    /// asking for a key. The full-format wrapper isn't final yet, so all three are recognised.
    /// </summary>
    public static bool IsNewerFormat(string? body)
    {
        if (string.IsNullOrEmpty(body))
            return false;
        var begin = body.IndexOf(BeginMarker, StringComparison.Ordinal);
        if (begin < 0)
            return false;
        var end = body.IndexOf(EndMarker, begin + BeginMarker.Length, StringComparison.Ordinal);
        if (end < 0)
            return false;
        var base64 = new StringBuilder();
        foreach (var raw in body.Substring(begin + BeginMarker.Length, end - begin - BeginMarker.Length).Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            // An older email (readable Key-Id line): its block is a random-looking payload, never newer.
            if (line.StartsWith(KeyIdPrefix, StringComparison.Ordinal) || line.StartsWith(SenderIdPrefix, StringComparison.Ordinal))
                return false;
            base64.Append(line);
        }
        byte[] block;
        try
        {
            block = Convert.FromBase64String(base64.ToString());
        }
        catch (FormatException)
        {
            return false;
        }
        if (block.Length == 0)
            return false;
        if (block[0] == FullFormatByte)
            return true;
        if (block.Length >= BlockHeaderBytes && block[0] == (byte)'C' && block[1] == (byte)'K')
        {
            if (block[2] > BlockVersion3)
                return true;
            // Only a version 3 block: its Lite body always starts "CLE2" (a version 2 body starts with a length).
            return block[2] == BlockVersion3 && block.Length > BlockHeaderBytes + KeyIdBytes && block[BlockHeaderBytes + KeyIdBytes] == FullFormatByte;
        }
        return false;
    }

    // The first byte of every full-CORA object (appendix B.1).
    private const byte FullFormatByte = 0xF1;

    /// <summary>A new random key id (32 hex characters).</summary>
    public static string NewKeyId() => Guid.NewGuid().ToString("N");

    /// <summary>Builds the plain-text email body for an encrypted payload and its Key-Id (32 hex characters).
    /// <paramref name="blockVersion"/>: <see cref="BlockVersionFor"/> of the key package the payload was
    /// encrypted with.</summary>
    public static string Build(string keyId, ReadOnlySpan<byte> payload, byte blockVersion = BlockVersion1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(keyId);
        if (keyId.Length != KeyIdBytes * 2)
            throw new ArgumentException("A Key-Id is 32 hex characters.", nameof(keyId));
        if (blockVersion is not (BlockVersion1 or BlockVersion2 or BlockVersion3))
            throw new ArgumentOutOfRangeException(nameof(blockVersion), "The block version is 1, 2 or 3.");
        var keyBytes = Convert.FromHexString(keyId);

        var block = new byte[BlockHeaderBytes + KeyIdBytes + payload.Length];
        block[0] = (byte)'C';
        block[1] = (byte)'K';
        block[2] = blockVersion;
        keyBytes.CopyTo(block, BlockHeaderBytes);
        payload.CopyTo(block.AsSpan(BlockHeaderBytes + KeyIdBytes));
        var base64 = Convert.ToBase64String(block);

        var sb = new StringBuilder(base64.Length + base64.Length / LineLength * 2 + 512);
        sb.Append(NoticeLine).Append("\r\n");
        sb.Append(SeparatorLine).Append("\r\n");
        sb.Append("\r\n");
        sb.Append(BeginMarker).Append("\r\n");
        for (var i = 0; i < base64.Length; i += LineLength)
            sb.Append(base64, i, Math.Min(LineLength, base64.Length - i)).Append("\r\n");
        sb.Append(EndMarker).Append("\r\n");
        return sb.ToString();
    }

    /// <summary>
    /// Finds the encrypted part of a received/sent body. Returns false if the body has no complete
    /// BEGIN/END block, no Key-Id, or the Base64 is damaged.
    /// </summary>
    public static bool TryParse(string? body, out string keyId, out byte[] payload) =>
        TryParse(body, out keyId, out _, out payload);

    /// <summary>
    /// As above, also returning the sending device's Sender-Id when the email names one (only
    /// emails written before 2026-11-02; empty otherwise — the key service routes by Key-Id).
    /// </summary>
    public static bool TryParse(string? body, out string keyId, out string senderId, out byte[] payload) =>
        TryParse(body, out keyId, out senderId, out payload, out _);

    /// <summary>
    /// As above, also returning the block version (1 to 3; 0 for an older email whose Key-Id is a
    /// readable line, which has no block header).
    /// </summary>
    public static bool TryParse(string? body, out string keyId, out string senderId, out byte[] payload, out byte blockVersion)
    {
        blockVersion = 0;
        keyId = string.Empty;
        senderId = string.Empty;
        payload = [];
        if (string.IsNullOrEmpty(body))
            return false;

        var begin = body.IndexOf(BeginMarker, StringComparison.Ordinal);
        if (begin < 0)
            return false;
        var end = body.IndexOf(EndMarker, begin + BeginMarker.Length, StringComparison.Ordinal);
        if (end < 0)
            return false;

        var inner = body.Substring(begin + BeginMarker.Length, end - begin - BeginMarker.Length);
        var base64 = new StringBuilder(inner.Length);
        foreach (var raw in inner.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0)
                continue;
            if (line.StartsWith(KeyIdPrefix, StringComparison.Ordinal))
                keyId = line[KeyIdPrefix.Length..].Trim();
            else if (line.StartsWith(SenderIdPrefix, StringComparison.Ordinal))
                senderId = line[SenderIdPrefix.Length..].Trim();
            else
                base64.Append(line);
        }
        if (base64.Length == 0)
            return false;

        byte[] block;
        try
        {
            block = Convert.FromBase64String(base64.ToString());
        }
        catch (FormatException)
        {
            keyId = senderId = string.Empty;
            return false;
        }

        if (keyId.Length > 0)
        {
            // An older email: the Key-Id was a readable line and the block is the payload alone.
            payload = block;
            return true;
        }

        if (block.Length <= BlockHeaderBytes + KeyIdBytes || block[0] != (byte)'C' || block[1] != (byte)'K'
            || block[2] is not (BlockVersion1 or BlockVersion2 or BlockVersion3))
            return false;
        blockVersion = block[2];
        keyId = Convert.ToHexString(block, BlockHeaderBytes, KeyIdBytes).ToLowerInvariant();
        payload = block[(BlockHeaderBytes + KeyIdBytes)..];
        return true;
    }

    /// <summary>"Anna &lt;Anna@Example.com&gt;" or " anna@example.com " becomes "anna@example.com".</summary>
    public static string NormalizeAddress(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return string.Empty;
        var text = address.Trim();
        if (MailboxAddress.TryParse(text, out var mailbox))
            text = mailbox.Address;
        return text.Trim().ToLowerInvariant();
    }

    /// <summary>
    /// The signed form (Lite R1, readiness B12) of an address or "Name &lt;address&gt;": the bare
    /// address with spaces and tabs trimmed and only A–Z lowered. Null when there is none (empty, or
    /// outside 3 to 320 bytes). Unlike <see cref="NormalizeAddress"/> it never lowers other letters.
    /// </summary>
    public static CORA.Core.Native.SignedAddress? SignedFormOf(string? address)
    {
        if (string.IsNullOrWhiteSpace(address))
            return null;
        var text = address.Trim();
        if (MailboxAddress.TryParse(text, out var mailbox))
            text = mailbox.Address;
        try
        {
            return CORA.Core.Native.CoraRust.AddressSignedForm(text);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Splits a comma/semicolon separated recipient list into normalized addresses (no duplicates).</summary>
    public static List<string> SplitAddresses(string? recipients) =>
        (recipients ?? string.Empty)
            .Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(NormalizeAddress)
            .Where(a => a.Length > 0)
            .Distinct()
            .ToList();
}
