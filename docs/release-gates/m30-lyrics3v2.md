# M30: accept a strictly validated Lyrics3 v2 trailer (stacked on M29, draft)

## Evidence

The operator inspected the real Rocks Off MP3 that M22's integrity check refused with `lost MPEG frame sync at byte 6489442 after 10351 frames`:
- the file is 6,489,622 bytes, so exactly 180 bytes follow the break;
- those bytes are a 52-byte Lyrics3 v2 block, then a 128-byte ID3v1 tag;
- the block is `LYRICSBEGININD0000200CRC0000873C14A3C000037LYRICS200`, with declared size 37, which is consistent.

This shows the refusal was caused by an unsupported trailing tag. It does **not** show that every audio frame of that file is intact.

The other two production MP3 refusals (WE PRAY and Call Me a Spaceman) have **not** been inspected. Nothing is claimed about them.

## Change

`AudioIntegrity.Mp3Problem` now skips a Lyrics3 v2 block only when **every** one of the following holds:
- an ID3v1 tag is present, and the block ends exactly where it begins;
- the block ends with `LYRICS200`;
- the six preceding bytes are ASCII digits giving N, the length of `LYRICSBEGIN` plus the fields;
- `LYRICSBEGIN` sits exactly N bytes earlier, at or after the end of the ID3v2 tag;
- the fields fill exactly N − 11 bytes, each a 3-letter upper-case ID, a 5-digit ASCII length and the data, with at least one field.

Anything else is still treated as audio and refused, including:
- Lyrics3 v1;
- a block with no ID3v1 after it;
- a stray byte on either side of the block;
- any size or field inconsistency.

The audio frame chain before the block is still checked in full. A hole, a shifted chunk or a truncated last frame is refused even when a valid block follows. APEv2 is recognised only before the Lyrics3 block.

The id3.org specification page returned HTTP 500 during this work. The rules above are deliberately narrower than the published layout and match the verified real bytes.

## Tests

`tests/Crescendarr.Core.Spec/Lyrics3Specs.cs`:
- **L01** accepts the exact real trailer, byte for byte, after synthetic frames.
- **L02** shows the trailer does not hide audio damage.
- **L03** covers 15 near-misses, all refused, plus one valid two-field block that is accepted.
- **L04** covers ordering with APEv2.

The M22 vectors and M29 P06 (a malformed Lyrics3-looking tail) are still refused.
