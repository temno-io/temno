using System.Buffers.Binary;
using System.Text;

namespace Temno.Media.Search;

/// <summary>
/// Pure-C# SentencePiece BPE tokenizer reading Google's Gemma/SigLIP 2 <c>tokenizer.model</c>
/// protobuf directly (zero external NuGet dependencies). Matches Hugging Face
/// <c>GemmaTokenizerFast</c> (<c>tokenizer.json</c>) token-for-token: replaces ASCII space with
/// U+2581 (<c>▁</c>), applies UTF-8 byte fallback (<c>&lt;0x00&gt;..&lt;0xFF&gt;</c>), greedily
/// merges adjacent pairs by highest SentencePiece piece score, appends <c>&lt;eos&gt;</c>, and
/// right-pads with <c>&lt;pad&gt;</c> to fixed length (64 for SigLIP 2).
/// </summary>
public sealed class SentencePieceBpeTokenizer
{
    public const int DefaultContextLength = 64;
    private const char Metaspace = '\u2581';

    private readonly Dictionary<string, PieceInfo> _vocab;
    private readonly int[] _byteTokenIds;
    private readonly string[] _byteTokenPieces;

    private readonly record struct PieceInfo(int Id, float Score, int Type);

    private SentencePieceBpeTokenizer(
        Dictionary<string, PieceInfo> vocab,
        int[] byteTokenIds,
        string[] byteTokenPieces,
        int padId,
        int eosId,
        int unkId)
    {
        _vocab = vocab;
        _byteTokenIds = byteTokenIds;
        _byteTokenPieces = byteTokenPieces;
        PadId = padId;
        EosId = eosId;
        UnkId = unkId;
    }

    public int VocabSize => _vocab.Count;
    public int PadId { get; }
    public int EosId { get; }
    public int UnkId { get; }

    public static bool TryLoad(string path, out SentencePieceBpeTokenizer? tokenizer, out string? error)
    {
        tokenizer = null;
        error = null;
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            error = $"Tokenizer file '{path}' was not found.";
            return false;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            return TryLoadFromBytes(bytes, out tokenizer, out error);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            error = $"Could not load tokenizer '{path}': {ex.Message}";
            return false;
        }
    }

    internal static bool TryLoadFromBytes(ReadOnlySpan<byte> data, out SentencePieceBpeTokenizer? tokenizer, out string? error)
    {
        tokenizer = null;
        error = null;
        if (data.Length == 0)
        {
            error = "Tokenizer model file is empty.";
            return false;
        }

        var vocab = new Dictionary<string, PieceInfo>(256_000, StringComparer.Ordinal);
        var byteTokenIds = new int[256];
        Array.Fill(byteTokenIds, -1);
        var byteTokenPieces = new string[256];

        var padId = 0;
        var eosId = 1;
        var unkId = 3;
        var pieceIndex = 0;

        try
        {
            var offset = 0;
            while (offset < data.Length)
            {
                var tag = ReadVarint(data, ref offset);
                var fieldNumber = (int)(tag >> 3);
                var wireType = (int)(tag & 7);

                if (fieldNumber == 1 && wireType == 2)
                {
                    var len = checked((int)ReadVarint(data, ref offset));
                    if (len < 0 || len > data.Length - offset)
                        throw new InvalidDataException("Truncated SentencePiece piece entry.");
                    var pieceSlice = data.Slice(offset, len);
                    offset += len;

                    ParsePiece(pieceSlice, out var piece, out var score, out var type);
                    var id = pieceIndex++;
                    vocab.TryAdd(piece, new PieceInfo(id, score, type));
                    if (type == 6 && TryParseByteToken(piece, out var byteVal))
                    {
                        byteTokenIds[byteVal] = id;
                        byteTokenPieces[byteVal] = piece;
                    }
                }
                else if (fieldNumber == 2 && wireType == 2)
                {
                    var len = checked((int)ReadVarint(data, ref offset));
                    if (len < 0 || len > data.Length - offset)
                        throw new InvalidDataException("Truncated SentencePiece trainer spec.");
                    var specSlice = data.Slice(offset, len);
                    offset += len;
                    ParseTrainerSpecIds(specSlice, ref unkId, ref eosId, ref padId);
                }
                else
                {
                    SkipField(data, wireType, ref offset);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException or IndexOutOfRangeException or ArgumentOutOfRangeException)
        {
            error = $"Invalid SentencePiece protobuf: {ex.Message}";
            return false;
        }

        if (pieceIndex == 0)
        {
            error = "Tokenizer model contains no vocabulary pieces.";
            return false;
        }

        tokenizer = new SentencePieceBpeTokenizer(vocab, byteTokenIds, byteTokenPieces, padId, eosId, unkId);
        return true;
    }

    /// <summary>
    /// Encodes <paramref name="text"/> into a fixed-length <c>int64</c> token ID buffer for SigLIP 2
    /// (<c>input_ids [1, contextLength]</c>). SigLIP 2 was trained on lowercased text
    /// (<c>do_lower_case: true</c>), so <paramref name="lowercase"/> defaults to <see langword="true"/>.
    /// </summary>
    public long[] Encode(string? text, int contextLength = DefaultContextLength, bool lowercase = true)
    {
        if (contextLength <= 0)
            throw new ArgumentOutOfRangeException(nameof(contextLength), "Context length must be positive.");

        var ids = new long[contextLength];
        if (PadId != 0)
            Array.Fill(ids, PadId);

        var raw = text ?? string.Empty;
        if (lowercase && raw.Length > 0)
            raw = raw.ToLowerInvariant();

        var tokenIds = EncodeRawIds(raw);

        // SigLIP 2 appends <eos> and right-pads with <pad> to contextLength (no <bos>).
        var maxBody = Math.Max(0, contextLength - 1);
        var bodyCount = Math.Min(tokenIds.Count, maxBody);
        for (var i = 0; i < bodyCount; i++)
            ids[i] = tokenIds[i];

        ids[bodyCount] = EosId;
        return ids;
    }

    /// <summary>Encodes raw token IDs before EOS/padding (exposed for exact tokenizer parity tests).</summary>
    internal List<int> EncodeRawIds(string text)
    {
        if (string.IsNullOrEmpty(text))
            return [];

        var normalized = text.Replace(' ', Metaspace);
        var symbols = new List<string>(normalized.Length);
        Span<byte> utf8Buf = stackalloc byte[4];

        foreach (var rune in normalized.EnumerateRunes())
        {
            var s = rune.ToString();
            if (_vocab.ContainsKey(s))
            {
                symbols.Add(s);
            }
            else
            {
                var written = rune.EncodeToUtf8(utf8Buf);
                for (var b = 0; b < written; b++)
                {
                    var piece = _byteTokenPieces[utf8Buf[b]];
                    symbols.Add(piece ?? string.Empty);
                }
            }
        }

        // Greedy SentencePiece BPE merge: pick the adjacent pair whose merged token exists in
        // vocab (NORMAL=1 or USER_DEFINED=4) with the highest piece score (tie-break leftmost).
        while (symbols.Count > 1)
        {
            var bestScore = float.NegativeInfinity;
            var bestPos = -1;
            string? bestMerged = null;

            for (var i = 0; i < symbols.Count - 1; i++)
            {
                var left = symbols[i];
                var right = symbols[i + 1];
                if (left.Length == 0 || right.Length == 0)
                    continue;
                var candidate = string.Concat(left, right);
                if (_vocab.TryGetValue(candidate, out var info) && info.Type is 1 or 4)
                {
                    if (info.Score > bestScore)
                    {
                        bestScore = info.Score;
                        bestPos = i;
                        bestMerged = candidate;
                    }
                }
            }

            if (bestPos < 0 || bestMerged is null)
                break;

            symbols[bestPos] = bestMerged;
            symbols.RemoveAt(bestPos + 1);
        }

        var result = new List<int>(symbols.Count);
        foreach (var sym in symbols)
        {
            if (sym.Length > 0 && _vocab.TryGetValue(sym, out var info))
                result.Add(info.Id);
            else
                result.Add(UnkId);
        }

        return result;
    }

    private static void ParsePiece(ReadOnlySpan<byte> data, out string piece, out float score, out int type)
    {
        piece = string.Empty;
        score = 0f;
        type = 1; // NORMAL

        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);

            if (fieldNumber == 1 && wireType == 2)
            {
                var len = checked((int)ReadVarint(data, ref offset));
                if (len < 0 || len > data.Length - offset)
                    throw new InvalidDataException("Truncated piece string.");
                piece = Encoding.UTF8.GetString(data.Slice(offset, len));
                offset += len;
            }
            else if (fieldNumber == 2 && wireType == 5)
            {
                if (4 > data.Length - offset)
                    throw new InvalidDataException("Truncated piece score.");
                score = BinaryPrimitives.ReadSingleLittleEndian(data.Slice(offset, 4));
                offset += 4;
            }
            else if (fieldNumber == 3 && wireType == 0)
            {
                type = checked((int)ReadVarint(data, ref offset));
            }
            else
            {
                SkipField(data, wireType, ref offset);
            }
        }
    }

    private static void ParseTrainerSpecIds(ReadOnlySpan<byte> data, ref int unkId, ref int eosId, ref int padId)
    {
        var offset = 0;
        while (offset < data.Length)
        {
            var tag = ReadVarint(data, ref offset);
            var fieldNumber = (int)(tag >> 3);
            var wireType = (int)(tag & 7);

            if (wireType == 0 && fieldNumber is 40 or 42 or 43)
            {
                var value = checked((int)ReadVarint(data, ref offset));
                if (fieldNumber == 40) unkId = value;
                else if (fieldNumber == 42) eosId = value;
                else if (fieldNumber == 43) padId = value;
            }
            else
            {
                SkipField(data, wireType, ref offset);
            }
        }
    }

    private static bool TryParseByteToken(string piece, out byte value)
    {
        value = 0;
        if (piece.Length != 6 || !piece.StartsWith("<0x", StringComparison.Ordinal) || piece[5] != '>')
            return false;
        return byte.TryParse(piece.AsSpan(3, 2), System.Globalization.NumberStyles.HexNumber, null, out value);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong result = 0;
        var shift = 0;
        while (offset < data.Length)
        {
            var b = data[offset++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0)
                return result;
            shift += 7;
            if (shift >= 64)
                throw new InvalidDataException("Varint exceeds 64 bits.");
        }

        throw new InvalidDataException("Unexpected EOF while reading varint.");
    }

    private static void SkipField(ReadOnlySpan<byte> data, int wireType, ref int offset)
    {
        switch (wireType)
        {
            case 0:
                ReadVarint(data, ref offset);
                break;
            case 1:
                if (8 > data.Length - offset) throw new InvalidDataException("Truncated 64-bit field.");
                offset += 8;
                break;
            case 2:
                var len = checked((int)ReadVarint(data, ref offset));
                if (len < 0 || len > data.Length - offset) throw new InvalidDataException("Truncated length-delimited field.");
                offset += len;
                break;
            case 5:
                if (4 > data.Length - offset) throw new InvalidDataException("Truncated 32-bit field.");
                offset += 4;
                break;
            default:
                throw new InvalidDataException($"Unsupported protobuf wire type {wireType}.");
        }
    }
}
