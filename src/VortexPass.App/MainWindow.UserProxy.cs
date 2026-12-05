using System.IO;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using VortexPass.Core.Services;

namespace VortexPass.App;

public partial class MainWindow
{
    private sealed record ProxyConfig(string Protocol, string Host, int Port, string Username, string[] Sites, string? Ciphertext = null);
    private static readonly Dictionary<string,string[]> ProxySites = new()
    {
        ["telegram"] = ["web.telegram.org", "telegram-cdn.org"],
        ["chatgpt"] = ["chatgpt.com", "auth.openai.com", "oaistatic.com", "oaiusercontent.com"],
        ["gemini"] = ["gemini.google.com", "generativelanguage.googleapis.com"],
    };
    private WarpPacService? _userPac;
    private readonly SemaphoreSlim _userProxyGate = new(1,1);
    private string UserProxyPath => Path.Combine(_settingsStore.DirectoryPath, "user-proxy.settings.json");

    private ProxyConfig LoadUserProxy() => File.Exists(UserProxyPath)
        ? JsonSerializer.Deserialize<ProxyConfig>(File.ReadAllText(UserProxyPath))!
        : new("https","",443,"",[]);

    private Task PublishUserProxyAsync(ProxyConfig config,string? error=null) => PostUiAsync(new {
        type="userProxy.status", protocol=config.Protocol, host=config.Host, port=config.Port, username=config.Username, sites=config.Sites,
        hasPassword=config.Ciphertext is not null, active=_userPac is not null,error
    });

    private async Task HandleUserProxyAsync(string command, JsonElement root)
    {
        await _userProxyGate.WaitAsync(_lifetime.Token);
        ProxyConfig config = new("https","",443,"",[]);
        try
        {
            config=LoadUserProxy();
            if(command=="userProxy.stop")
            {
                await StopUserProxyAsync();
            }
            else if(command=="userProxy.start")
            {
                if(_warpTransitioning || _connectionLaunching || _advisorRunning ||
                    _warpStatus.State==WarpConnectionState.Connected || _warpPac.PacUri is not null)
                    throw new InvalidOperationException("Сначала завершите операцию или отключите WARP внутри VortexPass.");
                var next=JsonSerializer.Deserialize<ProxyConfig>(root.GetProperty("config"),
                    new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                if(next.Sites is null || next.Sites.Length==0 || next.Sites.Any(site=>!ProxySites.ContainsKey(site)))
                    throw new ArgumentException("Выберите сайты для прокси.");
                if(next.Protocol is null || next.Host is null || next.Username is null)throw new ArgumentException("Заполните настройки прокси.");
                var supplied=root.GetProperty("password").GetString() ?? "";
                bool reuse=!root.TryGetProperty("forgetPassword",out var forget) || !forget.GetBoolean();
                reuse=reuse && supplied.Length==0 && next.Host==config.Host && next.Port==config.Port &&
                    next.Protocol==config.Protocol && next.Username==config.Username && config.Ciphertext is not null;
                var password=reuse ? TransformSecret(config.Ciphertext!,decrypt:true) : supplied;
                var endpoint=new UserProxyEndpoint(next.Protocol,next.Host,next.Port,next.Username,password);
                endpoint.Validate();
                var stored=next with {Ciphertext=password.Length==0?null:TransformSecret(password,decrypt:false)};
                using var timeout=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(18));
                var candidate=new WarpPacService();
                try
                {
                    _proxyManager.EnsureCanApply();
                    var pac=await candidate.StartAsync(next.Sites.SelectMany(site=>ProxySites[site]).Distinct(),0,0,timeout.Token,endpoint);
                    await candidate.VerifyPacAsync(timeout.Token);
                    using var handler=new SocketsHttpHandler{Proxy=new WebProxy(candidate.HttpProxyUri!),AllowAutoRedirect=false,UseCookies=false};
                    using var client=new HttpClient(handler);
                    await Task.WhenAll(next.Sites.Distinct().Select(async site=>{
                        using var reply=await client.GetAsync("https://"+ProxySites[site][0]+"/",HttpCompletionOption.ResponseHeadersRead,timeout.Token);
                        if((int)reply.StatusCode>=400)throw new IOException($"{ProxySites[site][0]}: HTTP {(int)reply.StatusCode}");
                    }));
                    if(_warpTransitioning || _warpStatus.State==WarpConnectionState.Connected || _warpPac.PacUri is not null)
                        throw new InvalidOperationException("Состояние WARP изменилось во время проверки.");
                    var old=_userPac;
                    try
                    {
                        _proxyManager.ApplyPac(pac);
                        File.WriteAllText(UserProxyPath+".tmp",JsonSerializer.Serialize(stored));
                        File.Move(UserProxyPath+".tmp",UserProxyPath,true);
                    }
                    catch
                    {
                        if(old?.PacUri is {} previous)_proxyManager.ApplyPac(previous);
                        else _proxyManager.RestoreIfOwned();
                        throw;
                    }
                    _userPac=candidate;
                    config=stored;
                    if(old is not null)await old.StopAsync();
                }
                finally
                {
                    if(!ReferenceEquals(_userPac,candidate))await candidate.StopAsync();
                }
            }
            await PublishUserProxyAsync(config);
        }
        catch(Exception ex)
        {
            var detail=ex switch {
                OperationCanceledException=>"Истекло время проверки прокси.",
                HttpRequestException=>"Проверьте доступность прокси, учётные данные и сертификаты HTTPS.",
                _=>ex.Message
            };
            await PublishUserProxyAsync(config,detail);
        }
        finally{_userProxyGate.Release();}
    }

    private async Task StopUserProxyAsync()
    {
        if(_userPac is not {} active)return;
        _proxyManager.RestoreIfOwned();
        _userPac=null;
        await active.StopAsync();
    }

    private static string TransformSecret(string value,bool decrypt)
    {
        var bytes=decrypt ? Convert.FromBase64String(value) : Encoding.UTF8.GetBytes(value);
        var pin=GCHandle.Alloc(bytes,GCHandleType.Pinned);
        var input=new DataBlob{Length=bytes.Length,Pointer=pin.AddrOfPinnedObject()};
        try
        {
            var ok=decrypt
                ? CryptUnprotectData(ref input,0,0,0,0,1,out var output)
                : CryptProtectData(ref input,null,0,0,0,1,out output);
            if(!ok)throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            try
            {
                var result=new byte[output.Length];
                Marshal.Copy(output.Pointer,result,0,result.Length);
                return decrypt?Encoding.UTF8.GetString(result):Convert.ToBase64String(result);
            }
            finally{LocalFree(output.Pointer);}
        }
        finally{Array.Clear(bytes);pin.Free();}
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob { public int Length; public nint Pointer; }
    [DllImport("crypt32.dll",CharSet=CharSet.Unicode,SetLastError=true)]
    private static extern bool CryptProtectData(ref DataBlob input,string? description,nint entropy,nint reserved,nint prompt,int flags,out DataBlob output);
    [DllImport("crypt32.dll",SetLastError=true)]
    private static extern bool CryptUnprotectData(ref DataBlob input,nint description,nint entropy,nint reserved,nint prompt,int flags,out DataBlob output);
    [DllImport("kernel32.dll")]
    private static extern nint LocalFree(nint pointer);
}
