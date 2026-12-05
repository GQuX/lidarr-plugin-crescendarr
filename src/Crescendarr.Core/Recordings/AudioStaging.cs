#nullable enable
using System;
using System.Buffers.Binary;
using System.Text;

// M31b-2b.2: PURE staging logic (no I/O). Container identification by magic bytes (the extension proves nothing: fpcalc's
// FFmpeg probes content, docs/architecture/m31b2-decoder-isolation.md), where the audio starts, how many bytes a 120 s
// window needs, whether an MP4 is self-contained, and the run's byte budget. The plugin's stager does the bounded I/O.
namespace Crescendarr.Core.Recordings;

public enum AudioContainer { Unsupported, Flac, Mp3, Wav, Ogg, Mp4 }

public static class StagingPolicy
{
    public const int WindowSeconds = 120;
    public const int PrefixSlackSeconds = 15;
    public const long MaxFileBytes = 256L * 1024 * 1024;
    public const long DefaultRunReadBudget = 512L * 1024 * 1024;
    public const long MaxRunReadBudget = 2L * 1024 * 1024 * 1024;
    public const long RetainedQuotaBytes = 512L * 1024 * 1024;
    public const int ChunkBytes = 1024 * 1024;
    public const int MaxPrefixRetries = 1;
    public const int MaxHeaderBytes = 32 * 1024 * 1024;
    public const string PolicyVersion = "staging-v1";
}

public sealed record ContainerInfo(AudioContainer Container, long AudioStart, bool NeedsMoreHeader, string? Refusal)
{
    /// <summary>The fpcalc -format name forced for this container (decoder isolation mitigation 1).</summary>
    public string? ForcedFormat => Container switch
    {
        AudioContainer.Flac => "flac",
        AudioContainer.Mp3 => "mp3",
        AudioContainer.Wav => "wav",
        AudioContainer.Ogg => "ogg",
        AudioContainer.Mp4 => "mov",
        _ => null,
    };
}

public static class AudioContainers
{
    /// <summary>
    /// Identify the container from the first bytes of the file and find where the audio starts. NeedsMoreHeader: the
    /// metadata (an ID3v2 tag or FLAC metadata blocks, e.g. large embedded art) extends past <paramref name="header"/>;
    /// call again with at least AudioStart bytes. Anything not positively identified is Unsupported (refused).
    /// </summary>
    public static ContainerInfo Identify(ReadOnlySpan<byte> header, long fileSize)
    {
        if (header.Length < 12) return Refuse("file too short to identify");
        long offset = 0;
        if (header[..3].SequenceEqual("ID3"u8))
        {
            if (header.Length < 10) return Refuse("truncated ID3v2 header");
            var flags = header[5];
            if ((header[6] | header[7] | header[8] | header[9]) >= 0x80) return Refuse("malformed ID3v2 size");
            var size = (header[6] << 21) | (header[7] << 14) | (header[8] << 7) | header[9];
            offset = 10L + size + ((flags & 0x10) != 0 ? 10 : 0);
            if (offset >= fileSize) return Refuse("ID3v2 tag larger than the file");
            if (offset + 12 > header.Length) return new ContainerInfo(AudioContainer.Unsupported, offset + 4096, true, null);
            header = header[(int)offset..];
        }

        if (header[..4].SequenceEqual("fLaC"u8)) return Flac(header, offset, fileSize);
        if (offset == 0 && header[..4].SequenceEqual("RIFF"u8) && header[8..12].SequenceEqual("WAVE"u8)) return new ContainerInfo(AudioContainer.Wav, 0, false, null);
        if (offset == 0 && header[..4].SequenceEqual("OggS"u8)) return new ContainerInfo(AudioContainer.Ogg, 0, false, null);
        if (offset == 0 && header[4..8].SequenceEqual("ftyp"u8)) return new ContainerInfo(AudioContainer.Mp4, 0, false, null);
        if (FrameSync(header)) return new ContainerInfo(AudioContainer.Mp3, offset, false, null);
        return Refuse("unsupported or unrecognised container");
    }

    private static ContainerInfo Refuse(string why) => new ContainerInfo(AudioContainer.Unsupported, 0, false, why);

    /// <summary>MPEG audio frame sync with a valid layer III / bitrate / sample-rate header (not just 0xFFE).</summary>
    private static bool FrameSync(ReadOnlySpan<byte> h)
    {
        if (h.Length < 4 || h[0] != 0xFF || (h[1] & 0xE0) != 0xE0) return false;
        var version = (h[1] >> 3) & 3;
        var layer = (h[1] >> 1) & 3;
        var bitrate = (h[2] >> 4) & 0xF;
        var rate = (h[2] >> 2) & 3;
        return version != 1 && layer == 1 && bitrate != 0 && bitrate != 0xF && rate != 3;
    }

    /// <summary>Walk FLAC metadata blocks (type + 24-bit length, last-block flag) to the first audio frame.</summary>
    private static ContainerInfo Flac(ReadOnlySpan<byte> h, long baseOffset, long fileSize)
    {
        long pos = 4;
        for (var blocks = 0; blocks < 1024; blocks++)
        {
            if (pos + 4 > h.Length) return new ContainerInfo(AudioContainer.Flac, baseOffset + pos + 4, true, null);
            var last = (h[(int)pos] & 0x80) != 0;
            var type = h[(int)pos] & 0x7F;
            if (type == 127) return Refuse("invalid FLAC metadata block type");
            var length = (h[(int)pos + 1] << 16) | (h[(int)pos + 2] << 8) | h[(int)pos + 3];
            pos += 4 + length;
            if (baseOffset + pos > fileSize) return Refuse("FLAC metadata extends past the end of the file");
            if (baseOffset + pos > StagingPolicy.MaxHeaderBytes) return Refuse("FLAC metadata larger than 32 MiB");
            if (last) return new ContainerInfo(AudioContainer.Flac, baseOffset + pos, false, null);
        }

        return Refuse("too many FLAC metadata blocks");
    }

    /// <summary>
    /// Bytes to stage for a window of <paramref name="windowSeconds"/> (0 = whole file): audio start plus the proportional
    /// share of the audio for window + slack, plus 5 %. MP4 always needs the whole file (its index may be at the end).
    /// Null: the file must not be staged (over the per-file cap, or unknown duration for a prefix).
    /// </summary>
    public static long? PrefixBytes(ContainerInfo info, long fileSize, long catalogDurationMs, int windowSeconds, int attempt)
    {
        if (info.Container == AudioContainer.Unsupported || fileSize <= 0) return null;
        long wanted;
        if (info.Container == AudioContainer.Mp4 || windowSeconds == 0) wanted = fileSize;
        else
        {
            if (catalogDurationMs <= 0) return null;
            var seconds = catalogDurationMs / 1000.0;
            var share = Math.Min(1.0, (windowSeconds + StagingPolicy.PrefixSlackSeconds) / seconds) * 1.05;
            wanted = info.AudioStart + (long)Math.Ceiling((fileSize - info.AudioStart) * share);
            for (var i = 0; i < attempt; i++) wanted = info.AudioStart + (wanted - info.AudioStart) * 2;   // the one bounded retry doubles
            wanted = Math.Min(wanted, fileSize);
        }

        return wanted > StagingPolicy.MaxFileBytes ? null : wanted;
    }

    /// <summary>
    /// MP4/QuickTime: every data reference ('dref' entry) must be self-contained (flags bit 0). The pinned FFmpeg does not
    /// follow external references (enable_drefs off), but this is enforced independently (decoder isolation mitigation 2).
    /// Null = self-contained; otherwise the reason to refuse. Malformed box structure is refused.
    /// </summary>
    public static string? Mp4ExternalReference(ReadOnlySpan<byte> file)
    {
        var found = 0;
        return Walk(file, 0, file.Length, 0, ref found);
    }

    private static string? Walk(ReadOnlySpan<byte> data, long start, long end, int depth, ref int found)
    {
        if (depth > 12) return "MP4 boxes nested too deeply";
        var i = start;
        while (i + 8 <= end)
        {
            long size = BinaryPrimitives.ReadUInt32BigEndian(data[(int)i..]);
            var kind = Encoding.ASCII.GetString(data.Slice((int)i + 4, 4));
            long header = 8;
            if (size == 1)
            {
                if (i + 16 > end) return "truncated MP4 box";
                size = (long)BinaryPrimitives.ReadUInt64BigEndian(data[((int)i + 8)..]);
                header = 16;
            }
            else if (size == 0) size = end - i;
            if (size < header || i + size > end) return "malformed MP4 box size";
            if (kind is "moov" or "trak" or "mdia" or "minf" or "dinf")
            {
                var problem = Walk(data, i + header, i + size, depth + 1, ref found);
                if (problem != null) return problem;
            }
            else if (kind == "dref")
            {
                var body = data.Slice((int)(i + header), (int)(size - header));
                if (body.Length < 8) return "truncated dref";
                var count = BinaryPrimitives.ReadUInt32BigEndian(body[4..]);
                var p = 8;
                for (var e = 0; e < count; e++)
                {
                    if (p + 12 > body.Length) return "truncated dref entry";
                    var entrySize = (int)BinaryPrimitives.ReadUInt32BigEndian(body[p..]);
                    if (entrySize < 12 || p + entrySize > body.Length) return "malformed dref entry";
                    var flags = BinaryPrimitives.ReadUInt32BigEndian(body[(p + 8)..]) & 0xFFFFFF;
                    found++;
                    if ((flags & 1) == 0) return "MP4 data reference to external media (not self-contained)";
                    p += entrySize;
                }
            }

            i += size;
        }

        return null;
    }
}

/// <summary>
/// The run's staging-read budget, in ACTUAL bytes requested from the share (design §3.2b). A chunk is admitted only if
/// it fits before it is allocated or read; abandoned chunks count in full; discarded attempts keep their bytes.
/// </summary>
public sealed class StagingBudget
{
    public StagingBudget(long limitBytes)
    {
        if (limitBytes <= 0 || limitBytes > StagingPolicy.MaxRunReadBudget) throw new ArgumentOutOfRangeException(nameof(limitBytes));
        Limit = limitBytes;
    }

    public long Limit { get; }
    public long Read { get; private set; }
    public long Abandoned { get; private set; }
    public long Discarded { get; private set; }
    public int Attempts { get; private set; }
    public int Retries { get; private set; }

    public long Remaining => Limit - Read - Abandoned;

    public bool TryAdmit(long bytes) => bytes > 0 && bytes <= Remaining;

    public void Completed(long bytes) => Read += bytes;

    /// <summary>A chunk that timed out: its bytes are unknown, so the whole request counts.</summary>
    public void Abandon(long requestedBytes) => Abandoned += requestedBytes;

    /// <summary>An attempt whose staged bytes were thrown away (changed source, insufficient prefix...).</summary>
    public void Discard(long bytes) => Discarded += bytes;

    public void Attempt(bool retry)
    {
        Attempts++;
        if (retry) Retries++;
    }
}
