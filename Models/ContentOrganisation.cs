namespace RB4ShadPS4Installer.Models;

public enum ContentSourceKind { Unknown, CommunityCustom, OfficialDlc }
public sealed record ContentImportRecord(string SourcePath, string FileName, string BatchId, DateTimeOffset ImportedAt);
internal sealed record ContentLibraryEntry(string[] Collections, ContentSourceKind? Source, ContentImportRecord[] Imports);
internal sealed record ContentLibraryDocument(int FormatVersion, Dictionary<string, Dictionary<string, ContentLibraryEntry>> Regions);
