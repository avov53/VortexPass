using System.Text.RegularExpressions;
using VortexPass.Core.Models;
namespace VortexPass.Core.Services;

public sealed record TlsTemplateDescriptor(string Id,string Path,string Sni,string Sha256);
public sealed record StrategyCatalogEntry(string Id,string Family,string Split,int Repeats,int QuicRepeats,TlsTemplateDescriptor Template);
public sealed class CatalogScreenLimitException:Exception { }
public static class StrategyCatalog
{
    public const int Version=1;
    public const string EngineSha256="affb4f69d2ea302a7abccd5325d81826e140ddae014f1e070bc4a6c0dd555188";
    public static readonly TlsTemplateDescriptor[] Templates=[new("google","files\\tls_clienthello_www_google_com.bin","www.google.com","936c2bee4cfb80aa3c426b2dcbcc834b3fbcd1adb17172959dc569c73a14275c"),new("max","files\\tls_clienthello_max_ru.bin","max.ru","4ee0870abe0a0128600b0095189987ba1d210dae8bf963bc725aff49cf922624"),new("4pda","files\\tls_clienthello_4pda_to.bin","4pda.to","eefeaf09dde8d69b1f176212541f63c68b314a33a335eced99a8a29f17254da8")];
    public static readonly IReadOnlyList<StrategyCatalogEntry> Entries=Build();
    static StrategyCatalogEntry[] Build()
    {
        var result=new List<StrategyCatalogEntry>();
        foreach(var family in new[]{"segment","disorder","fake-split","fake-disorder"})
        foreach(var split in new[]{"1","midsld","1,midsld"})
        foreach(var q in new[]{1,2})
        foreach(var template in family.StartsWith("fake")?Templates:Templates.Take(1))
        foreach(var repeat in family.StartsWith("fake")?new[]{2,4}:new[]{0})
            result.Add(new($"catalog-v1-{family}-{split.Replace(',','_')}-{template.Id}-r{repeat}-q{q}-h{template.Sha256[..8]}",family,split,repeat,q,template));
        return result.ToArray();
    }
    public static bool IsCatalog(string? id)=>id?.StartsWith("catalog-",StringComparison.Ordinal)==true || Winws2StrategyCatalog.IsCatalogId(id);
    public static bool UsesCatalog(AdvisorStrategySpec spec)=>new[]{spec.YouTube,spec.Discord,spec.Roblox,spec.Telegram}.Any(IsCatalog)||spec.SiteStrategies is not null;
    public static AdvisorStrategySpec Project(AdvisorStrategySpec control,AdvisorStrategySpec suggestion)=>!UsesCatalog(suggestion)?suggestion:control with{
        EngineVersion=suggestion.EngineVersion,
        YouTube=IsCatalog(suggestion.YouTube)?suggestion.YouTube:control.YouTube,YouTubeParameters=IsCatalog(suggestion.YouTube)?null:control.YouTubeParameters,
        Discord=IsCatalog(suggestion.Discord)?suggestion.Discord:control.Discord,Roblox=IsCatalog(suggestion.Roblox)?suggestion.Roblox:control.Roblox,
        SiteStrategies=suggestion.SiteStrategies??control.SiteStrategies};
    public static string Label(string id)=>Winws2StrategyCatalog.Find(id) is {} w2 ? w2.LabelText : Entries.FirstOrDefault(e=>e.Id==id) is {} e?"Каталог · "+(e.Family switch{"segment"=>"разделение TLS","disorder"=>"порядок сегментов","fake-split"=>"TLS + разделение",_=>"TLS + порядок сегментов"}):id;
    public static StrategyCatalogEntry? FindV1(string id)=>Entries.FirstOrDefault(e=>e.Id==id);
    public static void ValidateCatalogId(string id,string level)
    {
        if(Winws2StrategyCatalog.IsCatalogId(id)){Winws2StrategyCatalog.Require(id,level);return;}
        _ = Require(id,level);
    }
    public static StrategyCatalogEntry Require(string id,string level)=>Entries.FirstOrDefault(e=>e.Id==id&&e.Repeats<=AdvisorStrategyPolicy.MaxTcpRepeats(level)&&
        (level!="light"||e.Family=="segment"))??throw new ArgumentException("Недопустимый вариант каталога");
    public static IEnumerable<StrategyCatalogEntry> Allowed(string level)=>Entries.Where(e=>e.Repeats<=AdvisorStrategyPolicy.MaxTcpRepeats(level)&&(level!="light"||e.Family=="segment"));
    public static string Compose(string rule,string id,string level)
    {
        if (Winws2StrategyCatalog.IsCatalogId(id))
            return Winws2StrategyCatalog.ComposeCatalogRule(rule, id, level);
        var e=Require(id,level);var tcp=rule.Contains("--filter-tcp=");
        var filter=Regex.Replace(rule,@"(?:--dpi-desync[^\s]*|--ip-id=[^\s]*)\s*","").Replace(" --new","").Trim();
        var technique=e.Family switch{"segment"=>"multisplit","disorder"=>"multidisorder","fake-split"=>"fake,multisplit",_=>"fake,multidisorder"};
        var body=tcp?$"--dpi-desync={technique} --dpi-desync-split-pos={(rule.Contains("--filter-tcp=80 ")?"method+2":e.Split)} --dpi-desync-cutoff=n3"+
            (e.Repeats>0?$" --dpi-desync-repeats={e.Repeats} --dpi-desync-fooling=badseq --dpi-desync-fake-tls={e.Template.Path} --dpi-desync-fake-tls-mod=rnd,dupsid,sni={e.Template.Sni}":""):
            $"--dpi-desync=fake --dpi-desync-repeats={e.QuicRepeats} --dpi-desync-fake-quic=files\\quic_initial_www_google_com.bin --dpi-desync-cutoff=d2";
        return filter+" "+body+" --new";
    }
    public static IEnumerable<StrategyCatalogEntry> Ordered(string level,IReadOnlyList<ServiceRouteGroup>? evidence)
    {
        var integrity=evidence?.Any(g=>g.Detail.Contains("BAD_MAC",StringComparison.OrdinalIgnoreCase))==true;
        // Round-robin families/templates before refining the same family.
        return Allowed(level).OrderBy(e=>integrity&&e.Family.StartsWith("fake")?1:0)
            .ThenBy(e=>e.Split=="1,midsld"?0:e.Split=="midsld"?1:2).ThenBy(e=>e.Repeats>2?1:0)
            .ThenBy(e=>e.Template.Id=="google"?0:e.Template.Id=="max"?1:2).ThenBy(e=>e.QuicRepeats).ThenBy(e=>e.Family);
    }
    public static IEnumerable<AdvisorStrategySpec> Candidates(AdvisorStrategySpec control,AdvisorRequest request,IReadOnlyList<AdvisorServiceEvidence> evidence)
    {
        if (request.EngineVersion != (int)EngineKind.WinwsV1)
            return Winws2StrategyCatalog.Candidates(control, request, evidence);

        var queues=request.Services.Where(s=>s is "youtube" or "discord" or "roblox"||s.StartsWith("site-rule:")).Select(service=>
        {
            var measured=evidence.FirstOrDefault(e=>e.Service==service);
            if(measured?.Confirmed==true||measured?.SystemDnsReady==false||measured?.Groups?.Any(g=>g.Id=="dns"&&g.State!="confirmed")==true)return new Queue<AdvisorStrategySpec>();
            var queue = new Queue<AdvisorStrategySpec>();
            if (service == "discord")
            {
                queue.Enqueue(control with { Discord = "discord-startup-media" });
                queue.Enqueue(control with { Discord = "discord-startup" });
                queue.Enqueue(control with { Discord = "discord-media" });
            }
            foreach (var spec in Ordered(request.Level,measured?.Groups).Select(e=>service switch{
                "youtube"=>control with{YouTube=e.Id,YouTubeParameters=null},"discord"=>control with{Discord=e.Id},"roblox"=>control with{Roblox=e.Id},
                _=>control with{SiteStrategies=new SiteStrategyMap(control.SiteStrategies??[]){[service[10..]]=e.Id}}})) queue.Enqueue(spec);
            return queue;
        }).ToArray();
        return IterateQueues(queues);
    }

    private static IEnumerable<AdvisorStrategySpec> IterateQueues(Queue<AdvisorStrategySpec>[] queues)
    {
        while(queues.Any(q=>q.Count>0))foreach(var queue in queues)if(queue.TryDequeue(out var candidate))yield return candidate;
    }
}
