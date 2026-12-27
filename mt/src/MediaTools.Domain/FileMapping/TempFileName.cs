namespace MediaTools.Domain.FileMapping;

/// <summary>
/// The naming rule for files that are still being written. Pure: it only works on paths.
///
/// Writing the name and recognizing it live together here, so the step that makes a temp
/// file and the steps that must skip it can't drift apart.
/// </summary>
public static class TempFileName
{
    // Not just "_": a downloaded clip can have a name that starts with an underscore, and
    // the later steps would then skip a real video.
    private const string Prefix = "_tmp_";

    /// <summary>
    /// The path to write to until <paramref name="outputPath"/> is finished. It's in the same
    /// folder, which is what makes the rename at the end atomic, and keeps its extension,
    /// which ffmpeg and HandBrake use to pick the format.
    ///
    /// Example: /staging/movies/Alien.norm.mp4 → /staging/movies/_tmp_Alien.norm.mp4
    /// </summary>
    public static string For(string outputPath) =>
        Path.Combine(Path.GetDirectoryName(outputPath) ?? "", Prefix + Path.GetFileName(outputPath));

    public static bool IsTemp(string path) =>
        Path.GetFileName(path).StartsWith(Prefix, StringComparison.Ordinal);
}
