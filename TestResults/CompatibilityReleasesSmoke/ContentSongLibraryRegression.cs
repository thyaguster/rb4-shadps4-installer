using System.Text;
using RB4ShadPS4Installer.Models;
using RB4ShadPS4Installer.Services;

internal static class ContentSongLibraryRegression
{
    public static void Run(string root)
    {
        var area = Path.Combine(root,"song-library"); var user = Path.Combine(area,"user");
        var pack = Path.Combine(area,"pack"); var disabled = Path.Combine(area,"disabled"); var linked = Path.Combine(area,"external");
        Song(pack,"one",90023914,"A Agua","Quim Barreiros");
        Song(pack,"two",1020499,"Juice","Lizzo");
        Song(pack,"duplicate",90023914,"A Agua","Quim Barreiros");
        Song(pack,"tutorial",5200,"Tutorial","Artist",tutorial:true);
        File.WriteAllBytes(Path.Combine(pack,"bad.songdta_ps4"),[1,2,3]);
        Song(disabled,"off",1020545,"Take Me Home, Country Roads","John Denver");
        Song(linked,"linked",96661117,"Verdes Anos","Carlos Paredes");
        var profile = NativeSetlistService.ProfilePath(user,"CUSA02084","1000"); Directory.CreateDirectory(Path.GetDirectoryName(profile)!);
        var baseline = NativeSetlistCodec.Read(NativeSetlistRegression.Fixture());
        File.WriteAllBytes(profile,NativeSetlistCodec.Write(baseline,[
            new("launcher test",3000,[90023914,1020499,1020545],false,Guid.NewGuid().ToByteArray()),
            new("PC mixed songs",3000,[90023914,96661117],false,Guid.NewGuid().ToByteArray())]));
        var other = NativeSetlistService.ProfilePath(user,"CUSA02084","1002"); Directory.CreateDirectory(Path.GetDirectoryName(other)!);
        File.WriteAllBytes(other,NativeSetlistCodec.Write(baseline,[new("Other player",1000,[90023914],false,Guid.NewGuid().ToByteArray())]));
        var sources = new InstalledContentItem[] {
            new("Multi-song pack","PACK",pack,null,Collections:["Community"]),
            new("Disabled pack","OFF",disabled,null,false),
            new("Linked pack","LINK",linked,null,IsLinked:true),
            new("Offline pack","MISSING",Path.Combine(area,"missing"),null,IsLinked:true,IsAvailable:false) };
        var before = Snapshot(area);
        var result = ContentSongLibraryService.Load(sources,user,"CUSA02084",default);
        var songs = result[0].SongDetails!;
        Check(songs.Songs.Count==2 && songs.Issues.Count==1,"pack scans deduplicate repeated metadata, omit tutorials and retain valid songs alongside malformed files");
        var agua = songs.Songs.Single(s=>s.Id==90023914);
        Check(agua.Setlists.Count==3 && agua.Setlists.Any(s=>s.Name=="PC mixed songs" && s.Player=="1000") && agua.Setlists.Any(s=>s.Player=="1002"),"song membership includes native setlist names and their local players");
        Check(result[1].SongDetails!.Songs.Count==1 && !result[1].IsEnabled,"disabled package remains inspectable without enabling it");
        Check(result[2].IsLinked && result[2].SongDetails!.Songs.Single().Name=="Verdes Anos","linked external folders use the same read-only song inspection");
        Check(result[3].SongDetails!.Songs.Count==0 && result[3].SongDetails!.Summary.Contains("unavailable",StringComparison.OrdinalIgnoreCase),"offline links stay listed without invented empty-library claims");
        Check(ContentLibraryService.MatchesQuery(result[0],"Lizzo") && ContentLibraryService.MatchesQuery(result[0],"PC mixed songs") && !ContentLibraryService.MatchesQuery(result[0],"not present"),"search includes child artist and setlist membership");
        songs.ApplySearch("Lizzo"); Check(songs.IsExpanded && songs.VisibleSongs.Single().Name=="Juice" && songs.Summary.Contains("1 of 2"),"song matches automatically expand and narrow the pack");
        songs.ApplySearch(""); Check(songs.VisibleSongs.Count==2 && songs.IsExpanded,"clearing search restores songs without closing a manually expanded pack");
        songs.ApplySearch("Multi-song pack"); Check(songs.VisibleSongs.Count==2,"parent-package matches keep all songs visible");
        Check(Snapshot(area).SequenceEqual(before),"inspection, membership lookup and search never alter package or player files");
        File.WriteAllBytes(other,[1,2,3]);
        result = ContentSongLibraryService.Load(sources,user,"CUSA02084",default);
        Check(!result[0].SongDetails!.Songs[0].MembershipComplete && result[0].SongDetails!.Songs[0].PlaylistLabel.Contains("unreadable"),"a damaged profile does not erase known memberships or pretend lookup was complete");
        var empty = ContentSongLibraryService.Load([sources[0]],Path.Combine(area,"no-players"),"CUSA02084",default);
        Check(empty[0].SongDetails!.Songs.All(s=>s.MembershipComplete && s.Setlists.Count==0),"no native profiles gives an empty membership result");
        using var cancel = new CancellationTokenSource();cancel.Cancel();
        try{ContentSongLibraryService.Load(sources,user,"CUSA02084",cancel.Token);throw new Exception("cancel expected");}catch(OperationCanceledException){}
        Console.WriteLine("Pack song library passed (multi-song/disabled/linked/offline packs, partial metadata errors, native per-player memberships, child search and read-only scans).");
    }
    private static void Song(string root,string stem,int id,string name,string artist,bool tutorial=false)
    {
        var folder=Path.Combine(root,"songs",stem);Directory.CreateDirectory(folder);
        var bytes=new byte[1208];using var s=new MemoryStream(bytes);using var w=new BinaryWriter(s);
        w.Write(11);w.Write(id);s.Position=36;w.Write(Encoding.UTF8.GetBytes(name));s.Position=292;w.Write(Encoding.UTF8.GetBytes(artist));s.Position=880;w.Write(180000f);s.Position=912;w.Write(tutorial);
        File.WriteAllBytes(Path.Combine(folder,stem+".songdta_ps4"),bytes);
    }
    private static string[] Snapshot(string root)=>Directory.GetFiles(root,"*",SearchOption.AllDirectories).Order().Select(p=>p+":"+Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(p)))).ToArray();
    private static void Check(bool value,string message){if(!value)throw new Exception(message);}
}
