using System.Security.Cryptography;
using System.Text;

namespace ChatGptBridge.Core;

internal sealed record TextSnapshot(string Hash, long Length, TextBytes Format);

/// <summary>Validates and hashes original bytes without retaining the entire file.</summary>
internal static class StreamText
{
    internal static TextSnapshot Inspect(FileStream stream, long maxBytes, CancellationToken ct)
    {
        var length = stream.Length;
        if (length > maxBytes) throw new FilePolicyException("FILE_TOO_LARGE", $"This operation permits at most {maxBytes / (1024 * 1024)} MiB. Use smaller source files or local editing.");
        stream.Position = 0;
        var prefix = new byte[(int)Math.Min(4, length)];
        stream.ReadExactly(prefix);
        var format = TextBytes.Detect(prefix);
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var decoder = format.Codec.GetDecoder();
        var bytes = new byte[32768];
        var chars = new char[32770];
        long read = 0;
        try
        {
            while (read < length)
            {
                ct.ThrowIfCancellationRequested();
                var count = stream.Read(bytes, 0, (int)Math.Min(bytes.Length, length - read));
                if (count == 0) throw new FilePolicyException("FILE_CHANGED", "File length changed during validation; read it again.");
                hash.AppendData(bytes, 0, count);
                var skip = read == 0 ? format.Preamble.Length : 0;
                var used = decoder.GetChars(bytes.AsSpan(skip, count - skip), chars, flush: read + count == length);
                TextBytes.ValidateText(chars.AsSpan(0, used));
                read += count;
            }
            if (length == 0) decoder.GetChars(ReadOnlySpan<byte>.Empty, chars, true);
        }
        catch (DecoderFallbackException) { throw new FilePolicyException("UNSUPPORTED_ENCODING", "File is not strict UTF-8 or BOM-marked UTF-16 text. Convert it locally using a known encoding before editing."); }
        if (stream.Length != length || stream.ReadByte() != -1) throw new FilePolicyException("FILE_CHANGED", "File length changed during validation; read it again.");
        stream.Position = format.Preamble.Length;
        return new(Convert.ToHexStringLower(hash.GetHashAndReset()), length, format);
    }

    internal static string Hash(FileStream stream, CancellationToken ct)
    {
        stream.Position = 0;
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[32768];
        int read;
        while ((read = stream.Read(buffer)) != 0) { ct.ThrowIfCancellationRequested(); hash.AppendData(buffer.AsSpan(0, read)); }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static long FindLine(FileStream stream, TextSnapshot snapshot, int line, CancellationToken ct)
    {
        stream.Position = snapshot.Format.Preamble.Length;
        if (line == 1) return stream.Position;
        var buffer = new byte[32768];
        var current = 1;
        long offset = snapshot.Format.Preamble.Length;
        int count;
        while ((count = stream.Read(buffer)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            var width = snapshot.Format.Name == "utf-8" ? 1 : 2;
            for (var i = 0; i < count; i += width)
            {
                var value = width == 1 ? buffer[i] : snapshot.Format.Name == "utf-16le" ? buffer[i] | buffer[i + 1] << 8 : buffer[i] << 8 | buffer[i + 1];
                if (value == '\n' && ++current == line) return offset + i + width;
            }
            offset += count;
        }
        return snapshot.Length;
    }

    internal static (string Content, long Next, int Newlines) Page(FileStream stream, TextSnapshot snapshot, long offset, int maxBytes, int? lines, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        stream.Position = offset;
        // UTF-16 can use two source bytes for one output byte. UTF-8 has equal source/output sizes.
        var raw = new byte[(int)Math.Min(snapshot.Length - offset, (long)maxBytes * 2 + 4)];
        stream.ReadExactly(raw);
        var count = raw.Length;
        if (snapshot.Format.Name == "utf-8")
        {
            if (offset + count < snapshot.Length)
            {
                // Trim only the unfinished trailing scalar, never an entire valid multibyte scalar.
                var start = count - 1;
                while (start >= 0 && (raw[start] & 0xc0) == 0x80) start--;
                if (start >= 0)
                {
                    var width = raw[start] < 0x80 ? 1 : raw[start] < 0xe0 ? 2 : raw[start] < 0xf0 ? 3 : 4;
                    if (start + width > count) count = start;
                }
            }
        }
        else
        {
            count -= count % 2;
            if (count >= 2 && offset + count < snapshot.Length)
            {
                var last = snapshot.Format.Name == "utf-16le" ? raw[count - 2] | raw[count - 1] << 8 : raw[count - 2] << 8 | raw[count - 1];
                if (last is >= 0xd800 and <= 0xdbff) count -= 2;
            }
        }
        var text = snapshot.Format.Codec.GetString(raw, 0, count);
        var chars = 0;
        var utf8Bytes = 0;
        var newlines = 0;
        while (chars < text.Length)
        {
            var width = char.IsHighSurrogate(text[chars]) ? 2 : 1;
            var size = Encoding.UTF8.GetByteCount(text.AsSpan(chars, width));
            if (utf8Bytes + size > maxBytes) break;
            utf8Bytes += size;
            var newline = text[chars] == '\n';
            chars += width;
            if (newline && ++newlines == lines) break;
        }
        var content = text[..chars];
        return (content, offset + snapshot.Format.Codec.GetByteCount(content), newlines);
    }

    internal static long UniqueMatch(FileStream stream, TextSnapshot snapshot, byte[] pattern, CancellationToken ct)
    {
        // KMP includes overlapping matches and does not retain large source files or long lines.
        var prefix = new int[pattern.Length];
        for (int i = 1, j = 0; i < pattern.Length; i++)
        {
            while (j > 0 && pattern[i] != pattern[j]) j = prefix[j - 1];
            if (pattern[i] == pattern[j]) j++;
            prefix[i] = j;
        }
        stream.Position = snapshot.Format.Preamble.Length;
        long position = stream.Position, match = -1;
        var buffer = new byte[32768];
        int matched = 0, count;
        while ((count = stream.Read(buffer)) != 0)
        {
            ct.ThrowIfCancellationRequested();
            for (var i = 0; i < count; i++, position++)
            {
                while (matched > 0 && buffer[i] != pattern[matched]) matched = prefix[matched - 1];
                if (buffer[i] == pattern[matched]) matched++;
                if (matched != pattern.Length) continue;
                var start = position - pattern.Length + 1;
                if (snapshot.Format.Name == "utf-8" || (start - snapshot.Format.Preamble.Length) % 2 == 0)
                {
                    if (match != -1) throw new FilePolicyException("REPLACE_COUNT_MISMATCH", "The search text must match exactly once, including overlapping occurrences.");
                    match = start;
                }
                matched = prefix[matched - 1];
            }
        }
        if (match == -1) throw new FilePolicyException("REPLACE_COUNT_MISMATCH", "The search text must match exactly once.");
        return match;
    }

    internal static void Copy(FileStream source, FileStream target, long count, CancellationToken ct, IncrementalHash? intendedHash = null)
    {
        var buffer = new byte[32768];
        while (count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var read = source.Read(buffer, 0, (int)Math.Min(count, buffer.Length));
            if (read == 0) throw new FilePolicyException("FILE_CHANGED", "File length changed while copying; no save was attempted.");
            target.Write(buffer, 0, read);
            intendedHash?.AppendData(buffer, 0, read);
            count -= read;
        }
    }
}
