using System.Text;

namespace CloudInit.UserData;

public sealed class MimePart
{
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public byte[] Body { get; set; } = Array.Empty<byte>();
    public List<MimePart> Parts { get; } = new();

    public string ContentType => HeaderValue("Content-Type")?.Split(';')[0].Trim().ToLowerInvariant() ?? "text/plain";
    public bool IsMultipart => ContentType.StartsWith("multipart/", StringComparison.Ordinal);
    public string? FileName => Param("Content-Disposition", "filename") ?? Param("Content-Type", "name");
    public string? HeaderValue(string name) => Headers.TryGetValue(name, out var v) ? v : null;

    public string? Param(string header, string name)
    {
        var v = HeaderValue(header);
        if (v == null) return null;
        foreach (var seg in v.Split(';').Skip(1))
        {
            var kv = seg.Split('=', 2);
            if (kv.Length == 2 && kv[0].Trim().Equals(name, StringComparison.OrdinalIgnoreCase))
                return kv[1].Trim().Trim('"');
        }
        return null;
    }
}

/// <summary>A small MIME parser, enough for the multipart archives that cloud-init user-data uses.</summary>
public static class Mime
{
    public static bool LooksLikeMime(string text)
    {
        var t = text.TrimStart();
        return t.StartsWith("Content-Type:", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("MIME-Version:", StringComparison.OrdinalIgnoreCase) ||
               t.StartsWith("From nobody", StringComparison.Ordinal);
    }

    public static MimePart Parse(string text)
    {
        text = text.Replace("\r\n", "\n").TrimStart('\n');
        if (text.StartsWith("From ", StringComparison.Ordinal)) text = text[(text.IndexOf('\n') + 1)..];
        var part = new MimePart();
        var split = text.IndexOf("\n\n", StringComparison.Ordinal);
        var head = split < 0 ? text : text[..split];
        var body = split < 0 ? "" : text[(split + 2)..];

        string? current = null;
        foreach (var line in head.Split('\n'))
        {
            if (line.Length > 0 && (line[0] == ' ' || line[0] == '\t') && current != null)
            {
                part.Headers[current] += " " + line.Trim();
                continue;
            }
            var colon = line.IndexOf(':');
            if (colon <= 0) continue;
            current = line[..colon].Trim();
            part.Headers[current] = line[(colon + 1)..].Trim();
        }

        if (part.IsMultipart && part.Param("Content-Type", "boundary") is { } boundary)
        {
            var delim = "--" + boundary;
            var sb = new StringBuilder();
            var inPart = false;
            foreach (var line in body.Split('\n'))
            {
                var trimmed = line.TrimEnd();
                if (trimmed == delim || trimmed == delim + "--")
                {
                    if (inPart) part.Parts.Add(Parse(sb.ToString()));
                    sb.Clear();
                    inPart = trimmed == delim;
                    if (!inPart) break;
                    continue;
                }
                if (inPart) sb.Append(line).Append('\n');
            }
            if (inPart && sb.Length > 0) part.Parts.Add(Parse(sb.ToString()));
            return part;
        }

        var enc = part.HeaderValue("Content-Transfer-Encoding")?.Trim().ToLowerInvariant();
        part.Body = enc switch
        {
            "base64" => Convert.FromBase64String(string.Concat(body.Where(c => !char.IsWhiteSpace(c)))),
            "quoted-printable" => DecodeQuotedPrintable(body),
            _ => Encoding.UTF8.GetBytes(body),
        };
        return part;
    }

    static byte[] DecodeQuotedPrintable(string s)
    {
        var ms = new MemoryStream();
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] != '=') { ms.Write(Encoding.UTF8.GetBytes(s[i].ToString())); continue; }
            if (i + 1 < s.Length && s[i + 1] == '\n') { i++; continue; }
            if (i + 2 < s.Length && Uri.IsHexDigit(s[i + 1]) && Uri.IsHexDigit(s[i + 2]))
            {
                ms.WriteByte(Convert.ToByte(s.Substring(i + 1, 2), 16));
                i += 2;
                continue;
            }
            ms.WriteByte((byte)'=');
        }
        return ms.ToArray();
    }
}
