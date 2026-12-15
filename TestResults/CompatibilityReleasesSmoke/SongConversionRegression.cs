using RB4ShadPS4Installer.Services;

internal static class SongConversionRegression
{
    public static void Run(string root)
    {
        var folder = Path.Combine(root, "song import & accents", "Ramón"); Directory.CreateDirectory(folder);
        var chart = Path.Combine(folder, "notes.chart"); File.WriteAllText(chart, "[Song]");
        Check(SongConversionService.NormalizeSource(chart) == folder, "chart selection must retain its audio folder");
        var con = Path.Combine(root, "song_rb3con"); File.WriteAllBytes(con, "CON fixture"u8.ToArray());
        Check(SongConversionService.IsCon(con), "CON detection uses the package header");
        var tool = Path.Combine(root, "tool with spaces", "ForgeTool.exe");
        var destination = Path.Combine(root, "output & spaces");
        var info = SongConversionService.BuildStartInfo(tool, folder, destination, "CUSA02901");
        Check(!info.UseShellExecute && info.CreateNoWindow && info.ArgumentList.SequenceEqual(new[] { "ch2folder", "--scee", folder, destination }), "EU conversion preserves argument boundaries and runs without a console");
        Check(SongConversionService.BuildStartInfo(tool, con, destination, "CUSA02084").ArgumentList[0] == "con2folder", "RB3 CON uses its conversion command");
        var sng = Path.Combine(root, "song.sng"); File.WriteAllBytes(sng, "SNGPKG"u8.ToArray());
        Check(SongConversionService.NormalizeSource(sng) == sng && SongConversionService.BuildStartInfo(tool, sng, destination, "CUSA02084").ArgumentList[0] == "ch2folder", "SNG containers use the Clone Hero conversion path");
        var unsupported = Path.Combine(root, "unrelated.txt"); File.WriteAllText(unsupported, "not a song");
        try { SongConversionService.NormalizeSource(unsupported); throw new Exception("unsupported input accepted"); } catch (InvalidDataException) { }
        try { SongConversionService.NormalizeSource(root); throw new Exception("collection folder accepted as one song"); } catch (InvalidDataException) { }
        Console.WriteLine("Song converter checks passed (chart companions, CON signatures, region and argument isolation).");
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
