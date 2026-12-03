using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;

namespace Octopus.Terminal.Avalonia.InlineImages;

/// <summary>
/// Streaming byte-level parser that extracts Kitty Graphics Protocol (<c>ESC _ G ... ESC \</c>) and
/// iTerm2 Inline Images Protocol (<c>ESC ] 1337 ; File=... BEL|ST</c>) sequences from raw PTY output
/// across arbitrary chunk boundaries, with zero overhead on ordinary terminal text.
/// </summary>
public sealed class TerminalInlineImageParser
{
    private const int MaxSequenceBytes = 16 * 1024 * 1024;
    private const int MaxRetainedBufferBytes = 64 * 1024;

    private enum State
    {
        Ground,
        AfterEsc,
        KittyPrefix,
        KittyBody,
        KittyEsc,
        OscPrefix,
        OscBody,
        OscEsc,
    }

    private readonly TerminalInlineImageStore _store;
    private readonly Func<(long AbsoluteRow, int Col)> _cursorProvider;
    private readonly Action<byte[]>? _replyWriter;

    private State _state = State.Ground;
    private MemoryStream _seqBuffer = new();
    private readonly byte[] _oscMatchPrefix = "1337;File="u8.ToArray();
    private int _oscMatchIndex;

    // Chunked Kitty transmission state (m=1 ... m=0)
    private bool _kittyChunkActive;
    private char _kittyChunkAction = 'T';
    private uint _kittyChunkImageId;
    private uint _kittyChunkPlacementId;
    private int _kittyChunkFormat = 32;
    private int _kittyChunkWidth;
    private int _kittyChunkHeight;
    private int _kittyChunkCols;
    private int _kittyChunkRows;
    private int _kittyChunkZIndex;
    private int _kittyChunkQuiet;
    private bool _kittyChunkZlib;
    private MemoryStream _kittyChunkPayload = new();

    public TerminalInlineImageParser(
        TerminalInlineImageStore store,
        Func<(long AbsoluteRow, int Col)> cursorProvider,
        Action<byte[]>? replyWriter = null)
    {
        _store = store;
        _cursorProvider = cursorProvider;
        _replyWriter = replyWriter;
    }

    public void Reset()
    {
        _state = State.Ground;
        ResetBuffer(ref _seqBuffer);
        _oscMatchIndex = 0;
        ResetKittyChunk();
    }

    private static void ResetBuffer(ref MemoryStream buffer)
    {
        if (buffer.Capacity > MaxRetainedBufferBytes)
        {
            buffer.Dispose();
            buffer = new MemoryStream();
        }
        else
        {
            buffer.SetLength(0);
        }
    }

    public void Feed(ReadOnlySpan<byte> data)
    {
        var i = 0;
        while (i < data.Length)
        {
            if (_state == State.Ground)
            {
                var esc = data[i..].IndexOf((byte)0x1B);
                if (esc < 0) return;
                i += esc + 1;
                // Fast-skip CSI (ESC [) sequences (SGR colors, cursor moves) without leaving Ground.
                if (i < data.Length && data[i] == (byte)'[')
                {
                    i++;
                    continue;
                }
                _state = State.AfterEsc;
                continue;
            }

            if (_state == State.KittyBody)
            {
                var rem = data[i..];
                var esc = rem.IndexOf((byte)0x1B);
                var bodySlice = esc >= 0 ? rem[..esc] : rem;
                if (bodySlice.Length > 0)
                {
                    if (_seqBuffer.Length + bodySlice.Length > MaxSequenceBytes)
                    {
                        ResetBuffer(ref _seqBuffer);
                        _state = State.Ground;
                        i += esc >= 0 ? esc : rem.Length;
                        continue;
                    }
                    _seqBuffer.Write(bodySlice);
                }
                if (esc < 0) return;
                i += esc + 1;
                _state = State.KittyEsc;
                continue;
            }

            if (_state == State.OscBody)
            {
                var rem = data[i..];
                var term = rem.IndexOfAny((byte)0x07, (byte)0x1B);
                var bodySlice = term >= 0 ? rem[..term] : rem;
                if (bodySlice.Length > 0)
                {
                    if (_seqBuffer.Length + bodySlice.Length > MaxSequenceBytes)
                    {
                        ResetBuffer(ref _seqBuffer);
                        _state = State.Ground;
                        i += term >= 0 ? term : rem.Length;
                        continue;
                    }
                    _seqBuffer.Write(bodySlice);
                }
                if (term < 0) return;
                var termByte = rem[term];
                i += term + 1;
                if (termByte == 0x07)
                {
                    ProcessITerm2Sequence(_seqBuffer.GetBuffer().AsSpan(0, (int)_seqBuffer.Length));
                    ResetBuffer(ref _seqBuffer);
                    _state = State.Ground;
                }
                else
                {
                    _state = State.OscEsc;
                }
                continue;
            }

            var b = data[i++];
            switch (_state)
            {
                case State.AfterEsc:
                    if (b == (byte)'_')
                    {
                        _state = State.KittyPrefix;
                    }
                    else if (b == (byte)']')
                    {
                        _oscMatchIndex = 0;
                        _state = State.OscPrefix;
                    }
                    else if (b == 0x1B)
                    {
                        _state = State.AfterEsc;
                    }
                    else
                    {
                        _state = State.Ground;
                    }
                    break;

                case State.KittyPrefix:
                    if (b == (byte)'G')
                    {
                        _seqBuffer.SetLength(0);
                        _state = State.KittyBody;
                    }
                    else
                    {
                        _state = b == 0x1B ? State.AfterEsc : State.Ground;
                    }
                    break;

                case State.KittyEsc:
                    if (b == (byte)'\\')
                    {
                        ProcessKittySequence(_seqBuffer.GetBuffer().AsSpan(0, (int)_seqBuffer.Length));
                        ResetBuffer(ref _seqBuffer);
                        _state = State.Ground;
                    }
                    else
                    {
                        ResetBuffer(ref _seqBuffer);
                        _state = b == 0x1B ? State.AfterEsc : State.Ground;
                    }
                    break;

                case State.OscPrefix:
                    if (b == _oscMatchPrefix[_oscMatchIndex])
                    {
                        _oscMatchIndex++;
                        if (_oscMatchIndex == _oscMatchPrefix.Length)
                        {
                            _seqBuffer.SetLength(0);
                            _state = State.OscBody;
                        }
                    }
                    else
                    {
                        _state = b == 0x1B ? State.AfterEsc : State.Ground;
                    }
                    break;

                case State.OscEsc:
                    if (b == (byte)'\\')
                    {
                        ProcessITerm2Sequence(_seqBuffer.GetBuffer().AsSpan(0, (int)_seqBuffer.Length));
                        ResetBuffer(ref _seqBuffer);
                        _state = State.Ground;
                    }
                    else
                    {
                        ResetBuffer(ref _seqBuffer);
                        _state = b == 0x1B ? State.AfterEsc : State.Ground;
                    }
                    break;
            }
        }
    }

    private void ProcessKittySequence(ReadOnlySpan<byte> seq)
    {
        var semi = seq.IndexOf((byte)';');
        var headerBytes = semi >= 0 ? seq[..semi] : seq;
        var payloadBytes = semi >= 0 ? seq[(semi + 1)..] : ReadOnlySpan<byte>.Empty;

        var header = Encoding.ASCII.GetString(headerBytes);
        var action = '\0';
        uint imageId = 0;
        uint placementId = 0;
        var format = 32;
        var hasFormat = false;
        var width = 0;
        var height = 0;
        var cols = 0;
        var rows = 0;
        var zIndex = 0;
        var quiet = 0;
        var more = false;
        var zlib = false;
        var deleteTarget = 'a';
        var transmission = 'd';

        foreach (var part in header.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq != 1 || part.Length < 3) continue;
            var key = part[0];
            var val = part[2..];
            switch (key)
            {
                case 'a': action = val[0]; break;
                case 'i': uint.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out imageId); break;
                case 'p': uint.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out placementId); break;
                case 'f': hasFormat = int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out format); break;
                case 's': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out width); break;
                case 'v': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out height); break;
                case 'c': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out cols); break;
                case 'r': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out rows); break;
                case 'z': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out zIndex); break;
                case 'q': int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out quiet); break;
                case 'm': more = val == "1"; break;
                case 'o': zlib = val == "z"; break;
                case 'd': deleteTarget = val[0]; break;
                case 't': transmission = val[0]; break;
            }
        }

        // Capability query (a=q): respond OK so CLI tools (chafa, viu, kitten icat) detect Kitty support.
        if (action == 'q')
        {
            if (quiet == 0 && imageId != 0)
            {
                _replyWriter?.Invoke(Encoding.ASCII.GetBytes($"\x1b_Gi={imageId};OK\x1b\\"));
            }
            return;
        }

        // Delete command (a=d)
        if (action == 'd')
        {
            var (curRow, curCol) = _cursorProvider();
            _store.DeleteKitty(deleteTarget, imageId, placementId, curRow, curCol);
            return;
        }

        // Place previously transmitted image (a=p)
        if (action == 'p')
        {
            var (curRow, curCol) = _cursorProvider();
            _store.AddPlacement(imageId, placementId, curRow, curCol, cols, rows, zIndex, true, TerminalImageDimension.Auto, TerminalImageDimension.Auto);
            if (quiet == 0 && imageId != 0)
            {
                _replyWriter?.Invoke(Encoding.ASCII.GetBytes($"\x1b_Gi={imageId};OK\x1b\\"));
            }
            return;
        }

        // Only direct transmission (t=d, default) is decoded in-process; ignore file/shm paths for safety.
        if (transmission != 'd') return;

        if (!_kittyChunkActive)
        {
            var resolvedAction = action == '\0' ? 'T' : action;
            if (resolvedAction is not ('t' or 'T')) return;

            if (more)
            {
                _kittyChunkActive = true;
                _kittyChunkAction = resolvedAction;
                _kittyChunkImageId = imageId;
                _kittyChunkPlacementId = placementId;
                _kittyChunkFormat = hasFormat ? format : 32;
                _kittyChunkWidth = width;
                _kittyChunkHeight = height;
                _kittyChunkCols = cols;
                _kittyChunkRows = rows;
                _kittyChunkZIndex = zIndex;
                _kittyChunkQuiet = quiet;
                _kittyChunkZlib = zlib;
                _kittyChunkPayload.SetLength(0);
                AppendBase64Chunk(payloadBytes);
                return;
            }

            if (!TryDecodeBase64(payloadBytes, out var decoded)) return;
            CommitKittyImage(resolvedAction, imageId, placementId, hasFormat ? format : 32, width, height, cols, rows, zIndex, quiet, zlib, decoded);
        }
        else
        {
            AppendBase64Chunk(payloadBytes);
            if (more) return;

            var combined = _kittyChunkPayload.ToArray();
            var cAction = _kittyChunkAction;
            var cImgId = _kittyChunkImageId;
            var cPlaceId = _kittyChunkPlacementId;
            var cFormat = _kittyChunkFormat;
            var cWidth = _kittyChunkWidth;
            var cHeight = _kittyChunkHeight;
            var cCols = _kittyChunkCols;
            var cRows = _kittyChunkRows;
            var cZ = _kittyChunkZIndex;
            var cQuiet = _kittyChunkQuiet;
            var cZlib = _kittyChunkZlib;
            ResetKittyChunk();

            CommitKittyImage(cAction, cImgId, cPlaceId, cFormat, cWidth, cHeight, cCols, cRows, cZ, cQuiet, cZlib, combined);
        }
    }

    private void AppendBase64Chunk(ReadOnlySpan<byte> chunk)
    {
        if (chunk.IsEmpty) return;
        if (_kittyChunkPayload.Length > _store.MaxSingleImageBytes)
        {
            ResetKittyChunk();
            return;
        }
        if (TryDecodeBase64(chunk, out var decoded) && decoded.Length > 0)
        {
            _kittyChunkPayload.Write(decoded, 0, decoded.Length);
        }
    }

    private void CommitKittyImage(
        char action,
        uint requestedId,
        uint placementId,
        int format,
        int pixelWidth,
        int pixelHeight,
        int cols,
        int rows,
        int zIndex,
        int quiet,
        bool zlib,
        byte[] payload)
    {
        var storedId = _store.StoreKittyImage(requestedId, format, pixelWidth, pixelHeight, zlib, payload);
        if (storedId == 0)
        {
            if (quiet < 2 && requestedId != 0)
            {
                _replyWriter?.Invoke(Encoding.ASCII.GetBytes($"\x1b_Gi={requestedId};EINVAL:unsupported or oversized image\x1b\\"));
            }
            return;
        }

        if (action == 'T')
        {
            var (curRow, curCol) = _cursorProvider();
            _store.AddPlacement(storedId, placementId, curRow, curCol, cols, rows, zIndex, true, TerminalImageDimension.Auto, TerminalImageDimension.Auto);
        }

        if (quiet == 0 && requestedId != 0)
        {
            _replyWriter?.Invoke(Encoding.ASCII.GetBytes($"\x1b_Gi={requestedId};OK\x1b\\"));
        }
    }

    private void ProcessITerm2Sequence(ReadOnlySpan<byte> seq)
    {
        var colon = seq.IndexOf((byte)':');
        if (colon < 0) return;
        var argsText = Encoding.ASCII.GetString(seq[..colon]);
        var payloadBytes = seq[(colon + 1)..];

        var inline = false;
        var preserveAspectRatio = true;
        var widthSpec = TerminalImageDimension.Auto;
        var heightSpec = TerminalImageDimension.Auto;
        long declaredSize = 0;

        foreach (var part in argsText.Split(';', StringSplitOptions.RemoveEmptyEntries))
        {
            var eq = part.IndexOf('=');
            if (eq <= 0) continue;
            var key = part[..eq].Trim();
            var val = part[(eq + 1)..].Trim();
            if (key.Equals("inline", StringComparison.OrdinalIgnoreCase))
            {
                inline = val == "1";
            }
            else if (key.Equals("preserveAspectRatio", StringComparison.OrdinalIgnoreCase))
            {
                preserveAspectRatio = val != "0";
            }
            else if (key.Equals("width", StringComparison.OrdinalIgnoreCase))
            {
                widthSpec = ParseITermDimension(val);
            }
            else if (key.Equals("height", StringComparison.OrdinalIgnoreCase))
            {
                heightSpec = ParseITermDimension(val);
            }
            else if (key.Equals("size", StringComparison.OrdinalIgnoreCase))
            {
                long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out declaredSize);
            }
        }

        if (!inline) return;
        if (declaredSize > _store.MaxSingleImageBytes) return;
        if (!TryDecodeBase64(payloadBytes, out var decoded)) return;

        var id = _store.StoreEncodedImage(decoded);
        if (id == 0) return;

        var (curRow, curCol) = _cursorProvider();
        var cols = widthSpec.Unit == TerminalImageDimensionUnit.Cells ? (int)Math.Ceiling(widthSpec.Value) : 0;
        var rows = heightSpec.Unit == TerminalImageDimensionUnit.Cells ? (int)Math.Ceiling(heightSpec.Value) : 0;
        _store.AddPlacement(id, 0, curRow, curCol, cols, rows, zIndex: 1, preserveAspectRatio, widthSpec, heightSpec);
    }

    internal static TerminalImageDimension ParseITermDimension(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            return TerminalImageDimension.Auto;
        }
        if (value.EndsWith("px", StringComparison.OrdinalIgnoreCase)
            && double.TryParse(value[..^2], NumberStyles.Float, CultureInfo.InvariantCulture, out var px)
            && px > 0)
        {
            return new TerminalImageDimension(TerminalImageDimensionUnit.Pixels, px);
        }
        if (value.EndsWith('%')
            && double.TryParse(value[..^1], NumberStyles.Float, CultureInfo.InvariantCulture, out var pct)
            && pct > 0)
        {
            return new TerminalImageDimension(TerminalImageDimensionUnit.Percent, pct);
        }
        if (double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var cells) && cells > 0)
        {
            return new TerminalImageDimension(TerminalImageDimensionUnit.Cells, cells);
        }
        return TerminalImageDimension.Auto;
    }

    private static bool TryDecodeBase64(ReadOnlySpan<byte> ascii, out byte[] decoded)
    {
        decoded = [];
        var start = 0;
        var end = ascii.Length;
        while (start < end && ascii[start] <= (byte)' ') start++;
        while (end > start && ascii[end - 1] <= (byte)' ') end--;
        if (start >= end) return false;

        var trimmed = ascii[start..end];
        if ((trimmed.Length & 3) == 0 && trimmed.Length >= 4)
        {
            var pad = 0;
            if (trimmed[^1] == (byte)'=') pad++;
            if (trimmed[^2] == (byte)'=') pad++;
            var exactLen = ((trimmed.Length >> 2) * 3) - pad;
            if (exactLen > 0)
            {
                var buffer = new byte[exactLen];
                var status = Base64.DecodeFromUtf8(trimmed, buffer, out _, out var written);
                if (status == OperationStatus.Done && written == exactLen)
                {
                    decoded = buffer;
                    return true;
                }
            }
        }

        // Fallback if interior whitespace/newlines or unpadded Base64 exist in the payload.
        try
        {
            var str = Encoding.ASCII.GetString(trimmed);
            decoded = Convert.FromBase64String(str);
            return decoded.Length > 0;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    private void ResetKittyChunk()
    {
        _kittyChunkActive = false;
        ResetBuffer(ref _kittyChunkPayload);
    }
}
