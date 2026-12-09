#nullable enable
using System;
using System.Linq;

namespace Crescendarr.Core.Domain;

/// <summary>
/// M22: structural integrity of an incoming MPEG audio file, pure (bytes in, verdict out).
/// Real SABnzbd reported a job "Completed" with an article missing when the NZB carried no par2 data, and stock Lidarr's
/// client exposes no article-health signal. A download with a hole in it must not replace a good library file, so every
/// incoming MP3 must be an unbroken chain of valid MPEG frames from the end of its ID3v2 tag to the end of the file
/// (ignoring a trailing ID3v1 tag and an APEv2 tag). This is a necessary check, not proof of perfect audio: a damaged
/// frame payload with intact headers is not detected, and non-MPEG formats are not checked here.
/// </summary>
public static class AudioIntegrity
{
    private static readonly int[,] BitratesV1 =
    {
        { 0, 32, 64, 96, 128, 160, 192, 224, 256, 288, 320, 352, 384, 416, 448, -1 }, // Layer I
        { 0, 32, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, 384, -1 },    // Layer II
        { 0, 32, 40, 48, 56, 64, 80, 96, 112, 128, 160, 192, 224, 256, 320, -1 },     // Layer III
    };

    private static readonly int[,] BitratesV2 =
    {
        { 0, 32, 48, 56, 64, 80, 96, 112, 128, 144, 160, 176, 192, 224, 256, -1 },    // Layer I
        { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, -1 },         // Layer II and III
        { 0, 8, 16, 24, 32, 40, 48, 56, 64, 80, 96, 112, 128, 144, 160, -1 },
    };

    private static readonly int[] SampleRatesV1 = { 44100, 48000, 32000 };

    /// <summary>Null when the file is a continuous MPEG frame chain; otherwise the reason and byte offset.</summary>
    public static string? Mp3Problem(ReadOnlySpan<byte> data)
    {
        var (position, end) = Mp3AudioBounds(data);
        if (position >= end) return "no audio frames after the tags";
        var frames = 0;
        while (position < end)
        {
            if (end - position < 4)
                return $"trailing {end - position} bytes at {position} do not form a complete MPEG frame header";
            var length = FrameLength(data.Slice(position, 4));
            if (length <= 0) return $"lost MPEG frame sync at byte {position} after {frames} frames (hole or corruption)";
            if (length > end - position)
                return $"truncated MPEG frame at byte {position} after {frames} frames (expected {length} bytes, found {end - position})";
            position += length;
            frames++;
        }

        // Even a complete final header is not evidence of a complete last frame.
        // A file cut short after that header must fail closed, including one-byte truncations.
        return frames == 0 ? "no audio frames" : null;
    }

    /// <summary>
    /// The byte range [Start, End) that <see cref="Mp3Problem"/> treats as MPEG audio: after one leading ID3v2 tag (its
    /// declared size, plus a footer when flagged), and before a trailing ID3v1 tag, a strictly self-consistent Lyrics3 v2.00
    /// block immediately before that ID3v1 tag, and an APEv2 tag. Start may be at or after End (no audio): callers check
    /// <see cref="Mp3Problem"/> first. Shared by the integrity check and the metadata-independent payload identity, so the
    /// two can never disagree about where the audio is.
    /// </summary>
    public static (int Start, int End) Mp3AudioBounds(ReadOnlySpan<byte> data)
    {
        var position = 0;
        if (data.Length >= 10 && data[0] == 'I' && data[1] == 'D' && data[2] == '3')
        {
            var size = ((data[6] & 0x7F) << 21) | ((data[7] & 0x7F) << 14) | ((data[8] & 0x7F) << 7) | (data[9] & 0x7F);
            position = 10 + size + ((data[5] & 0x10) != 0 ? 10 : 0);
        }

        var end = data.Length;
        var hasId3v1 = false;
        if (end - position >= 128 && data[end - 128] == 'T' && data[end - 127] == 'A' && data[end - 126] == 'G') { end -= 128; hasId3v1 = true; }

        // M30: a Lyrics3 v2.00 block immediately before the ID3v1 tag is metadata, not audio. Only an exactly
        // self-consistent block is skipped (see Lyrics3V2Start); anything else stays part of the audio and is refused.
        if (hasId3v1 && Lyrics3V2Start(data, position, end) is { } lyrics) end = lyrics;
        if (end - position >= 32 && data.Slice(end - 32, 8).SequenceEqual("APETAGEX"u8))
        {
            var tag = data.Slice(end - 32, 32);
            var size = tag[12] | (tag[13] << 8) | (tag[14] << 16) | (tag[15] << 24);
            var hasHeader = (tag[23] & 0x80) != 0;
            end -= size + (hasHeader ? 32 : 0);
        }

        return (position, end);
    }

    /// <summary>M29 review: the diagnosis examines at most this many bytes after the break (resync search and zero-run).</summary>
    public const int ResyncScanBudgetBytes = 4 * 1024 * 1024;

    /// <summary>
    /// M29, DIAGNOSIS ONLY: for a file <see cref="Mp3Problem"/> refused, describe where and how the frame chain broke so an
    /// operator can tell a mid-stream hole from trailing data. It never changes acceptance: the file stays refused.
    /// </summary>
    public static Mp3Diagnosis? Diagnose(ReadOnlySpan<byte> data)
    {
        if (Mp3Problem(data) == null) return null;
        var start = 0;
        if (data.Length >= 10 && data[0] == 'I' && data[1] == 'D' && data[2] == '3')
        {
            var size = ((data[6] & 0x7F) << 21) | ((data[7] & 0x7F) << 14) | ((data[8] & 0x7F) << 7) | (data[9] & 0x7F);
            start = 10 + size + ((data[5] & 0x10) != 0 ? 10 : 0);
        }

        var end = data.Length;
        var hasId3v1 = false;
        if (end - start >= 128 && data[end - 128] == 'T' && data[end - 127] == 'A' && data[end - 126] == 'G') { end -= 128; hasId3v1 = true; }
        if (hasId3v1 && Lyrics3V2Start(data, start, end) is { } lyrics) end = lyrics;
        if (end - start >= 32 && data.Slice(end - 32, 8).SequenceEqual("APETAGEX"u8))
        {
            var tag = data.Slice(end - 32, 32);
            end -= (tag[12] | (tag[13] << 8) | (tag[14] << 16) | (tag[15] << 24)) + ((tag[23] & 0x80) != 0 ? 32 : 0);
        }

        var position = Math.Max(0, start);
        var frames = 0;
        int? declared = null;
        while (position >= 0 && position + 4 <= end && position < data.Length)
        {
            var length = FrameLength(data.Slice(position, 4));
            if (length <= 0 || length > end - position) break;
            if (frames == 0) declared = DeclaredFrames(data.Slice(position, length));
            position += length;
            frames++;
        }

        var breakAt = Math.Clamp(position, 0, data.Length);
        // Bounded (M29 review): at most ResyncScanBudgetBytes after the break are examined, so a huge malformed file cannot
        // make the diagnosis expensive. Each probe checks at most four frame headers. Acceptance never depends on this.
        int? resync = null;
        var scanLimit = (int)Math.Min((long)end, (long)breakAt + 1 + ResyncScanBudgetBytes);
        for (var probe = breakAt + 1; probe + 4 <= scanLimit && resync == null; probe++)
        {
            if (data[probe] != 0xFF) continue;
            var at = probe;
            var chained = 0;
            while (chained < 4 && at + 4 <= end && FrameLength(data.Slice(at, 4)) is var l and > 0 && l <= end - at) { at += l; chained++; }
            if (chained == 4) resync = probe;
        }

        var tail = data[breakAt..];
        var exhausted = resync == null && scanLimit < end;
        return new Mp3Diagnosis(breakAt, frames, data.Length, Math.Max(0, end - breakAt), declared, resync,
            Signature(tail[..Math.Min(tail.Length, ResyncScanBudgetBytes)]), exhausted ? ResyncScanBudgetBytes : null);
    }

    /// <summary>
    /// M30: the start offset of a Lyrics3 v2.00 block that ends exactly at <paramref name="end"/> (the start of a present
    /// ID3v1 tag), or null. Narrow by design, matching the operator-verified real trailer
    /// ("LYRICSBEGIN" + fields + 6-digit size + "LYRICS200"):
    /// the end marker is "LYRICS200"; the six preceding bytes are ASCII digits giving the length N of "LYRICSBEGIN" plus
    /// all fields; the block begins with "LYRICSBEGIN" at end-15-N, at or after the audio start; the fields fill exactly
    /// N-11 bytes, each a 3-letter upper-case ID, a 5-digit ASCII length and that many bytes; there is at least one field.
    /// Lyrics3 v1, a block not followed by ID3v1, any trailing byte between the block and ID3v1, or any length or field
    /// inconsistency is NOT recognised, so the bytes remain part of the audio and the file is refused as before.
    /// Recognising the block says nothing about the audio: the frame chain before it is still checked in full.
    /// </summary>
    private static int? Lyrics3V2Start(ReadOnlySpan<byte> data, int audioStart, int end)
    {
        const int Footer = 6 + 9; // size digits + "LYRICS200"
        if (end - audioStart < Footer + 11 + 8 || !data.Slice(end - 9, 9).SequenceEqual("LYRICS200"u8)) return null;
        if (!Digits(data.Slice(end - Footer, 6), out var length) || length < 11 + 8) return null;
        var start = end - Footer - length;
        if (start < audioStart || !data.Slice(start, 11).SequenceEqual("LYRICSBEGIN"u8)) return null;
        var field = start + 11;
        var fields = 0;
        while (field < start + length)
        {
            if (start + length - field < 8) return null;
            for (var i = 0; i < 3; i++) if (data[field + i] is < (byte)'A' or > (byte)'Z') return null;
            if (!Digits(data.Slice(field + 3, 5), out var size)) return null;
            field += 8 + size;
            fields++;
        }

        return field == start + length && fields > 0 ? start : null;
    }

    private static bool Digits(ReadOnlySpan<byte> text, out int value)
    {
        value = 0;
        foreach (var b in text)
        {
            if (b is < (byte)'0' or > (byte)'9') return false;
            value = (value * 10) + (b - '0');
        }

        return true;
    }

    private static int? DeclaredFrames(ReadOnlySpan<byte> frame)
    {
        // Xing/Info (LAME) or VBRI header inside the first frame; the frame-count field is big-endian.
        foreach (var offset in new[] { 13, 21, 36 })
        {
            if (frame.Length < offset + 12) continue;
            var id = frame.Slice(offset, 4);
            if ((id.SequenceEqual("Xing"u8) || id.SequenceEqual("Info"u8)) && (frame[offset + 7] & 1) != 0)
                return (frame[offset + 8] << 24) | (frame[offset + 9] << 16) | (frame[offset + 10] << 8) | frame[offset + 11];
        }

        if (frame.Length >= 32 + 18 && frame.Slice(32 + 4, 4).SequenceEqual("VBRI"u8))
            return (frame[36 + 14] << 24) | (frame[36 + 15] << 16) | (frame[36 + 16] << 8) | frame[36 + 17];
        return null;
    }

    private static string Signature(ReadOnlySpan<byte> tail)
    {
        if (tail.IsEmpty) return "end of file";
        if (tail.StartsWith("LYRICSBEGIN"u8)) return "'LYRICSBEGIN' (looks like a Lyrics3 tag; not accepted by this build)";
        if (tail.StartsWith("APETAGEX"u8)) return "'APETAGEX' (looks like an APE tag header in an unsupported position)";
        if (tail.StartsWith("ID3"u8)) return "'ID3' (looks like a second ID3v2 tag)";
        if (tail.StartsWith("3DI"u8)) return "'3DI' (looks like an ID3v2 footer)";
        if (tail.StartsWith("TAG"u8)) return "'TAG' (looks like an ID3v1 tag in an unsupported position)";
        var zeroRun = tail.IndexOfAnyExcept((byte)0);
        if (zeroRun < 0) zeroRun = tail.Length;
        if (zeroRun >= 16) return System.FormattableString.Invariant($"a run of {zeroRun} zero bytes (typical of a zero-filled gap)");
        var sample = tail[..Math.Min(16, tail.Length)];
        var hex = Convert.ToHexString(sample).ToLowerInvariant();
        var text = new string(sample.ToArray().Select(b => b is >= 0x20 and < 0x7F ? (char)b : '.').ToArray());
        return $"unrecognised bytes {hex} \"{text}\"";
    }

    private static int FrameLength(ReadOnlySpan<byte> h)
    {
        if (h[0] != 0xFF || (h[1] & 0xE0) != 0xE0) return 0;
        var version = (h[1] >> 3) & 3;      // 0 = MPEG 2.5, 1 = reserved, 2 = MPEG 2, 3 = MPEG 1
        var layer = (h[1] >> 1) & 3;        // 1 = III, 2 = II, 3 = I, 0 = reserved
        var bitrateIndex = h[2] >> 4;
        var rateIndex = (h[2] >> 2) & 3;
        var padding = (h[2] >> 1) & 1;
        if (version == 1 || layer == 0 || bitrateIndex is 0 or 15 || rateIndex == 3) return 0;
        var layerRow = 3 - layer;           // 0 = Layer I, 1 = II, 2 = III
        var kbps = version == 3 ? BitratesV1[layerRow, bitrateIndex] : BitratesV2[layerRow, bitrateIndex];
        var rate = SampleRatesV1[rateIndex] / (version == 3 ? 1 : version == 2 ? 2 : 4);
        if (kbps <= 0) return 0;
        if (layer == 3) return (12 * kbps * 1000 / rate + padding) * 4;
        if (layer == 1 && version != 3) return 72 * kbps * 1000 / rate + padding;
        return 144 * kbps * 1000 / rate + padding;
    }
}

/// <summary>Where an MPEG frame chain broke. Diagnostic text only; never an acceptance decision.</summary>
public sealed record Mp3Diagnosis(int BreakOffset, int FramesBeforeBreak, int FileLength, int AudioBytesAfterBreak, int? DeclaredFrames, int? ResyncOffset, string BytesAtBreak,
    int? ResyncSearchLimitedTo = null)
{
    public override string ToString()
    {
        var at = FileLength == 0 ? 0 : 100.0 * BreakOffset / FileLength;
        var text = new System.Text.StringBuilder(System.FormattableString.Invariant($"diagnosis: break at {at:0.00}% of the file after {FramesBeforeBreak} frames, {AudioBytesAfterBreak} bytes before the recognised end tags; "));
        text.Append(ResyncOffset is { } r
            ? System.FormattableString.Invariant($"valid frames resume at byte {r}, so data is missing or damaged INSIDE the audio; ")
            : ResyncSearchLimitedTo is { } limit
                ? System.FormattableString.Invariant($"no valid frame chain resumes within the {limit} bytes examined after the break (search bounded); ")
                : "no valid frame chain resumes before the end; ");
        text.Append("bytes at the break: ").Append(BytesAtBreak);
        if (DeclaredFrames is { } d) text.Append(System.FormattableString.Invariant($"; the encoder header declares {d} frames"));
        return text.Append(". The file is still refused.").ToString();
    }
}

