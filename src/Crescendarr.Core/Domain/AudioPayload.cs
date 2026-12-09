#nullable enable
using System;
using System.IO;
using System.Security.Cryptography;

namespace Crescendarr.Core.Domain;

/// <summary>The only containers whose audio payload Crescendarr can identify independently of their metadata.</summary>
public enum AudioContainer
{
    Mp3 = 1,
    Flac = 2,
}

/// <summary>
/// Exact identity of a file's AUDIO PAYLOAD: lowercase hex SHA-256 and byte length of the payload as defined per container
/// by <see cref="AudioPayload"/>. Two files with equal identities carry byte-for-byte the same audio; their metadata may differ.
/// </summary>
public sealed record AudioPayloadId(AudioContainer Container, string Sha256, long Length);

/// <summary>Either a payload identity or the reason none can be given (unsupported or malformed: never "equal").</summary>
public sealed record AudioPayloadResult(AudioPayloadId? Payload, string? Problem);

/// <summary>
/// Metadata-independent audio identity, pure (a supplied seekable stream in, an identity out). Stock Lidarr rewrites the tags of
/// a newly imported file when "Write Audio Tags" is enabled (AudioTagService.WriteTags inside UpgradeTrackFile, after the move),
/// so the imported file's whole-file hash legitimately differs from the verified incoming copy. This type answers exactly one
/// question: are the AUDIO bytes identical? It is exact byte equality over a strictly parsed region, never a fingerprint or a
/// similarity measure, and every container is characterized separately:
/// <list type="bullet">
/// <item><b>MP3</b>: the bytes <see cref="AudioIntegrity.Mp3AudioBounds"/> places between the leading ID3v2 tag and the trailing
/// APEv2 / Lyrics3 v2 / ID3v1 tags, and only when <see cref="AudioIntegrity.Mp3Problem"/> accepts the file as an unbroken chain of
/// valid MPEG frames in that range (the M22 check every incoming MP3 already passes). A truncated, shifted or damaged chain has
/// no payload identity at all.</item>
/// <item><b>FLAC</b>: "fLaC" at offset 0, a strictly walked chain of metadata blocks whose first and only STREAMINFO block is 34
/// bytes, and frames that start with the FLAC frame sync immediately after the last block. The payload is STREAMINFO's 34 bytes
/// (sample rate, channels, bit depth, total samples and the MD5 of the decoded audio) followed by every byte from the first frame
/// to the end of the file. Every other block (VORBIS_COMMENT, PICTURE, PADDING, SEEKTABLE, APPLICATION, CUESHEET) is metadata.
/// A leading ID3v2 tag or anything unparseable is a problem, not a payload.</item>
/// </list>
/// Any other container has no payload identity: its files are compared by whole-file hash only, as before.
/// </summary>
public static class AudioPayload
{
    /// <summary>MP3 payloads are validated as a whole frame chain in memory; larger files are refused (no identity).</summary>
    public const long MaxMp3Bytes = 512L * 1024 * 1024;

    /// <summary>A FLAC file with more metadata blocks than this is refused (no identity).</summary>
    public const int MaxFlacBlocks = 4096;

    private const int StreamInfoLength = 34;

    /// <summary>The container a path's extension names, or null when its payload cannot be identified.</summary>
    public static AudioContainer? ContainerFor(string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".mp3" => AudioContainer.Mp3,
        ".flac" => AudioContainer.Flac,
        _ => null,
    };

    public static AudioPayloadResult Measure(Stream stream, AudioContainer container)
    {
        ArgumentNullException.ThrowIfNull(stream);
        if (!stream.CanSeek || !stream.CanRead) return Fail("the stream is not seekable and readable");
        stream.Position = 0;
        return container switch
        {
            AudioContainer.Mp3 => Mp3(stream),
            AudioContainer.Flac => Flac(stream),
            _ => Fail("unsupported container"),
        };
    }

    private static AudioPayloadResult Fail(string why) => new(null, why);

    private static AudioPayloadResult Mp3(Stream stream)
    {
        if (stream.Length > MaxMp3Bytes) return Fail("MP3 larger than the payload limit");
        var data = new byte[stream.Length];
        stream.ReadExactly(data);
        if (AudioIntegrity.Mp3Problem(data) is { } problem) return Fail("MP3 is not an unbroken MPEG frame chain: " + problem);
        var (start, end) = AudioIntegrity.Mp3AudioBounds(data);
        var payload = data.AsSpan(start, end - start);
        return new(new AudioPayloadId(AudioContainer.Mp3, Convert.ToHexString(SHA256.HashData(payload)).ToLowerInvariant(), payload.Length), null);
    }

    private static AudioPayloadResult Flac(Stream stream)
    {
        var length = stream.Length;
        Span<byte> head = stackalloc byte[4];
        if (length < 4 + 4 + StreamInfoLength || !TryRead(stream, head) || !head.SequenceEqual("fLaC"u8))
            return Fail("FLAC does not start with the fLaC marker (a leading ID3v2 tag is not supported)");

        var position = 4L;
        var streamInfo = new byte[StreamInfoLength];
        var blocks = 0;
        var last = false;
        while (!last)
        {
            if (++blocks > MaxFlacBlocks) return Fail("too many FLAC metadata blocks");
            stream.Position = position;
            if (length - position < 4 || !TryRead(stream, head)) return Fail($"truncated FLAC metadata block header at byte {position}");
            last = (head[0] & 0x80) != 0;
            var type = head[0] & 0x7F;
            var size = (head[1] << 16) | (head[2] << 8) | head[3];
            if (type == 127) return Fail($"invalid FLAC metadata block type at byte {position}");
            if (blocks == 1 && (type != 0 || size != StreamInfoLength)) return Fail("the first FLAC metadata block is not a 34-byte STREAMINFO");
            if (blocks > 1 && type == 0) return Fail("more than one FLAC STREAMINFO block");
            if (length - position - 4 < size) return Fail($"truncated FLAC metadata block at byte {position}");
            if (type == 0 && !TryRead(stream, streamInfo)) return Fail("truncated FLAC STREAMINFO");
            position += 4 + size;
        }

        if (length - position < 2) return Fail("no FLAC audio frames after the metadata blocks");
        stream.Position = position;
        Span<byte> sync = stackalloc byte[2];
        if (!TryRead(stream, sync) || sync[0] != 0xFF || (sync[1] & 0xFE) != 0xF8)
            return Fail($"no FLAC frame sync immediately after the metadata blocks (byte {position})");

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(streamInfo);
        stream.Position = position;
        var buffer = new byte[64 * 1024];
        long frames = 0;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            frames += read;
        }

        if (frames != length - position) return Fail("the FLAC stream ended before its reported length");
        return new(new AudioPayloadId(AudioContainer.Flac, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), StreamInfoLength + frames), null);
    }

    private static bool TryRead(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0) return false;
            total += read;
        }

        return true;
    }
}
