using System.Buffers.Binary;
using System.Text;
using Crescendarr.Core.Recordings;

// M31b-2b.2: pure staging logic on synthetic byte layouts (no audio decoding here; the real pinned fpcalc decodes staged
// prefixes in the Disk/runner specs and the calibration workflow).
internal static class StagingSpecs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("S01 containers are identified by content, never by extension; anything unrecognised is refused", Identify),
        ("S02 FLAC: metadata blocks (incl. a 6 MiB picture) are walked to the first audio frame; truncated or absurd metadata refused", FlacStart),
        ("S03 MP3: an ID3v2 tag (with footer) is skipped; malformed sizes refused; MPEG sync needs a valid layer III header", Id3),
        ("S04 prefix sizing: proportional with slack, VBR-agnostic, one doubling retry, whole file for MP4, 256 MiB cap", Prefix),
        ("S05 MP4: self-contained data references accepted; external references and malformed boxes refused", Mp4References),
        ("S06 budget: admission before reading, abandoned chunks counted in full, discarded attempts kept, configurable maximum", Budget),
        ("S07 forced decoder format follows the identified container", ForcedFormats),
    };

    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }

    private static byte[] Flac(params (int Type, int Length, bool Last)[] blocks)
    {
        var bytes = new List<byte>(Encoding.ASCII.GetBytes("fLaC"));
        foreach (var (type, length, last) in blocks)
        {
            bytes.Add((byte)((last ? 0x80 : 0) | type));
            bytes.Add((byte)(length >> 16));
            bytes.Add((byte)(length >> 8));
            bytes.Add((byte)length);
            bytes.AddRange(new byte[length]);
        }

        bytes.AddRange(new byte[] { 0xFF, 0xF8, 0x69, 0x08 });   // first frame header
        bytes.AddRange(new byte[4096]);
        return bytes.ToArray();
    }

    private static readonly byte[] Mp3Frame = { 0xFF, 0xFB, 0x90, 0x64 };   // MPEG-1 layer III 128 kbit/s 44.1 kHz

    private static byte[] Id3(int tagSize, bool footer = false)
    {
        var h = new byte[10];
        Encoding.ASCII.GetBytes("ID3").CopyTo(h, 0);
        h[3] = 4;
        h[5] = (byte)(footer ? 0x10 : 0);
        h[6] = (byte)((tagSize >> 21) & 0x7F);
        h[7] = (byte)((tagSize >> 14) & 0x7F);
        h[8] = (byte)((tagSize >> 7) & 0x7F);
        h[9] = (byte)(tagSize & 0x7F);
        return h.Concat(new byte[tagSize + (footer ? 10 : 0)]).Concat(Mp3Frame).Concat(new byte[4096]).ToArray();
    }

    private static void Identify()
    {
        var wav = Encoding.ASCII.GetBytes("RIFF\0\0\0\0WAVEfmt ").Concat(new byte[64]).ToArray();
        var ogg = Encoding.ASCII.GetBytes("OggS").Concat(new byte[64]).ToArray();
        var mp4 = new byte[] { 0, 0, 0, 0x18 }.Concat(Encoding.ASCII.GetBytes("ftypM4A ")).Concat(new byte[64]).ToArray();
        Expect(AudioContainers.Identify(wav, 1000).Container == AudioContainer.Wav, "WAV");
        Expect(AudioContainers.Identify(ogg, 1000).Container == AudioContainer.Ogg, "Ogg");
        Expect(AudioContainers.Identify(mp4, 1000).Container == AudioContainer.Mp4, "MP4");
        Expect(AudioContainers.Identify(Flac((0, 34, true)), 5000).Container == AudioContainer.Flac, "FLAC");
        Expect(AudioContainers.Identify(Mp3Frame.Concat(new byte[64]).ToArray(), 1000).Container == AudioContainer.Mp3, "bare MP3 frame");
        foreach (var (bytes, why) in new (byte[], string)[]
                 {
                     (Encoding.ASCII.GetBytes("#EXTM3U\nhttp://x/y.mp3\n"), "a playlist"), (Encoding.ASCII.GetBytes("ffconcat version 1.0\nfile x"), "a concat script"),
                     (new byte[] { 0x30, 0x26, 0xB2, 0x75, 0x8E, 0x66, 0xCF, 0x11, 0, 0, 0, 0, 0, 0 }, "ASF/WMA"), (Encoding.ASCII.GetBytes(".RMF\0\0\0\u0012\0\0\0\0\0\0"), "RealMedia"),
                     (Encoding.ASCII.GetBytes("MAC \u0096\u000f\0\0\0\0\0\0\0\0"), "Monkey's Audio"), (new byte[] { 0xFF, 0xE2, 0x00, 0x00, 0, 0, 0, 0, 0, 0, 0, 0 }, "frame sync without a valid header"),
                     (new byte[8], "too short"), (new byte[64], "zeros"),
                 })
            Expect(AudioContainers.Identify(bytes, 10_000).Container == AudioContainer.Unsupported, $"{why} is refused");
    }

    private static void FlacStart()
    {
        var picture = 6 * 1024 * 1024;
        var file = Flac((0, 34, false), (4, 200, false), (6, picture, true));
        var info = AudioContainers.Identify(file, file.Length);
        Expect(info.Container == AudioContainer.Flac && !info.NeedsMoreHeader && info.AudioStart == 4 + 38 + 204 + 4 + picture, $"audio starts after the picture ({info.AudioStart})");
        var inPicture = AudioContainers.Identify(file.AsSpan(0, 1024 * 1024), file.Length);
        Expect(!inPicture.NeedsMoreHeader && inPicture.AudioStart == info.AudioStart, "the picture's BYTES are not needed: its length field locates the audio");
        var beforeLastHeader = AudioContainers.Identify(file.AsSpan(0, 200), file.Length);
        Expect(beforeLastHeader.NeedsMoreHeader && beforeLastHeader.Container == AudioContainer.Flac, "a header cut before a block header asks for more bytes, never guesses");
        Expect(AudioContainers.Identify(Flac((0, 34, false), (127, 10, true)), 10_000).Container == AudioContainer.Unsupported, "invalid block type refused");
        var lying = Flac((0, 34, true));
        lying[5] = 0x7F;   // block length far past the end of the file
        Expect(AudioContainers.Identify(lying, lying.Length).Container == AudioContainer.Unsupported, "metadata past the end of file refused");
    }

    private static void Id3()
    {
        var file = Id3(300_000);
        var info = AudioContainers.Identify(file, file.Length);
        Expect(info.Container == AudioContainer.Mp3 && info.AudioStart == 10 + 300_000, $"ID3v2 skipped ({info.AudioStart})");
        var withFooter = Id3(5000, footer: true);
        Expect(AudioContainers.Identify(withFooter, withFooter.Length).AudioStart == 10 + 5000 + 10, "an ID3v2 footer is skipped too");
        var partial = AudioContainers.Identify(file.AsSpan(0, 4096), file.Length);
        Expect(partial.NeedsMoreHeader && partial.AudioStart >= 300_010, "a header shorter than the tag asks for more bytes");
        var bad = Id3(100);
        bad[7] = 0x80;
        Expect(AudioContainers.Identify(bad, bad.Length).Container == AudioContainer.Unsupported, "a non-syncsafe size is refused");
        Expect(AudioContainers.Identify(Id3(100), 50).Container == AudioContainer.Unsupported, "a tag larger than the file is refused");
        var id3ThenFlac = Id3(100).Take(110).Concat(Flac((0, 34, true))).ToArray();
        Expect(AudioContainers.Identify(id3ThenFlac, id3ThenFlac.Length) is { Container: AudioContainer.Flac, AudioStart: > 110 }, "FLAC after an ID3 tag is found after the tag");
    }

    private static void Prefix()
    {
        var flac = new ContainerInfo(AudioContainer.Flac, 1_000_000, false, null);
        var size = 40_000_000L;   // a 4-minute FLAC
        var first = AudioContainers.PrefixBytes(flac, size, 240_000, 120, 0)!.Value;
        var expected = 1_000_000 + (long)Math.Ceiling((size - 1_000_000) * (Math.Min(1.0, 135.0 / 240) * 1.05));
        Expect(first == expected, $"proportional prefix with slack from the audio start ({first} vs {expected})");
        var retry = AudioContainers.PrefixBytes(flac, size, 240_000, 120, 1)!.Value;
        Expect(retry == Math.Min(size, 1_000_000 + (first - 1_000_000) * 2), "the retry doubles the audio part");
        Expect(AudioContainers.PrefixBytes(flac, size, 100_000, 120, 0) == size, "a track shorter than the window is staged whole");
        Expect(AudioContainers.PrefixBytes(new ContainerInfo(AudioContainer.Mp4, 0, false, null), 9_000_000, 240_000, 120, 0) == 9_000_000, "MP4 is always the whole file");
        Expect(AudioContainers.PrefixBytes(flac, 300L * 1024 * 1024, 240_000, 0, 0) == null, "whole-file staging over 256 MiB is refused");
        Expect(AudioContainers.PrefixBytes(new ContainerInfo(AudioContainer.Mp4, 0, false, null), 300L * 1024 * 1024, 240_000, 120, 0) == null, "an MP4 over 256 MiB is refused (it needs the whole file)");
        Expect(AudioContainers.PrefixBytes(flac, size, 0, 120, 0) == null, "an unknown duration cannot size a prefix");
        Expect(AudioContainers.PrefixBytes(new ContainerInfo(AudioContainer.Unsupported, 0, false, "x"), size, 240_000, 120, 0) == null, "unsupported is never staged");
    }

    private static byte[] Box(string kind, params byte[][] content)
    {
        var body = content.SelectMany(c => c).ToArray();
        var b = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(b, (uint)b.Length);
        Encoding.ASCII.GetBytes(kind).CopyTo(b, 4);
        body.CopyTo(b, 8);
        return b;
    }

    private static byte[] Dref(params (string Kind, uint Flags)[] entries)
    {
        var header = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header.AsSpan(4), (uint)entries.Length);
        var items = entries.Select(e =>
        {
            var entry = new byte[12];
            BinaryPrimitives.WriteUInt32BigEndian(entry, 12);
            Encoding.ASCII.GetBytes(e.Kind).CopyTo(entry, 4);
            BinaryPrimitives.WriteUInt32BigEndian(entry.AsSpan(8), e.Flags);
            return entry;
        }).ToArray();
        return Box("dref", new[] { header }.Concat(items).ToArray());
    }

    private static byte[] Mp4(byte[] dref) =>
        Box("ftyp", Encoding.ASCII.GetBytes("M4A \0\0\0\0")).Concat(Box("mdat", new byte[64]))
            .Concat(Box("moov", Box("trak", Box("mdia", Box("minf", Box("dinf", dref)))))).ToArray();

    private static void Mp4References()
    {
        Expect(AudioContainers.Mp4ExternalReference(Mp4(Dref(("url ", 1)))) == null, "a self-contained 'url ' reference is accepted");
        Expect(AudioContainers.Mp4ExternalReference(Mp4(Dref(("url ", 0)))) != null, "an external 'url ' reference is refused");
        Expect(AudioContainers.Mp4ExternalReference(Mp4(Dref(("url ", 1), ("alis", 0)))) != null, "an external 'alis' among self-contained ones is refused");
        var broken = Mp4(Dref(("url ", 1)));
        BinaryPrimitives.WriteUInt32BigEndian(broken.AsSpan(broken.Length - 12), 9999);   // the entry's size field
        Expect(AudioContainers.Mp4ExternalReference(broken) != null, "a malformed entry size is refused");
        var truncated = Mp4(Dref(("url ", 1)))[..^4];
        Expect(AudioContainers.Mp4ExternalReference(truncated) != null, "a truncated box tree is refused");
    }

    private static void Budget()
    {
        var budget = new StagingBudget(10 * 1024 * 1024);
        Expect(budget.TryAdmit(StagingPolicy.ChunkBytes), "a chunk within the budget is admitted");
        for (var i = 0; i < 9; i++) budget.Completed(StagingPolicy.ChunkBytes);
        Expect(budget.TryAdmit(StagingPolicy.ChunkBytes) && !budget.TryAdmit(StagingPolicy.ChunkBytes + 1), "admission is decided before reading, never after");
        budget.Abandon(StagingPolicy.ChunkBytes);
        Expect(budget.Remaining == 0 && !budget.TryAdmit(1), "an abandoned chunk counts in full and exhausts the budget");
        budget.Discard(5 * 1024 * 1024);
        Expect(budget.Discarded == 5 * 1024 * 1024 && budget.Remaining == 0, "discarded bytes are reported and never refunded");
        budget.Attempt(false);
        budget.Attempt(true);
        Expect(budget.Attempts == 2 && budget.Retries == 1, "attempts and retries are counted");
        Expect(new StagingBudget(StagingPolicy.MaxRunReadBudget).Limit == StagingPolicy.MaxRunReadBudget, "up to the 2 GiB maximum");
        var refused = false;
        try { _ = new StagingBudget(StagingPolicy.MaxRunReadBudget + 1); }
        catch (ArgumentOutOfRangeException) { refused = true; }
        Expect(refused, "a budget above the approved maximum is refused");
    }

    private static void ForcedFormats()
    {
        Expect(new ContainerInfo(AudioContainer.Flac, 0, false, null).ForcedFormat == "flac" && new ContainerInfo(AudioContainer.Mp4, 0, false, null).ForcedFormat == "mov" &&
               new ContainerInfo(AudioContainer.Mp3, 0, false, null).ForcedFormat == "mp3" && new ContainerInfo(AudioContainer.Ogg, 0, false, null).ForcedFormat == "ogg" &&
               new ContainerInfo(AudioContainer.Wav, 0, false, null).ForcedFormat == "wav" && new ContainerInfo(AudioContainer.Unsupported, 0, false, "x").ForcedFormat == null,
            "each supported container maps to exactly one fpcalc -format; unsupported has none");
    }
}
