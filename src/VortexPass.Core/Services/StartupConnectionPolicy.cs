using VortexPass.Core.Models;
namespace VortexPass.Core.Services;
public static class StartupConnectionPolicy
{
    public static void Select(AppSettings settings,string id)
    {
        if(!settings.StartWithWindows)throw new InvalidOperationException("Сначала включите запуск VortexPass с Windows");
        if(!settings.SavedConnections.Any(p=>p.Id==id))throw new InvalidOperationException("Профиль автоподключения не найден");
        settings.StartupConnectionId=id;settings.StartProtectionOnStartup=true;settings.StartupProfileChoiceRequired=false;
    }
    public static string Reason(AppSettings settings,bool startup)=>!startup?"обычный запуск, без --startup":!settings.StartWithWindows?"запуск с Windows отключён":!settings.StartProtectionOnStartup?"автоподключение выключено":!settings.SavedConnections.Any(p=>p.Id==settings.StartupConnectionId)?"профиль не найден":"подключаем выбранный профиль";
    public static async Task ConnectAsync(
        Func<bool> networkReady, Func<bool> applicationReady, Func<int,CancellationToken,Task> connect,
        Func<Exception,Task> rollback, TimeSpan attemptTimeout, TimeSpan retryDelay, CancellationToken token)
    {
        for(var attempt=1;attempt<=2;attempt++)
        {
            while(!networkReady() || !applicationReady())await Task.Delay(250,token);
            token.ThrowIfCancellationRequested();
            using var round=CancellationTokenSource.CreateLinkedTokenSource(token);
            round.CancelAfter(attemptTimeout);
            try
            {
                await connect(attempt,round.Token);
                round.Token.ThrowIfCancellationRequested();
                return;
            }
            catch(Exception ex) when(!token.IsCancellationRequested)
            {
                await rollback(ex);
                if(attempt==2)throw;
            }
            await Task.Delay(retryDelay,token);
        }
    }

    public static async Task WaitReadyAsync(Func<bool> ready,TimeSpan timeout,CancellationToken token)
    {
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(token);deadline.CancelAfter(timeout);
        try{while(!ready()){deadline.Token.ThrowIfCancellationRequested();await Task.Delay(200,deadline.Token);}}
        catch(OperationCanceledException)when(!token.IsCancellationRequested){throw new TimeoutException("Приложение ещё занято подготовкой соединения");}
        token.ThrowIfCancellationRequested();
    }
}
