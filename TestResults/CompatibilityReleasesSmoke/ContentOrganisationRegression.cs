using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

internal static class ContentOrganisationRegression
{
    public static async Task Run(string root)
    {
        var library = Path.Combine(root, "organisation");
        const string title = "CUSA02084";
        var a = new InstalledContentItem("Custom: Example", "A", "folder-a", null);
        var b = new InstalledContentItem("Ambiguous", "B", "folder-b", null);
        Check(b.EffectiveSource == ContentSourceKind.Unknown, "publisher/title ambiguity must not imply official DLC");
        ContentLibraryService.Organise(library, title, ["A"], new Dictionary<string, bool?> { ["Portuguese"] = true }, ContentSourceKind.CommunityCustom);
        ContentLibraryService.Organise(library, title, ["A", "B"], new Dictionary<string, bool?> { ["Portuguese"] = null, ["Favourites"] = true }, null);
        var items = ContentLibraryService.Decorate(library, title, [a, b]);
        Check(items[0].Collections!.Count == 2 && items[1].Collections!.SequenceEqual(["Favourites"]), "mixed collection selection preserves each package's membership");
        Check(items[1].Source is null, "keep existing source preserves unknown labels");
        var untouchedRegion = ContentLibraryService.Decorate(library, "CUSA02901", [a]);
        Check(untouchedRegion[0].Collections is null, "metadata is region-scoped");
        using (var transaction = new FileTransaction(Path.Combine(root, "org-txn"), title, false))
        {
            ContentLibraryService.RecordImports(library, title, [("A", @"T:\Songs\original.pkg")], "batch1", transaction.PrepareFile);
            transaction.Commit();
        }
        items = ContentLibraryService.Decorate(library, title, [a with { IsEnabled = false }, b]);
        Check(!items[0].IsEnabled && items[0].Collections!.Count == 2 && items[0].ImportHistory![0].FileName == "original.pkg", "import metadata retains organisation and follows disabled packages");
        Check(ContentLibraryService.MatchesQuery(items[0], "Portuguese") && ContentLibraryService.MatchesQuery(items[0], "original.pkg"), "search includes collections and original package names");
        using (var transaction = new FileTransaction(Path.Combine(root, "org-rollback"), title, false))
        {
            ContentLibraryService.RecordImports(library, title, [("A", "replacement.pkg")], "batch2", transaction.PrepareFile);
            transaction.Rollback();
        }
        Check(ContentLibraryService.Decorate(library, title, [a])[0].ImportHistory!.Count == 1, "rollback restores import history with the content transaction");
        ContentLibraryService.Organise(library, title, ["A"], new Dictionary<string, bool?> { ["Portuguese"] = false }, ContentSourceKind.Unknown);
        var updated = ContentLibraryService.Decorate(library, title, [a])[0];
        Check(updated.EffectiveSource == ContentSourceKind.Unknown && updated.Collections!.Count == 1 && updated.ImportHistory!.Count == 1,
            "removing a collection and overriding title-derived source preserves import history");
        var csv = Path.Combine(root, "organised.csv");
        await InstalledContentCatalogService.ExportCsvAsync(csv, title, [updated], null, CancellationToken.None);
        var text = File.ReadAllText(csv);
        Check(text.Contains("Favourites") && text.Contains("original.pkg") && text.Contains("batch1"), "catalog exports organisation and import evidence");
        var metadata = ContentLibraryService.MetadataPath(library);
        File.WriteAllText(metadata, "{broken");
        try { ContentLibraryService.Organise(library, title, ["A"], new Dictionary<string, bool?>(), null); throw new Exception("corrupt history overwritten"); }
        catch (InvalidDataException) { }
        Check(File.ReadAllText(metadata) == "{broken", "damaged history must not be overwritten");
        Console.WriteLine("Content organisation checks passed (bulk mixed collections, source labels, regions, import history, rollback and export).");
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
}
