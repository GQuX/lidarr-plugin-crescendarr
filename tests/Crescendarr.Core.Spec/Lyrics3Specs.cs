using Crescendarr.Core.Domain;

// M30: a strictly validated Lyrics3 v2.00 block before ID3v1 is metadata. The positive case is the EXACT 180-byte trailer
// the operator found in the real "Rocks Off" file (52-byte Lyrics3 v2 block + 128-byte ID3v1). The audio frames here are
// synthetic, and every near-miss must still be refused. Recognising the tag says nothing about the audio itself.
internal static class Lyrics3Specs
{
    public static (string Name, Action Test)[] All => new (string, Action)[]
    {
        ("L01 Rocks Off exact trailer (Lyrics3 v2 IND+CRC, size 000037, then ID3v1) after a complete chain is accepted", RocksOff),
        ("L02 a Lyrics3 v2 block does not hide a mid-stream hole, a shifted chunk or a truncated last frame", AudioStillChecked),
        ("L03 near-misses stay refused: wrong size, missing ID3v1, bytes between block and ID3v1, broken fields, Lyrics3 v1", NearMisses),
        ("L04 APE before Lyrics3 before ID3v1 is recognised in that order only", Ordering),
    };

    private static readonly byte[] RealTrailer = "LYRICSBEGININD0000200CRC0000873C14A3C000037LYRICS200"u8.ToArray();
    private static readonly byte[] Id3v2 = new byte[] { (byte)'I', (byte)'D', (byte)'3', 3, 0, 0, 0, 0, 1, 0 }.Concat(new byte[128]).ToArray();

    private static byte[] V1()
    {
        var v1 = new byte[128];
        v1[0] = (byte)'T'; v1[1] = (byte)'A'; v1[2] = (byte)'G';
        return v1;
    }

    private static byte[] Frames(int count)
    {
        const int length = 626; // MPEG-1 Layer III, 192 kbps, 44.1 kHz, no padding
        var bytes = new byte[length * count];
        for (var f = 0; f < count; f++) { bytes[f * length] = 0xFF; bytes[f * length + 1] = 0xFB; bytes[f * length + 2] = 11 << 4; bytes[f * length + 3] = 0xC4; }
        return bytes;
    }

    private static byte[] Join(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] Lyrics3(string fields)
    {
        var body = "LYRICSBEGIN" + fields;
        return System.Text.Encoding.ASCII.GetBytes(body + body.Length.ToString("D6") + "LYRICS200");
    }

    private static void Expect(bool condition, string why) { if (!condition) throw new Exception(why); }

    private static void Accepted(byte[] file, string why) => Expect(AudioIntegrity.Mp3Problem(file) is null, $"{why}: {AudioIntegrity.Mp3Problem(file)}");

    private static void Refused(byte[] file, string why) => Expect(AudioIntegrity.Mp3Problem(file) is not null, why + " must stay refused");

    private static void RocksOff()
    {
        Expect(RealTrailer.Length == 52 && RealTrailer.AsSpan().SequenceEqual(Lyrics3("IND0000200CRC0000873C14A3C")), "the builder reproduces the real block byte for byte");
        var file = Join(Id3v2, Frames(300), RealTrailer, V1());
        Expect(file.Length - (Id3v2.Length + Frames(300).Length) == 180, "exactly 180 trailing bytes, as in the real file");
        Accepted(file, "the verified real trailer is metadata");
        Accepted(Join(Frames(300), RealTrailer, V1()), "also without an ID3v2 tag");
        Expect(AudioIntegrity.Diagnose(file) is null, "an accepted file has no diagnosis");
    }

    private static void AudioStillChecked()
    {
        var audio = Frames(300);
        var holed = Join(Id3v2, audio, RealTrailer, V1());
        Array.Clear(holed, Id3v2.Length + 626 * 100, 900);
        Refused(holed, "a zero-filled hole before a valid Lyrics3 block");
        Refused(Join(Id3v2, audio[..(626 * 120)], audio[(626 * 120 + 300)..], RealTrailer, V1()), "a removed chunk before a valid Lyrics3 block");
        Refused(Join(Id3v2, audio[..^200], RealTrailer, V1()), "a truncated last frame before a valid Lyrics3 block");
        Refused(Join(Id3v2, RealTrailer, V1()), "a Lyrics3 block with no audio at all");
    }

    private static void NearMisses()
    {
        var audio = Frames(300);
        byte[] With(string block) => Join(Id3v2, audio, System.Text.Encoding.ASCII.GetBytes(block), V1());
        byte[] WithBlock(byte[] block) => Join(Id3v2, audio, block, V1());
        var real = System.Text.Encoding.ASCII.GetString(RealTrailer);
        Refused(With(real.Replace("000037LYRICS200", "000036LYRICS200", StringComparison.Ordinal)), "declared size one short");
        Refused(With(real.Replace("000037LYRICS200", "000038LYRICS200", StringComparison.Ordinal)), "declared size one long");
        Refused(With(real.Replace("000037", "0000x7", StringComparison.Ordinal)), "non-digit size");
        Refused(Join(Id3v2, audio, RealTrailer), "no ID3v1 tag after the block");
        Refused(Join(Id3v2, audio, RealTrailer, new byte[] { 0 }, V1()), "a stray byte between the block and ID3v1");
        Refused(Join(Id3v2, audio, new byte[] { 0x13 }, RealTrailer, V1()), "a stray byte between the audio and the block");
        Refused(WithBlock(Lyrics3("IND0000300")), "a field whose length overruns the block");
        Refused(WithBlock(Lyrics3("ind0000200")), "a lower-case field ID");
        Refused(WithBlock(Lyrics3("IND00x0200")), "a non-digit field length");
        Refused(With("LYRICSBEGIN" + "000011LYRICS200"), "a block without fields");
        Refused(With(real.Replace("LYRICSBEGIN", "LYRICSBEGIM", StringComparison.Ordinal)), "a wrong begin marker");
        Refused(With(real.Replace("LYRICS200", "LYRICS201", StringComparison.Ordinal)), "a wrong end marker");
        Refused(With("LYRICSBEGINsome old lyricsLYRICSEND"), "a Lyrics3 v1 block (not supported)");
        Refused(Join(Id3v2, audio, new byte[500], V1()), "unrecognised trailing junk before ID3v1 (unchanged M22 rule)");
        Accepted(WithBlock(Lyrics3("LYR00011hello world" + "IND0000210")), "a lyrics field plus an indicator field");
    }

    private static void Ordering()
    {
        var audio = Frames(300);
        var ape = new byte[32];
        "APETAGEX"u8.CopyTo(ape);
        ape[8] = 0xD0; ape[9] = 0x07; // version 2000
        ape[12] = 32;                 // tag size: footer only, no items, no header
        Accepted(Join(Id3v2, audio, ape, RealTrailer, V1()), "audio, APEv2 footer, Lyrics3 v2, ID3v1");
        Refused(Join(Id3v2, audio, RealTrailer, ape, V1()), "Lyrics3 before APE is not a recognised layout");
    }
}
