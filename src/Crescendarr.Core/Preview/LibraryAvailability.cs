namespace Crescendarr.Core.Preview;

/// <summary>
/// M29, DIAGNOSTIC WORDING ONLY. Explains why an artist folder is unusable so an operator can tell a folder Lidarr has
/// simply not created yet from a disconnected share. It never changes the outcome: an artist folder that is not a
/// readable directory always stops the preview (absent media is never read as "new").
/// </summary>
public static class LibraryAvailability
{
    /// <param name="artistFolderState">Probe result of the artist folder: Absent, File, Error (anything but a directory).</param>
    /// <param name="rootIsDirectory">Whether the configured root folder that contains it probes as a directory.</param>
    /// <param name="artistTrackFiles">How many track files Lidarr records for the WHOLE artist (all albums).</param>
    public static string ExplainArtistFolder(string artistFolderState, bool rootIsDirectory, int artistTrackFiles)
    {
        if (!rootIsDirectory)
            return $"the artist folder is not reachable ({artistFolderState}) and neither is its root folder: the share or disk is probably disconnected, unmounted or not permitted";
        if (artistFolderState == "Absent" && artistTrackFiles == 0)
            return "the artist folder does not exist yet. Its root folder is reachable and Lidarr records no files for this artist, which is consistent with a folder that was never created. Nothing is previewed until it exists";
        if (artistFolderState == "Absent")
            return $"the artist folder is missing although its root folder is reachable and Lidarr records {artistTrackFiles} file(s) for this artist: moved, renamed or deleted outside Lidarr, or a path mapping problem";
        return $"the artist folder is not reachable ({artistFolderState}) although its root folder is: no permission, an I/O error or something that is not a folder";
    }
}
