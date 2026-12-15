using System.Text;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

internal static class AddonImportRegression
{
    internal static async Task Run(string root)
    {
        var fixture = Path.Combine(root, "song-import");
        var source = Path.Combine(fixture, "source");
        const string id = "UP8802-CUSA02084_00-TESTSONG00000001";
        WriteSfo(source, "CUSA02084", id, "ac");
        Directory.CreateDirectory(Path.Combine(source, "songs", "trial"));
        File.WriteAllText(Path.Combine(source, "songs", "trial", "trial.songdta_ps4"), "fixture-song-data");
        var metadata = AddonMetadataService.ReadExtracted(source);
        AddonMetadataService.Validate(metadata, "CUSA02084");
        var queued = AddonContentInspector.Inspect(source, "CUSA02084", []);
        Check(queued.MetadataVerified && queued.IsSelected && queued.DisplayName == "Custom: Trial", "use verified package title and identity");

        var library = Path.Combine(fixture, "library");
        Directory.CreateDirectory(Path.Combine(library, "CUSA02084"));
        var request = new InstallRequest(InstallMode.Content, Path.Combine(fixture, "user"), library,
            null, null, "stale-deluxe-selection", null, Path.Combine(fixture, "addcont"), [source], "CUSA02084", true);
        var report = CompatibilityReportService.Analyze(request, [], deluxeInstalled: false);
        Check(report.Items.Last().Severity == CompatibilitySeverity.Attention, "vanilla add-on import remains available with a playback caveat");
        var installer = new InstallerService();
        var progress = new Progress<InstallProgress>(_ => { });
        var outcome = await installer.InstallAsync(request, progress, CancellationToken.None);
        var target = Path.Combine(request.AddonDirectory, request.TitleId, id, "songs", "trial", "trial.songdta_ps4");
        Check(outcome.InstalledContentCount == 1 && File.ReadAllText(target) == "fixture-song-data", "install native add-on content without Deluxe");
        var tracked = ContentProfileService.FindAll(request.AddonDirectory, request.TitleId).Single();
        Check(tracked.ImportHistory is { Count: 1 } && tracked.ImportHistory[0].SourcePath == source,
            "successful import records its actual source");
        var duplicate = await installer.InstallAsync(request, progress, CancellationToken.None);
        Check(duplicate.SkippedExistingContentCount == 1 && duplicate.InstalledContentCount == 0, "skip verified installed identities");
        Check(ContentProfileService.FindAll(request.AddonDirectory, request.TitleId).Single().ImportHistory?.Count == 1,
            "skipped imports must not fabricate history");
        ContentLibraryService.Organise(request.AddonDirectory, request.TitleId, [id],
            new Dictionary<string, bool?> { ["Trial songs"] = true }, ContentSourceKind.CommunityCustom);
        ContentProfileService.Save(request.AddonDirectory, request.TitleId, "Trial enabled", [tracked]);
        ContentProfileService.SetEnabled(request.AddonDirectory, request.TitleId, [tracked], false, () => false);
        var disabled = ContentProfileService.FindAll(request.AddonDirectory, request.TitleId).Single();
        Check(!disabled.IsEnabled && disabled.Collections!.Contains("Trial songs") && disabled.ImportHistory?.Count == 1,
            "disabled folders retain source-root organisation and history");
        ContentProfileService.Apply(request.AddonDirectory, request.TitleId, "Trial enabled", () => false);
        Check(ContentProfileService.FindAll(request.AddonDirectory, request.TitleId).Single().IsEnabled,
            "content profile restores organised packages");
        var state = ContentProfileService.State(request.AddonDirectory, request.TitleId, ContentProfileService.FindAll(request.AddonDirectory, request.TitleId));
        Check(state.Name == "Trial enabled" && !state.Modified, "applied profile name tracks actual package selection");
        ContentProfileService.Rename(request.AddonDirectory, request.TitleId, "Trial enabled", "Trial renamed");
        Check(ContentProfileService.State(request.AddonDirectory, request.TitleId, [tracked]).Name == "Trial renamed", "renaming preserves the active profile");
        var blocked = false;
        try { ContentProfileService.SetEnabled(request.AddonDirectory, request.TitleId, [tracked], false, () => true); }
        catch (InvalidOperationException) { blocked = true; }
        Check(blocked && File.Exists(target), "running-game guard protects copied packages");
        ContentProfileService.SetEnabled(request.AddonDirectory, request.TitleId, [tracked], false, () => false);
        Check(ContentProfileService.State(request.AddonDirectory, request.TitleId, ContentProfileService.FindAll(request.AddonDirectory, request.TitleId)).Modified, "manual changes mark active profile modified");
        ContentProfileService.Apply(request.AddonDirectory, request.TitleId, "Trial renamed", () => false);
        ContentProfileService.Delete(request.AddonDirectory, request.TitleId, "Trial renamed");
        Check(ContentProfileService.State(request.AddonDirectory, request.TitleId, [tracked]).Name is null && File.Exists(target), "deleting a profile retains enabled content");
        var damaged = Path.Combine(fixture, "damaged-profiles"); Directory.CreateDirectory(damaged);
        var damagedFile = Path.Combine(damaged, ".rb4-content-profiles.json"); File.WriteAllText(damagedFile, "broken JSON");
        blocked = false;
        try { ContentProfileService.Save(damaged, request.TitleId, "Must not overwrite", [tracked]); }
        catch (InvalidDataException) { blocked = true; }
        Check(blocked && File.ReadAllText(damagedFile) == "broken JSON", "damaged profile files are never silently overwritten");
        await installer.InstallAsync(request with { ReplaceExistingContent = true }, progress, CancellationToken.None);
        var reinstalled = ContentProfileService.FindAll(request.AddonDirectory, request.TitleId).Single();
        Check(reinstalled.ImportHistory?.Count == 2 && reinstalled.Collections!.Contains("Trial songs"),
            "replacement imports append history and preserve collections");

        foreach (var category in new[] { "gd", "gp", "" })
        {
            WriteSfo(source, "CUSA02084", id, category);
            Check(!AddonContentInspector.Inspect(source, "CUSA02084", []).CanSelect, "reject base/update/missing category in song queue");
            Check(!installer.Validate(request).IsValid, "reject non-add-on content before file changes");
            Check(CompatibilityReportService.Analyze(request, [], false).Items.Last().Severity == CompatibilitySeverity.Blocked, "vanilla caution cannot hide invalid metadata");
        }
        WriteSfo(source, "CUSA02084", "..", "ac");
        Check(!AddonContentInspector.Inspect(source, "CUSA02084", []).CanSelect, "reject path-like content identities");
        WriteSfo(source, "CUSA02084", "EP8802-CUSA02901_00-TESTSONG00000001", "ac");
        Check(!installer.Validate(request).IsValid, "reject contradictory content and title regions");
        WriteSfo(source, "CUSA02901", "EP8802-CUSA02901_00-TESTSONG00000001", "ac");
        var wrong = AddonContentInspector.Inspect(source, "CUSA02084", []);
        Check(wrong.WrongRegion && !wrong.IsSelected, "wrong-region folders remain blocked");
        var chart = Path.Combine(fixture, "notes.chart"); File.WriteAllText(chart, "[Song]");
        Check(!AddonContentInspector.Inspect(chart, "CUSA02084", []).CanSelect, "loose charts do not masquerade as converted RB4 songs");
        WriteSfo(source, "CUSA02084", id, "ac");
        WriteSfo(Path.Combine(source, "nested"), "CUSA02084", id, "ac");
        Check(!AddonContentInspector.Inspect(source, "CUSA02084", []).CanSelect, "reject ambiguous multi-package extracted folders");
        Console.WriteLine("Song import checks passed (vanilla import, duplicates, categories, regions, identities and loose charts).");
    }

    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    private static void WriteSfo(string root, string titleId, string contentId, string category)
    {
        var values = new Dictionary<string, string> { ["TITLE_ID"] = titleId, ["CONTENT_ID"] = contentId, ["CATEGORY"] = category, ["TITLE"] = "Custom: Trial" };
        var keys = new List<byte>(); var data = new List<byte>();
        var entries = new List<(ushort Key, uint Size, uint Offset)>();
        foreach (var pair in values)
        {
            var value = Encoding.UTF8.GetBytes(pair.Value + '\0');
            entries.Add(((ushort)keys.Count, (uint)value.Length, (uint)data.Count));
            keys.AddRange(Encoding.UTF8.GetBytes(pair.Key + '\0')); data.AddRange(value);
        }
        Directory.CreateDirectory(Path.Combine(root, "sce_sys"));
        using var writer = new BinaryWriter(File.Create(Path.Combine(root, "sce_sys", "param.sfo")));
        var keyOffset = 20 + entries.Count * 16;
        writer.Write(0x46535000u); writer.Write(0x101u); writer.Write((uint)keyOffset);
        writer.Write((uint)(keyOffset + keys.Count)); writer.Write((uint)entries.Count);
        foreach (var entry in entries) { writer.Write(entry.Key); writer.Write((ushort)0x204); writer.Write(entry.Size); writer.Write(entry.Size); writer.Write(entry.Offset); }
        writer.Write(keys.ToArray()); writer.Write(data.ToArray());
    }
}
