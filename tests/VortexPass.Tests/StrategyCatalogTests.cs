using System.Text.Json;
using VortexPass.Core.Models;
using VortexPass.Core.Services;
internal static class StrategyCatalogTests
{
    static void Check(bool value,string message){if(!value)throw new Exception(message);}
    public static async Task Run()
    {
        Check(Winws2StrategyCatalog.Entries.Count>=40&&Winws2StrategyCatalog.Entries.Select(e=>e.Id).Distinct().Count()==Winws2StrategyCatalog.Entries.Count,"Duplicate winws2 catalog identifiers");
        Check(StrategyCatalog.Entries.Count==84&&StrategyCatalog.Entries.Select(e=>e.Id).Distinct().Count()==84,"Duplicate catalog identifiers");
        Check(await HashVerifier.MatchesAsync("components/zapret/winws2.exe",Winws2StrategyCatalog.EngineSha256),"winws2 engine differs from pinned hash");
        Check(await HashVerifier.MatchesAsync("components/zapret/winws.exe",StrategyCatalog.EngineSha256),"Catalog engine differs from pinned capabilities");
        var legacy=new AdvisorStrategySpec{Discord="flowseal-general",YouTube="youtube-tls"};
        var command=WinwsProfileComposer.Compose(new(){YouTube=true,Discord=true,TelegramWeb=true,GameFilter=true},"medium",new(){SelectedGames=["roblox","phasmophobia"]},null,null,advisorStrategy:legacy);
        foreach(var entry in Winws2StrategyCatalog.Allowed("medium").Take(20))
        {
            var candidate=legacy with{YouTube=entry.Id};AdvisorStrategyPolicy.Validate(candidate,"medium");
            var trial=WinwsProfileComposer.ComposeYoutubeOnly(command,legacy,candidate);YoutubeOnlyPolicy.AssertIsolated(command,trial);
            if(entry.Atomic.SeqOvl==0)
                Check(!trial.Split(" --new").Where(WinwsProfileComposer.IsYoutubeRule).Any(r=>r.Contains("seqovl")),"Catalog inherited global overlap");
        }
        var id=Guid.NewGuid().ToString();var first=Winws2StrategyCatalog.Entries[0].Id;
        var projected=StrategyCatalog.Project(legacy,new(){Discord=first,Telegram="direct",Tuning=3,TcpRepeats=10,RouteTemplate="narrow"});
        Check(projected.Telegram==legacy.Telegram&&projected.Tuning==legacy.Tuning&&projected.TcpRepeats==legacy.TcpRepeats&&projected.RouteTemplate==legacy.RouteTemplate,"Catalog proposal changed global parameters or Telegram");
        var site=legacy with{SiteStrategies=new(){[id]=first}};
        Check(JsonSerializer.Deserialize<AdvisorStrategySpec>(JsonSerializer.Serialize(site))==site,"Site strategy equality/persistence lost");
        Check(JsonSerializer.Deserialize<AdvisorStrategySpec>(JsonSerializer.Serialize(legacy))!.Key==legacy.Key,"Legacy key changed");
        Check(!JsonSerializer.Serialize(new YoutubeParameters()).Contains("TemplateId"),"Legacy parameter JSON acquired an incompatible field");
        var model=AdvisorStrategyPolicy.ParseYoutubeOutput("[{\"t\":3,\"s\":2,\"r\":2,\"q\":1,\"h\":1}]",new("medium","fixture","network","standard",["youtube"])).Single();
        Check(model.YouTubeParameters?.TemplateId=="max"&&
              YoutubeParametersPolicy.Tcp(model.YouTubeParameters,true,EngineKind.WinwsV2).Contains("fake_tls_max")&&
              YoutubeParametersPolicy.Tcp(model.YouTubeParameters,true,EngineKind.WinwsV1).Contains("tls_clienthello_max_ru.bin"),"Model TLS selection lost");
        var profile=new SavedConnectionProfile{Name="catalog site",SiteRules=[new(){Id=id,Name="fixture",Domain="example.org"}],Strategy=site};
        var imported=ProfileTransferService.Parse(ProfileTransferService.Export(profile));
        Check(imported.SiteRules.Single().StrategyId==first&&imported.Strategy is null,"Exchange lost per-site preference or imported network proof");
        foreach(var level in AdvisorStrategyPolicy.Levels)foreach(var e in Winws2StrategyCatalog.Allowed(level))Winws2StrategyCatalog.Require(e.Id,level);
        var rejected=false;try{AdvisorStrategyPolicy.Validate(legacy with{Discord="catalog-arbitrary --filter-tcp=1"},"medium");}catch(ArgumentException){rejected=true;}Check(rejected,"Unknown catalog command accepted");
        var candidates=StrategyCatalog.Candidates(legacy,new("medium","fixture","network","standard",["discord","roblox","site-rule:"+id]),[]).Take(3).ToArray();
        Check(candidates[0].Discord!=legacy.Discord&&candidates[1].Roblox!=legacy.Roblox&&candidates[2].SiteStrategies is not null,"Catalog starves later services");
        foreach(var template in Winws2StrategyCatalog.Templates)
        {
            var path=Path.Combine("components/zapret",template.FilePath.Replace('\\',Path.DirectorySeparatorChar));var data=await File.ReadAllBytesAsync(path);
            Check(data.Length>8&&data[0]==22&&data[5]==1,"Invalid TLS handshake template");
            Check(await HashVerifier.MatchesAsync(path,template.Sha256),"TLS descriptor hash mismatch");
        }
    }
}
