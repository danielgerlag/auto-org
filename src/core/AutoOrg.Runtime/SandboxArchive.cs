using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text;

namespace AutoOrg.Runtime;

/// <summary>Prepares workspace archives for extraction by a sandbox's own <c>tar</c>.</summary>
internal static class SandboxArchive
{
    private const int BlockSize = 512;
    private const int MaxPaxHeaderBytes = 1024 * 1024;

    /// <summary>
    /// Drops the leading <c>./</c> entry that <c>tar -c .</c> writes for the workspace root. Extracting that entry
    /// makes <c>tar</c> reset the root's mtime and mode, which fails when the root belongs to another user, as a
    /// Kubernetes emptyDir with an <c>fsGroup</c> does. Every other entry is copied unchanged. Archives without
    /// that entry, and archives that cannot be read, are returned as they are so <c>tar</c> reports any damage.
    /// </summary>
    public static ReadOnlyMemory<byte> WithoutRootEntry(ReadOnlyMemory<byte> tarGz)
    {
        var span = tarGz.Span;
        if (span.Length < 18 || span[0] != 0x1f || span[1] != 0x8b) return tarGz;
        if (!MemoryMarshal.TryGetArray(tarGz, out var segment)) segment = new ArraySegment<byte>(tarGz.ToArray());

        try
        {
            using var input = new MemoryStream(segment.Array!, segment.Offset, segment.Count, writable: false);
            using var source = new GZipStream(input, CompressionMode.Decompress);
            using var globalHeaders = new MemoryStream();
            long consumed = 0;
            var sawEntryHeader = false;
            string? paxPath = null;
            var header = new byte[BlockSize];

            while (true)
            {
                if (source.ReadAtLeast(header, BlockSize, throwOnEndOfStream: false) < BlockSize || !HasValidChecksum(header))
                    return tarGz;
                consumed += BlockSize;
                var size = ParseOctal(header.AsSpan(124, 12));
                var type = (char)header[156];

                if (type is 'g' or 'x')
                {
                    if (size < 0 || size > MaxPaxHeaderBytes || (type == 'g' && sawEntryHeader)) return tarGz;
                    var body = new byte[(size + BlockSize - 1) / BlockSize * BlockSize];
                    if (source.ReadAtLeast(body, body.Length, throwOnEndOfStream: false) < body.Length) return tarGz;
                    consumed += body.Length;
                    if (!TryReadPaxPath(body.AsSpan(0, (int)size), out var path) || (type == 'g' && path is not null))
                        return tarGz;
                    paxPath = path ?? paxPath;
                    if (type == 'g')
                    {
                        globalHeaders.Write(header);
                        globalHeaders.Write(body);
                    }
                    else sawEntryHeader = true;
                    continue;
                }

                if (type != '5' || size != 0 || !IsRootDirectory(paxPath ?? ReadName(header))) return tarGz;
                break;
            }

            using var output = new MemoryStream(tarGz.Length);
            using (var target = new GZipStream(output, CompressionLevel.Optimal, leaveOpen: true))
            {
                globalHeaders.WriteTo(target);
                var buffer = new byte[81920];
                int read;
                while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
                {
                    target.Write(buffer, 0, read);
                    consumed += read;
                }
            }

            // GZipStream can end quietly on truncated input; the gzip trailer records the full length.
            return BinaryPrimitives.ReadUInt32LittleEndian(span[^4..]) == unchecked((uint)consumed)
                ? output.ToArray()
                : tarGz;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return tarGz;
        }
    }

    /// <summary>Reads <c>"length key=value\n"</c> records; false when they are malformed or resize the entry.</summary>
    private static bool TryReadPaxPath(ReadOnlySpan<byte> records, out string? path)
    {
        path = null;
        while (!records.IsEmpty)
        {
            var space = records.IndexOf((byte)' ');
            if (space <= 0 || !int.TryParse(records[..space], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                || length <= space + 1 || length > records.Length || records[length - 1] != '\n')
                return false;
            var record = Encoding.Latin1.GetString(records[(space + 1)..(length - 1)]);
            records = records[length..];
            var equals = record.IndexOf('=');
            if (equals <= 0) return false;
            var key = record[..equals];
            if (key == "size" || key.StartsWith("GNU.sparse.", StringComparison.Ordinal)) return false;
            if (key == "path") path = record[(equals + 1)..];
        }
        return true;
    }

    private static string ReadName(ReadOnlySpan<byte> header)
    {
        // Only POSIX ustar keeps a path prefix here; GNU tar uses the same bytes for timestamps.
        var prefix = header.Slice(257, 6).SequenceEqual("ustar\0"u8) ? ReadString(header.Slice(345, 155)) : "";
        var name = ReadString(header[..100]);
        return prefix.Length > 0 ? $"{prefix}/{name}" : name;
    }

    private static string ReadString(ReadOnlySpan<byte> field)
    {
        var end = field.IndexOf((byte)0);
        return Encoding.Latin1.GetString(end >= 0 ? field[..end] : field);
    }

    private static bool IsRootDirectory(string name)
    {
        var parts = name.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts.All(p => p == ".");
    }

    private static bool HasValidChecksum(ReadOnlySpan<byte> header)
    {
        var expected = ParseOctal(header.Slice(148, 8));
        if (expected < 0) return false;
        long sum = 0;
        for (var i = 0; i < BlockSize; i++) sum += i is >= 148 and < 156 ? ' ' : header[i];
        return sum == expected;
    }

    /// <summary>Returns -1 for anything but a plain octal field.</summary>
    private static long ParseOctal(ReadOnlySpan<byte> field)
    {
        var i = 0;
        while (i < field.Length && field[i] == ' ') i++;
        long value = 0;
        var start = i;
        while (i < field.Length && field[i] is >= (byte)'0' and <= (byte)'7') value = value * 8 + (field[i++] - '0');
        if (i == start) return -1;
        return i == field.Length || field[i] is 0 or (byte)' ' ? value : -1;
    }
}
