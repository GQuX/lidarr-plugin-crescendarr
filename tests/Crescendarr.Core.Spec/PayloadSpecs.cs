using System.Security.Cryptography;
using Crescendarr.Core.Domain;

// M32: the metadata-independent audio payload identity of an MP3 or FLAC file (AudioPayload). Exact byte equality over a strictly
// parsed region; metadata changes keep it, every change to the audio, any truncation or misalignment loses or changes it. Synthetic
// bytes only; stock's real tag writer (TagLib through AudioTagService) is characterized in the native fixture.
internal static class PayloadSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("AP01 MP3: a rewritten ID3v2 tag (any size), an added ID3v1 or APEv2 tag keep the payload; the whole file differs", Mp3MetadataOnly),
        ("AP02 MP3: one changed audio byte, a missing frame or a shifted chain changes or loses the payload", Mp3AudioChanges),
        ("AP03 MP3: truncation anywhere, a tag size that swallows audio, non-audio and empty files have NO payload identity", Mp3Refusals),
        ("AP04 FLAC: rewritten VORBIS_COMMENT, an added PICTURE and resized PADDING keep the payload; the whole file differs", FlacMetadataOnly),
        ("AP05 FLAC: changed frames, a changed STREAMINFO or a truncated stream change the payload", FlacAudioChanges),
        ("AP06 FLAC: malformed structure (ID3v2 prefix, STREAMINFO missing or twice, invalid or truncated block, no frame sync) has NO identity", FlacRefusals),
        ("AP07 only .mp3 and .flac have a payload identity; containers are never confused", Containers),
    };

    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static AudioPayloadResult Measure(byte[] file, AudioContainer container)
    {
        using var stream = new MemoryStream(file, writable: false);
        return AudioPayload.Measure(stream, container);
    }

    private static AudioPayloadId Id(byte[] file, AudioContainer container, string what)
    {
        var r = Measure(file, container);
        Expect(r.Payload is not null && r.Problem is null, $"{what}: expected a payload identity, got {r.Problem}");
        return r.Payload!;
    }

    private static void NoId(byte[] file, AudioContainer container, string what)
    {
        var r = Measure(file, container);
        Expect(r.Payload is null && !string.IsNullOrEmpty(r.Problem), $"{what}: must have NO payload identity");
    }

    private static string Sha(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    // ---------- MP3 ----------

    private static byte[] Frames(int count, int seed = 1)
    {
        const int length = 626; // MPEG-1 Layer III, 192 kbps, 44.1 kHz, no padding
        var bytes = new byte[length * count];
        new Random(seed).NextBytes(bytes);
        for (var f = 0; f < count; f++) { bytes[f * length] = 0xFF; bytes[f * length + 1] = 0xFB; bytes[f * length + 2] = 11 << 4; bytes[f * length + 3] = 0xC4; }
        return bytes;
    }

    private static byte[] Id3v2(int body, byte major = 4)
    {
        var tag = new byte[10 + body];
        tag[0] = (byte)'I'; tag[1] = (byte)'D'; tag[2] = (byte)'3'; tag[3] = major;
        tag[6] = (byte)((body >> 21) & 0x7F); tag[7] = (byte)((body >> 14) & 0x7F); tag[8] = (byte)((body >> 7) & 0x7F); tag[9] = (byte)(body & 0x7F);
        for (var i = 10; i < tag.Length; i++) tag[i] = (byte)('a' + (i % 26));
        return tag;
    }

    private static byte[] Id3v1(string title)
    {
        var v1 = new byte[128];
        v1[0] = (byte)'T'; v1[1] = (byte)'A'; v1[2] = (byte)'G';
        System.Text.Encoding.ASCII.GetBytes(title).CopyTo(v1, 3);
        return v1;
    }

    private static byte[] Ape(int items)
    {
        var body = new byte[items * 16];
        var footer = new byte[32];
        "APETAGEX"u8.CopyTo(footer);
        BitConverter.GetBytes(2000).CopyTo(footer, 8);
        BitConverter.GetBytes(body.Length + 32).CopyTo(footer, 12);
        return Join(body, footer);
    }

    private static void Mp3MetadataOnly()
    {
        var audio = Frames(400);
        var source = Join(Id3v2(2164, 3), audio, Id3v1("source"));
        var reference = Id(source, AudioContainer.Mp3, "the incoming MP3");
        Expect(reference.Sha256 == Sha(audio) && reference.Length == audio.Length, "the payload is exactly the frame bytes");
        var variants = new (string Name, byte[] File)[]
        {
            ("larger ID3v2.4 tag with an embedded picture", Join(Id3v2(90000), audio, Id3v1("tagged by Lidarr"))),
            ("ID3v1 removed", Join(Id3v2(500), audio)),
            ("no ID3v2 at all", Join(audio, Id3v1("x"))),
            ("APEv2 before ID3v1", Join(Id3v2(64), audio, Ape(3), Id3v1("y"))),
            ("APEv2 only", Join(Id3v2(64), audio, Ape(1))),
        };
        foreach (var (name, file) in variants)
        {
            Expect(Sha(file) != Sha(source), $"{name}: the whole file differs");
            Expect(Id(file, AudioContainer.Mp3, name) == reference, $"{name}: the payload identity is unchanged");
        }
    }

    private static void Mp3AudioChanges()
    {
        var audio = Frames(400);
        var reference = Id(Join(Id3v2(100), audio, Id3v1("a")), AudioContainer.Mp3, "reference");
        var flipped = (byte[])audio.Clone();
        flipped[200 * 626 + 100] ^= 0x01;
        Expect(Id(Join(Id3v2(100), flipped, Id3v1("a")), AudioContainer.Mp3, "one byte") != reference, "one changed audio byte changes the payload");
        Expect(Id(Join(Id3v2(100), audio[..(399 * 626)], Id3v1("a")), AudioContainer.Mp3, "frame dropped") != reference, "a missing last frame changes the payload");
        Expect(Id(Join(Id3v2(100), Frames(400, seed: 2), Id3v1("a")), AudioContainer.Mp3, "other audio") != reference, "different audio has a different payload");
        Expect(Id(Join(Id3v2(100), audio, Frames(1), Id3v1("a")), AudioContainer.Mp3, "extra frame") != reference, "an extra frame changes the payload");
    }

    private static void Mp3Refusals()
    {
        var audio = Frames(400);
        var file = Join(Id3v2(100), audio, Id3v1("a"));
        foreach (var cut in new[] { 1, 127, 129, 500, 626 * 200 + 7, file.Length - 10 - 100 - 1 })
            NoId(file[..(file.Length - cut)], AudioContainer.Mp3, $"truncated by {cut} bytes (partial transfer)");
        // Cutting EXACTLY the trailing 128-byte ID3v1 tag leaves every audio frame intact: metadata only, the same payload.
        Expect(Id(file[..(file.Length - 128)], AudioContainer.Mp3, "ID3v1 cut") == Id(file, AudioContainer.Mp3, "whole"), "a missing ID3v1 tag is metadata only");
        NoId(file[..50], AudioContainer.Mp3, "truncated inside the ID3v2 tag");
        var swallowing = Join(Id3v2(100), audio, Id3v1("a"));
        swallowing[9] = (byte)((100 + 300) & 0x7F); swallowing[8] = (byte)((100 + 300) >> 7);   // the tag claims 300 audio bytes
        NoId(swallowing, AudioContainer.Mp3, "an ID3v2 size that swallows audio (misaligned: no frame sync after the tag)");
        var hole = (byte[])file.Clone();
        Array.Clear(hole, 110 + 626 * 150, 626 * 2);
        NoId(hole, AudioContainer.Mp3, "a zeroed hole inside the audio");
        NoId(Array.Empty<byte>(), AudioContainer.Mp3, "empty");
        NoId(Join(Id3v2(100), Id3v1("a")), AudioContainer.Mp3, "tags only");
        NoId(System.Text.Encoding.ASCII.GetBytes(new string('x', 5000)), AudioContainer.Mp3, "not audio");
    }

    // ---------- FLAC ----------

    private static byte[] Block(int type, byte[] body, bool last) =>
        Join(new[] { (byte)((last ? 0x80 : 0) | type), (byte)(body.Length >> 16), (byte)(body.Length >> 8), (byte)body.Length }, body);

    private static byte[] StreamInfo(byte variant = 0)
    {
        var info = new byte[34];
        for (var i = 0; i < info.Length; i++) info[i] = (byte)(i * 7 + variant);
        return info;
    }

    private static byte[] FlacFrames(int length, int seed = 3)
    {
        var bytes = new byte[length];
        new Random(seed).NextBytes(bytes);
        bytes[0] = 0xFF; bytes[1] = 0xF8;
        return bytes;
    }

    private static byte[] Flac(byte[] frames, params (int Type, byte[] Body)[] metadata)
    {
        var parts = new List<byte[]> { "fLaC"u8.ToArray(), Block(0, StreamInfo(), metadata.Length == 0) };
        for (var i = 0; i < metadata.Length; i++) parts.Add(Block(metadata[i].Type, metadata[i].Body, i == metadata.Length - 1));
        parts.Add(frames);
        return Join(parts.ToArray());
    }

    private static byte[] Text(string s) => System.Text.Encoding.UTF8.GetBytes(s);

    private static void FlacMetadataOnly()
    {
        var frames = FlacFrames(200_000);
        var source = Flac(frames, (4, Text("reference libFLAC; TITLE=Source")), (1, new byte[4096]));
        var reference = Id(source, AudioContainer.Flac, "the incoming FLAC");
        Expect(reference.Sha256 == Sha(Join(StreamInfo(), frames)) && reference.Length == 34 + frames.Length, "the payload is STREAMINFO followed by every frame byte");
        var variants = new (string Name, byte[] File)[]
        {
            ("comment rewritten by Lidarr", Flac(frames, (4, Text("reference TagLib; TITLE=Rewritten; ARTIST=Someone; MUSICBRAINZ_TRACKID=x")), (1, new byte[4096]))),
            ("picture embedded, padding consumed", Flac(frames, (4, Text("v")), (6, new byte[88_000]), (1, new byte[16]))),
            ("seek table and application blocks", Flac(frames, (3, new byte[18 * 4]), (2, Text("abcdAPP")), (4, Text("v")))),
            ("no other blocks", Flac(frames)),
        };
        foreach (var (name, file) in variants)
        {
            Expect(Sha(file) != Sha(source), $"{name}: the whole file differs");
            Expect(Id(file, AudioContainer.Flac, name) == reference, $"{name}: the payload identity is unchanged");
        }
    }

    private static void FlacAudioChanges()
    {
        var frames = FlacFrames(200_000);
        var reference = Id(Flac(frames, (4, Text("v"))), AudioContainer.Flac, "reference");
        var flipped = (byte[])frames.Clone();
        flipped[150_000] ^= 0x80;
        Expect(Id(Flac(flipped, (4, Text("v"))), AudioContainer.Flac, "one byte") != reference, "one changed frame byte changes the payload");
        Expect(Id(Flac(frames[..150_000], (4, Text("v"))), AudioContainer.Flac, "truncated") != reference, "a truncated stream changes the payload (shorter)");
        var otherInfo = Join("fLaC"u8.ToArray(), Block(0, StreamInfo(1), false), Block(4, Text("v"), true), frames);
        Expect(Id(otherInfo, AudioContainer.Flac, "streaminfo") != reference, "a changed STREAMINFO (sample count, MD5) changes the payload");
    }

    private static void FlacRefusals()
    {
        var frames = FlacFrames(50_000);
        var good = Flac(frames, (4, Text("v")));
        NoId(Join(Id3v2(64), good), AudioContainer.Flac, "an ID3v2 tag before fLaC");
        NoId(Join("fLaC"u8.ToArray(), Block(4, Text("v"), false), Block(0, StreamInfo(), true), frames), AudioContainer.Flac, "STREAMINFO not first");
        NoId(Join("fLaC"u8.ToArray(), Block(0, StreamInfo(), false), Block(0, StreamInfo(), true), frames), AudioContainer.Flac, "two STREAMINFO blocks");
        NoId(Join("fLaC"u8.ToArray(), Block(0, new byte[33], true), frames), AudioContainer.Flac, "a short STREAMINFO");
        NoId(Join("fLaC"u8.ToArray(), Block(0, StreamInfo(), false), Block(127, Text("v"), true), frames), AudioContainer.Flac, "invalid block type 127");
        NoId(good[..30], AudioContainer.Flac, "truncated inside STREAMINFO");
        NoId(Join("fLaC"u8.ToArray(), Block(0, StreamInfo(), false), Block(4, Text("a long comment"), true))[..50], AudioContainer.Flac, "truncated inside a block");
        NoId(Join("fLaC"u8.ToArray(), Block(0, StreamInfo(), false), Block(4, Text("v"), true)), AudioContainer.Flac, "no frames at all");
        var noSync = (byte[])good.Clone();
        noSync[good.Length - frames.Length] = 0x00;
        NoId(noSync, AudioContainer.Flac, "no frame sync after the last block (misaligned metadata length)");
        var notLast = Join("fLaC"u8.ToArray(), Block(0, StreamInfo(), false), Block(4, Text("v"), false), frames);
        NoId(notLast, AudioContainer.Flac, "a last-block flag that is never set (frames parsed as blocks)");
    }

    private static void Containers()
    {
        Expect(AudioPayload.ContainerFor("/x/02 - Track.mp3") == AudioContainer.Mp3 && AudioPayload.ContainerFor("/x/a.MP3") == AudioContainer.Mp3, "mp3");
        Expect(AudioPayload.ContainerFor("/x/a.flac") == AudioContainer.Flac, "flac");
        foreach (var other in new[] { "a.m4a", "a.ogg", "a.opus", "a.wav", "a.wma", "a.ape", "a.mp2", "a" })
            Expect(AudioPayload.ContainerFor(other) is null, other + " has no payload identity (whole-file comparison only)");
        NoId(Join(Id3v2(64), Frames(50)), AudioContainer.Flac, "MP3 bytes measured as FLAC");
        NoId(Flac(FlacFrames(10_000)), AudioContainer.Mp3, "FLAC bytes measured as MP3");
    }
}
