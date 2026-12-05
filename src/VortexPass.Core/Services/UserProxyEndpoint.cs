using System.Net.Security;
using System.Text;

namespace VortexPass.Core.Services;

public sealed class UserProxyEndpoint(string protocol, string host, int port, string username, string password)
{
    public string Host { get; } = host;
    public int Port { get; } = port;

    public void Validate()
    {
        if (protocol is not ("https" or "socks5") || Uri.CheckHostName(Host)==UriHostNameType.Unknown || Port is <1 or >65535)
            throw new ArgumentException("Укажите протокол, имя или IP и порт прокси.");
        if (username.Contains(':') || Encoding.UTF8.GetByteCount(username)>255 || Encoding.UTF8.GetByteCount(password)>255 ||
            (username.Length==0 && password.Length!=0))
            throw new ArgumentException("Проверьте логин и пароль прокси.");
    }

    internal async Task<Stream> OpenAsync(Stream transport,string target,int port,CancellationToken token)
    {
        if (protocol=="socks5")
        {
            await WarpHttpProxy.OpenSocksAsync(transport,target,port,token,username,password);
            return transport;
        }

        var tls = new SslStream(transport);
        try
        {
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions{TargetHost=Host},token);
            var authority=$"{target}:{port}";
            var authorization=username.Length==0 ? "" : "Proxy-Authorization: Basic "+
                Convert.ToBase64String(Encoding.UTF8.GetBytes(username+":"+password))+"\r\n";
            await tls.WriteAsync(Encoding.ASCII.GetBytes($"CONNECT {authority} HTTP/1.1\r\nHost: {authority}\r\n{authorization}\r\n"),token);
            var header=new byte[16384];
            for(var size=1;size<=header.Length;size++)
            {
                await tls.ReadExactlyAsync(header.AsMemory(size-1,1),token);
                if(size<4 || !header.AsSpan(size-4,4).SequenceEqual("\r\n\r\n"u8))continue;
                var status=Encoding.ASCII.GetString(header,0,size).Split(' ',3);
                if(status.Length>=2 && status[0] is "HTTP/1.1" or "HTTP/1.0" && status[1]=="200")return tls;
                throw new IOException("HTTPS-прокси отклонил CONNECT.");
            }
            throw new IOException("Слишком длинный ответ HTTPS-прокси.");
        }
        catch { tls.Dispose(); throw; }
    }
}
