using System.Security.Cryptography;
using RB4ShadPS4Installer.Services;
using RB4ShadPS4Installer.Models;

internal static class LinkedContentRegression
{
    public static async Task Run(string root, Action<string, Dictionary<string, string>> writeSfo)
    {
        const string title = "CUSA02084", id = "UP8802-CUSA02084_00-LINKTEST";
        var area = Path.Combine(root, "linked-content");
        var managed = Path.Combine(area, "managed");
        var external = Path.Combine(area, "external ÃƒÆ’Ã†â€™Ãƒâ€šÃ‚Â©", "Song with spaces");
        void Package(string path, string cid = id, string region = title) => writeSfo(Path.Combine(path, "sce_sys", "param.sfo"),
            new() { ["TITLE_ID"] = region, ["CONTENT_ID"] = cid, ["CATEGORY"] = "ac", ["TITLE"] = "Custom: Linked test", ["VERSION"] = "01.00" });
        Package(external);
        File.WriteAllText(Path.Combine(external, "original-song.bin"), "SOURCE MUST NOT CHANGE");
        string Fingerprint(string path) => string.Join("|", Directory.GetFiles(path, "*", SearchOption.AllDirectories).Order()
            .Select(f => Path.GetRelativePath(path, f) + ":" + Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f)))));
        var original = Fingerprint(external);
        Check(LinkedContentService.Discover(Path.GetDirectoryName(external)!, title).Single() == external, "discovers direct extracted children");
        Reject(() => LinkedContentService.Add(managed, title, [external], () => true), "live session rejected before registry writes");
        Check(!File.Exists(LinkedContentService.RegistryPath(managed)), "live guard preserves registry");
        Check(LinkedContentService.Add(managed, title, [external], () => false) == 1, "registers one link");
        var item = ContentProfileService.FindAll(managed, title).Single();
        Check(item.IsLinked && item.IsAvailable && item.IsEnabled && item.ProfileKey == "link:" + id, "linked row preserves identity and availability");
        Check(!Directory.Exists(Path.Combine(managed, title)), "does not create copied content");
        var manifest = LinkedContentService.ManifestPath(managed, title);
        Check(File.ReadAllText(manifest) == "RB4_LINKED_CONTENT_V1\n" + id + "\t" + external + "\n", "UTF-8 manifest preserves spaces and accents");
        Reject(() => LinkedContentService.Add(managed, title, [external], () => false), "duplicate link rejected");
        var gameLibrary = Path.Combine(area, "games"); Directory.CreateDirectory(Path.Combine(gameLibrary, title));
        var request = new InstallRequest(InstallMode.Content, Path.Combine(area, "user"), gameLibrary,
            null, null, null, null, managed, [external], title, true, ReplaceExistingContent: true);
        var rejectedCopy = false;
        try { await new InstallerService().InstallAsync(request, new Progress<InstallProgress>(), default); }
        catch (InvalidOperationException ex) when (ex.Message.Contains("linked")) { rejectedCopy = true; }
        Check(rejectedCopy && Fingerprint(external) == original, "copied replacement refuses linked identity without touching source");
        var csv = Path.Combine(area, "catalog.csv");
        await InstalledContentCatalogService.ExportCsvAsync(csv, title, [item], null, default);
        Check(File.ReadAllText(csv).Contains("Linked external folder"), "catalog identifies linked storage");

        ContentProfileService.Save(managed, title, "Enabled links", [item]);
        ContentProfileService.SetEnabled(managed, title, [item], false, () => false);
        Check(!LinkedContentService.HasEnabled(managed, title) && !File.ReadAllText(manifest).Contains(id), "disabled links excluded from manifest");
        ContentProfileService.Apply(managed, title, "Enabled links", () => false);
        Check(LinkedContentService.HasEnabled(managed, title), "profile restores enabled link");
        Check(Fingerprint(external) == original, "enable, disable and profiles never alter original files");

        var copied = Path.Combine(managed, title, "copied"); Package(copied, "UP8802-CUSA02084_00-COPIED");
        var duplicate = Path.Combine(area, "copied-duplicate"); Package(duplicate, "UP8802-CUSA02084_00-COPIED");
        Reject(() => LinkedContentService.Add(managed, title, [duplicate], () => false), "copied identity rejected");
        Reject(() => LinkedContentService.Add(managed, title, [copied], () => false), "managed sources rejected");
        var wrong = Path.Combine(area, "wrong-region"); Package(wrong, "EP8802-CUSA02901_00-WRONG", "CUSA02901");
        Reject(() => LinkedContentService.Add(managed, title, [wrong], () => false), "wrong region rejected");

        // A failed manifest write must also roll back already-moved copied folders.
        File.Delete(manifest); Directory.CreateDirectory(manifest);
        var registry = LinkedContentService.RegistryPath(managed);
        var beforeFailure = File.ReadAllText(registry);
        Reject(() => ContentProfileService.SetEnabled(managed, title, ContentProfileService.FindAll(managed, title), false, () => false), "failed mixed profile rolls back");
        Check(Directory.Exists(copied) && File.ReadAllText(registry) == beforeFailure, "copied folder and registry restored after write failure");
        Directory.Delete(manifest);
        item = LinkedContentService.Find(managed, title).Single();
        ContentProfileService.SetEnabled(managed, title, [item], false, () => false);
        ContentProfileService.SetEnabled(managed, title, LinkedContentService.Find(managed, title), true, () => false);

        var offline = external + "-offline";
        Directory.Move(external, offline);
        item = LinkedContentService.Find(managed, title).Single();
        Check(!item.IsAvailable && item.IsLinked, "missing source remains visible");
        Check(ContentAuditService.Audit(managed, title, null, default).Findings.Any(f => f.Title.Contains("Linked source")), "audit reports missing source");
        ContentProfileService.SetEnabled(managed, title, [item], false, () => false);
        Check(LinkedContentService.Remove(managed, title, LinkedContentService.Find(managed, title), () => false) == 1, "offline link can be removed");
        Check(Fingerprint(offline) == original && Directory.Exists(copied), "unlink preserves source and unrelated copies");
        File.WriteAllText(registry, "broken JSON");
        Reject(() => LinkedContentService.Add(managed, title, [offline], () => false), "damaged registry not overwritten");
        Check(File.ReadAllText(registry) == "broken JSON", "damaged registry preserved");
        Console.WriteLine("Linked content: source preservation, profiles, rollback, duplicate/region checks and offline removal passed.");
    }
    private static void Check(bool value, string message) { if (!value) throw new Exception(message); }
    private static void Reject(Action action, string message)
    {
        try { action(); } catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or InvalidDataException or InvalidOperationException or ArgumentException) { return; }
        throw new Exception(message);
    }
}
