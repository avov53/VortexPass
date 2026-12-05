namespace VortexPass.Core.Services;

public static class NetworkCleanup
{
    public static async Task<List<string>> RunAsync(params (string Name, Func<Task> Restore)[] steps)
    {
        var failures=new List<string>();
        foreach(var step in steps)
        {
            try { await step.Restore(); }
            catch(Exception ex){failures.Add($"Восстановление {step.Name}: {ex.Message}");}
        }
        return failures;
    }
}
