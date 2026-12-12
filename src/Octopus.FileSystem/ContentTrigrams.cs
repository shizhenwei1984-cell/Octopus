using System.Buffers;
using System.Text;

namespace Octopus.FileSystem;

internal static class ContentTrigrams
{
    private const int WordSize = 64;
    private const int FilterSize = 4096;
    private static readonly byte[] FoldedAscii = CreateFoldedAscii();

    public static bool CanFilter(string query) =>
        query.Length is >= 4 and <= 256 && !query.AsSpan().ContainsAnyExceptInRange('\u0001', '\u007f');

    public static int[] QueryBits(string query)
    {
        var bits = new int[query.Length - 2];
        var gram = 0u;
        for (var i = 0; i < query.Length; i++)
        {
            gram = (gram << 8) | FoldedAscii[query[i]];
            if (i >= 2) bits[i - 2] = BitOf(gram);
        }
        return bits;
    }

    public static ulong[]? ReadFilter(string path)
    {
        byte[]? bytes = null;
        char[]? chars = null;
        try
        {
            var utf8 = FileSearchService.ReadLiteralBytes(path, ref bytes);
            if (utf8.Length < 3) return [];

            chars = ArrayPool<char>.Shared.Rent(utf8.Length);
            var count = Encoding.UTF8.GetChars(utf8, chars);
            if (count < 3) return [];
            var filter = new ulong[FilterSize / WordSize];
            var gram = (uint)((FoldedAscii[chars[0]] << 8) | FoldedAscii[chars[1]]);
            foreach (var c in chars.AsSpan(2, count - 2))
            {
                gram = (gram << 8) | FoldedAscii[c];
                var bit = BitOf(gram);
                filter[bit / WordSize] |= 1UL << (bit % WordSize);
            }
            return filter;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            if (chars is not null) ArrayPool<char>.Shared.Return(chars);
            if (bytes is not null) ArrayPool<byte>.Shared.Return(bytes);
        }
    }

    public static bool MightContain(ulong[]? filter, ReadOnlySpan<int> bits)
    {
        if (filter is null) return true;
        if (filter.Length == 0) return false;
        foreach (var bit in bits)
        {
            if ((filter[bit / WordSize] & (1UL << (bit % WordSize))) == 0) return false;
        }
        return true;
    }

    private static int BitOf(uint gram) => (int)(((gram & 0xFFFFFFu) * 0x9E3779B1u) >> 20);

    private static byte[] CreateFoldedAscii()
    {
        // Use the matcher's own comparison for any Unicode character that can match an ASCII query character.
        // Zero stands for characters no indexed query contains.
        var ascii = new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        for (var c = 1; c < 128; c++) ascii.TryAdd(((char)c).ToString(), (byte)char.ToLowerInvariant((char)c));
        var lookup = ascii.GetAlternateLookup<ReadOnlySpan<char>>();
        var folded = new byte[char.MaxValue + 1];
        Span<char> letter = stackalloc char[1];
        for (var i = 1; i < folded.Length; i++)
        {
            letter[0] = (char)i;
            if (lookup.TryGetValue(letter, out var value)) folded[i] = value;
        }
        return folded;
    }
}
