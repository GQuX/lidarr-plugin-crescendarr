#nullable enable
namespace Crescendarr.Core.Recordings;

/// <summary>
/// M31b: report wording that depends on what was actually done. With inspection off nothing was opened; with embedded-tag
/// inspection the tags of duplicate candidates were read, which checks METADATA consistency, never the audio waveform.
/// </summary>
public static class InventoryWording
{
    public const string TagsAreMetadata = "Embedded-tag agreement verifies metadata consistency, not the audio itself: the waveform was not compared.";

    public static string Notice(bool tagsInspected) => tagsInspected
        ? "AUDIT ONLY. Findings come from Lidarr's database (MusicBrainz recording IDs), corroborated or challenged by the EMBEDDED TAGS of duplicate " +
          "candidates (read only, cached). " + TagsAreMetadata + " Every action is NotEligible. Nothing was unmonitored, deleted, moved, linked, retagged or imported."
        : "AUDIT ONLY, CATALOG-LEVEL. Findings come from Lidarr's database (MusicBrainz recording IDs). Audio inspection is off: no audio file was opened " +
          "and audio identity is NotRead. Every action is NotEligible. Nothing was unmonitored, deleted, moved, linked, retagged or imported.";

    public static string AudioAxis(bool tagsInspected) => tagsInspected
        ? "embedded tags of duplicate candidates (metadata consistency only; audio waveform not compared)"
        : "NotRead (audio inspection off; no audio file opened)";

    public static string MarkdownBanner(bool tagsInspected) => tagsInspected
        ? "> **Catalog findings checked against embedded tags, not against the audio.** Matches come from MusicBrainz recording IDs in Lidarr's database. " +
          "For duplicate candidates the files' embedded tags were also read: agreement means the **metadata** is consistent, not that the audio is identical. " +
          "Nothing here is safe to act on automatically. Nothing was changed.\n\n"
        : "> **Catalog-level findings, not verified audio.** Matches come from MusicBrainz recording IDs in Lidarr's database. " +
          "Audio inspection is off, so no audio file was opened, and nothing here is safe to act on automatically. Nothing was changed.\n\n";
}
