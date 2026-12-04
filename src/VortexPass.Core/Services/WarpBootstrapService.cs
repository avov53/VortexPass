using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using VortexPass.Core.Models;

namespace VortexPass.Core.Services;

public sealed record WarpBootstrapSnapshot(bool ProtectionWasRunning, DateTimeOffset StartedAt);

public sealed class WarpBootstrapService : IDisposable
{
    private const string ExpectedWinwsSha256 = "affb4f69d2ea302a7abccd5325d81826e140ddae014f1e070bc4a6c0dd555188";
    private const string ExpectedWinws2Sha256 = Winws2StrategyCatalog.EngineSha256;
    private readonly string? _baseDirectory;
    private readonly DpiProcessGuard _processGuard = new();
    private WarpBootstrapSnapshot? _snapshot;
    private Process? _process;

    public WarpBootstrapService(string? baseDirectory = null) => _baseDirectory = baseDirectory;

    public bool IsActive => _snapshot is not null;
    public int? ProcessId => _process is { HasExited: false } process ? process.Id : null;
    public WarpBootstrapSnapshot? Snapshot => _snapshot;

    public void Begin(bool protectionWasRunning)
    {
        _snapshot ??= new WarpBootstrapSnapshot(protectionWasRunning, DateTimeOffset.UtcNow);
    }

    public WarpBootstrapSnapshot? End()
    {
        var snapshot = _snapshot;
        _snapshot = null;
        return snapshot;
    }

    public async Task StartAsync(string arguments, bool protectionWasRunning, CancellationToken cancellationToken = default)
    {
        if (_process is { HasExited: false })
        {
            Begin(protectionWasRunning);
            return;
        }
        if (string.IsNullOrWhiteSpace(_baseDirectory))
            throw new InvalidOperationException("Не задан каталог компонентов WARP bootstrap.");

        var detectedEngine = DpiEngineRegistry.DetectEngine(arguments);
        var binDir = Path.Combine(_baseDirectory, "bin");
        var useV2 = detectedEngine == EngineKind.WinwsV2 || !File.Exists(Path.Combine(binDir, "winws.exe"));
        var executable = Path.Combine(binDir, useV2 ? "winws2.exe" : "winws.exe");

        var required = new List<string>
        {
            executable,
            Path.Combine(binDir, "WinDivert.dll"),
            Path.Combine(binDir, "WinDivert64.sys"),
            Path.Combine(binDir, "files", "list-warp.txt"),
            Path.Combine(binDir, "files", "quic_initial_www_google_com.bin"),
            Path.Combine(binDir, "files", "tls_clienthello_www_google_com.bin")
        };
        if (useV2)
        {
            required.Add(Path.Combine(binDir, "cygwin1.dll"));
            required.Add(Path.Combine(binDir, "lua", "zapret-lib.lua"));
            required.Add(Path.Combine(binDir, "lua", "zapret-antidpi.lua"));
            required.Add(Path.Combine(binDir, "lua", "blobs.lua"));
            required.Add(Path.Combine(binDir, "files", "wireguard_initiation.bin"));
        }
        var missing = required.FirstOrDefault(path => !File.Exists(path));
        if (missing is not null)
            throw new FileNotFoundException($"Не найден компонент WARP bootstrap: {Path.GetFileName(missing)}", missing);

        if (useV2)
            Winws2CommandValidator.ValidateOrThrow(arguments, binDir, checkFilesExist: true);

        string hash;
        await using (var executableStream = File.OpenRead(executable))
            hash = Convert.ToHexString(await SHA256.HashDataAsync(executableStream, cancellationToken)).ToLowerInvariant();
        var expectedHash = useV2 ? ExpectedWinws2Sha256 : ExpectedWinwsSha256;
        if (!hash.Equals(expectedHash, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"{Path.GetFileName(executable)} не прошёл проверку SHA-256 для WARP bootstrap.");

        if (arguments.StartsWith("--wf-raw=", StringComparison.Ordinal))
            await ValidateArgumentsAsync(executable, arguments, cancellationToken);

        var diagnostics = new ConcurrentQueue<string>();
        var startInfo = new ProcessStartInfo(executable, arguments)
        {
            WorkingDirectory = binDir,
            CreateNoWindow = true,
            UseShellExecute = false,
            WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.Environment["LC_ALL"] = "C.UTF-8";
        startInfo.Environment["LANG"] = "C.UTF-8";

        var process = new Process { StartInfo = startInfo };
        void Capture(string? line)
        {
            if (string.IsNullOrWhiteSpace(line)) return;
            diagnostics.Enqueue(line.Trim());
            while (diagnostics.Count > 20) diagnostics.TryDequeue(out _);
        }
        process.OutputDataReceived += (_, args) => Capture(args.Data);
        process.ErrorDataReceived += (_, args) => Capture(args.Data);
        if (!process.Start()) throw new InvalidOperationException("Windows не запустила отдельный WARP bootstrap.");
        _processGuard.TryAttach(process);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        try { await Task.Delay(400, cancellationToken); }
        catch
        {
            if (!process.HasExited) { process.Kill(entireProcessTree: true); await process.WaitForExitAsync(CancellationToken.None); }
            process.Dispose();
            throw;
        }
        if (process.HasExited)
        {
            try { process.WaitForExit(500); } catch { }
            var detail = diagnostics.IsEmpty ? string.Empty : $" Вывод/stderr: {string.Join(" | ", diagnostics)}";
            var code = process.ExitCode;
            process.Dispose();
            throw new InvalidOperationException($"WARP bootstrap ({Path.GetFileName(executable)}) завершился сразу после запуска (код {code}).{detail}");
        }
        _process = process;
        Begin(protectionWasRunning);
    }

    private static async Task ValidateArgumentsAsync(string executable, string arguments, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        var startInfo = new ProcessStartInfo(executable, "--dry-run " + arguments)
        {
            WorkingDirectory = Path.GetDirectoryName(executable)!,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        startInfo.Environment["LC_ALL"] = "C.UTF-8";
        startInfo.Environment["LANG"] = "C.UTF-8";
        using var process = Process.Start(startInfo)
            ?? throw new InvalidOperationException($"Не удалось запустить проверку параметров {Path.GetFileName(executable)}.");
        var output = process.StandardOutput.ReadToEndAsync(deadline.Token);
        var errors = process.StandardError.ReadToEndAsync(deadline.Token);
        try
        {
            await process.WaitForExitAsync(deadline.Token);
            await Task.WhenAll(output, errors);
            if (process.ExitCode != 0)
                throw new InvalidOperationException($"{Path.GetFileName(executable)} отклонил UDP-правило (код {process.ExitCode}): {errors.Result.Trim()}");
        }
        finally
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
            try { await Task.WhenAll(output, errors); } catch (OperationCanceledException) { }
        }
    }

    public async Task<WarpBootstrapSnapshot?> StopAsync()
    {
        var snapshot = End();
        var process = _process;
        _process = null;
        if (process is null) return snapshot;
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync();
            }
        }
        finally { process.Dispose(); }
        return snapshot;
    }

    public void Dispose()
    {
        var process = _process;
        _process = null;
        End();
        try
        {
            if (process is not null)
            {
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
                catch { }
                process.Dispose();
            }
        }
        finally
        {
            _processGuard.Dispose();
        }
    }
}
