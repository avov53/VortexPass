using System.IO;
using VortexPass.Core.Services;

namespace VortexPass.App;
public partial class MainWindow
{
    private bool _warpRouteConfirmed;
    private WarpTransportVariant? _activeWarpVariant;
    private WarpAttemptObservation? _activeWarpObservation;
    private string _warpBootstrapMode="default";
    private string? _advisorWarpProofKey;
    private bool _warpEndpointOverrideAvailable;
    private async Task ApplyWarpGuiPolicyAsync(CancellationToken token=default)
    {
        using var operation=CancellationTokenSource.CreateLinkedTokenSource(token,_lifetime.Token);token=operation.Token;
        if(!_settings.Warp.SuppressGui)return;
        var found=await _warpService.GetStatusAsync(token);
        if(found.AppPath is null)return;
        await _warpService.ValidateConsumerAsync(token);
        var entries=WarpGuiPolicy.Read(found.AppPath);
        foreach(var entry in entries)
            if(!_settings.Warp.GuiStartupBackup.Any(e=>e.Hive==entry.Hive&&e.View==entry.View))_settings.Warp.GuiStartupBackup.Add(entry);
        await _settingsStore.SaveAsync(_settings,token);
        WarpGuiPolicy.Disable(entries);
        WarpGuiPolicy.CloseWindows(found.AppPath);
    }
    private async Task RestoreWarpGuiStartupAsync()
    {
        if(_warpTransitioning||_advisorRunning)return;
        await _warpService.ValidateConsumerAsync(_lifetime.Token);
        var executable=_warpService.Detect().AppPath??throw new IOException("Интерфейс Cloudflare не установлен");
        WarpGuiPolicy.Restore(_settings.Warp.GuiStartupBackup,executable);
        _settings.Warp.SuppressGui=false;
        await _settingsStore.SaveAsync(_settings,_lifetime.Token);
        await PublishWarpStatusAsync();
    }
    private string WarpProofNetworkKey(string? version)=>WarpPreflight.CacheKey(_settings,version);
    private IReadOnlyList<WarpTransportVariant> CurrentWarpCandidates()
    {
        var mode = GetEffectiveWarpRoutingMode();
        var proxy = mode is "smart" or "proxy";
        if ((proxy || mode == "full") && WarpTransportPolicy.IsAutomatic(_settings.Warp))
            return WarpAdaptiveSearch.Routes(proxy, _warpEndpointOverrideAvailable);
        return proxy ? WarpPreflight.Candidates(_settings.Warp) : [WarpTransportPolicy.Resolve(_settings.Warp)];
    }
    private string WarpClientVersionKey()
    {
        var cli=_warpService.Detect().CliPath;
        try{return cli is null?"absent":System.Diagnostics.FileVersionInfo.GetVersionInfo(cli).FileVersion??"unknown";}
        catch(Exception ex)when(ex is IOException or System.ComponentModel.Win32Exception){return "unknown";}
    }
    private async Task RestoreStandaloneWarpEndpointAsync(CancellationToken token)
    {
        if (_connectionOriginalWarp is not null || _settings.PendingConnectionWarpRestore?.Configuration is not { CanRestoreEndpoint: true } native)
            return;
        await _warpService.RestoreEndpointOverrideAsync(native, token);
        _settings.PendingConnectionWarpRestore = null;
        _warpBootstrapMode = "default";
    }

    private async Task<WarpStatus> ConnectAdaptiveWarpAsync(bool proxy, CancellationToken token)
    {
        using var total = CancellationTokenSource.CreateLinkedTokenSource(token);
        total.CancelAfter(TimeSpan.FromSeconds(WarpAdaptiveSearch.BudgetSeconds));
        var before = await _warpService.GetStatusAsync(total.Token);
        await LogToUiAsync("info", $"WARP: клиент={before.Version ?? "не определён"}, служба={before.ServiceRunning}, регистрация={before.Registered}");
        if (!before.Registered)
        {
            await LogToUiAsync("warn", $"WARP: {WarpTrialStage.Registration}/{WarpTrialFailure.Rejected}. Клиент не подтвердил регистрацию.");
            throw new WarpProxyUnavailableException("Регистрация WARP отсутствует. Подготовьте официальный клиент во вкладке WARP.");
        }

        var automatic = WarpTransportPolicy.IsAutomatic(_settings.Warp);
        var native = await _warpService.CaptureNativeConfigurationAsync(total.Token);
        _warpEndpointOverrideAvailable = native.CanRestoreEndpoint;
        var routes = automatic ? WarpAdaptiveSearch.Routes(proxy, native.CanRestoreEndpoint) :
            proxy ? WarpPreflight.Candidates(_settings.Warp) : [WarpTransportPolicy.Resolve(_settings.Warp)];
        if (routes.Count == 0)
            throw new WarpProxyUnavailableException("Для выборочного WARP выберите «Авто» или MASQUE HTTP/3.");

        var previousMode = _warpBootstrapMode;
        var previousCompatibility = _warpTelegramCompatibilityActive;
        var previousVariant = _activeWarpVariant;
        var previousObservation = _activeWarpObservation;
        var previousProof = _warpRouteConfirmed;
        var bootstrapWasActive = _warpBootstrap.IsActive && _warpBootstrap.ProcessId is not null;
        var wasConnected = before.State == WarpConnectionState.Connected;
        var pending = _settings.PendingConnectionWarpRestore;
        var ownsSnapshot = pending is null;
        if (ownsSnapshot)
        {
            var snapshot = System.Text.Json.JsonSerializer.Deserialize<VortexPass.Core.Models.WarpSettings>(System.Text.Json.JsonSerializer.Serialize(_settings.Warp))!;
            _settings.PendingConnectionWarpRestore = new(snapshot, wasConnected, native, previousMode);
            if (!_warpSettingsTransactionActive) await _settingsStore.SaveAsync(_settings, total.Token);
        }

        _warpRouteConfirmed = false;
        _activeWarpObservation = null;
        var network = WarpService.GetNetworkFingerprint();
        var key = WarpProofNetworkKey(before.Version) + (proxy ? "|adaptive-proxy-v1" : "|adaptive-full-v1");
        var cached = automatic ? WarpAdaptiveSearch.FindCached(_settings.Warp.VerifiedVariants, key, routes) : null;
        await LogToUiAsync("info", $"WARP: режим={(proxy ? "выборочный" : "системный")}, ИИ={automatic}, ручной endpoint={native.CanRestoreEndpoint}, узлов={routes.Count}");
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var endpointChanged = false;
        var routingTouched = false;
        var feedbackHistory = new List<WarpTrialFeedback>();
        WarpAttemptObservation? confirmedObservation = null;
        var modelBudget = TimeSpan.FromSeconds(36);

        async Task<WarpTransportVariant?> Propose(IReadOnlyList<WarpTrialFeedback> feedback, CancellationToken cancellationToken)
        {
            if (modelBudget <= TimeSpan.Zero) return null;
            var inference = System.Diagnostics.Stopwatch.StartNew();
            using var modelTime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            modelTime.CancelAfter(TimeSpan.FromSeconds(Math.Min(25, modelBudget.TotalSeconds)));
            try
            {
                var result = await _localStrategyModel.ProposeWarpAsync(routes, feedback, modelTime.Token);
                if (feedback.Any(prior => prior.Variant == result))
                {
                    await LogToUiAsync("info", "WARP: Qwen повторила измеренный вариант. Берём следующий вариант каталога.");
                    return null;
                }
                await LogToUiAsync("info", "WARP: Qwen предложила вариант по результатам " + feedback.Count + " попыток");
                return result;
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is OperationCanceledException or IOException or TimeoutException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException or System.ComponentModel.Win32Exception)
            {
                await LogToUiAsync("warn", $"WARP: ответ Qwen отклонён или недоступен ({ex.GetType().Name}). Берём следующий вариант каталога.");
                return null;
            }
            finally { modelBudget -= inference.Elapsed; }
        }

        async Task<WarpTrialFeedback?> TryRoute(WarpTransportVariant candidate, int number, CancellationToken deadline)
        {
            if (network != WarpService.GetNetworkFingerprint()) throw new IOException("Сеть изменилась во время подбора WARP.");
            var endpoint = candidate.Endpoint?.Authority ?? native.EndpointOverride ?? "авто Cloudflare";
            var args = WarpPreflight.RequiresBootstrap(candidate.Bootstrap) ? WinwsProfileComposer.ComposeWarpBootstrap(candidate.Bootstrap) : null;
            var stage = WarpTrialStage.Configuration;
            var started = DateTimeOffset.UtcNow;
            await LogToUiAsync("info", $"WARP {number}: {candidate.Protocol}/{candidate.Masque}, endpoint={endpoint}, winws={args ?? "выключен"}");
            async Task Report(WarpTrialStage value)
            {
                stage = value;
                var remaining = Math.Max(0, WarpAdaptiveSearch.BudgetSeconds - (int)watch.Elapsed.TotalSeconds);
                var caption = value switch
                {
                    WarpTrialStage.Winws => "Запуск UDP-правила",
                    WarpTrialStage.Endpoint => "Подготовка узла Cloudflare",
                    WarpTrialStage.Handshake => "Установление туннеля",
                    WarpTrialStage.Socks5 => "Проверка трафика через прокси",
                    WarpTrialStage.Https => "Проверка трафика через туннель",
                    _ => "Настройка клиента WARP"
                };
                await PostUiAsync(new { type = "warp.preflight", stage = value.ToString(), attempt = number,
                    total = automatic ? WarpAdaptiveSearch.MaxAttempts : 1, remainingSeconds = remaining,
                    message = $"WARP · {candidate.Protocol}/{candidate.Masque} · {endpoint} · {caption}" });
            }
            try
            {
                var stopped = await _warpService.SetConnectedAsync(false, deadline);
                if (stopped.State != WarpConnectionState.Disconnected)
                    throw new IOException("Предыдущее подключение WARP не остановилось: " + stopped.Detail);
                await _warpBootstrap.StopAsync();
                _warpBootstrapMode = candidate.Bootstrap;
                await Report(WarpTrialStage.Configuration);
                await _warpService.ApplyConfigurationAsync(new(proxy ? "proxy" : "full", candidate.Protocol,
                    candidate.Masque, proxy ? "system" : _settings.Warp.DnsMode, _settings.Warp.ProxyPort),
                    false, deadline, rollbackOnError: false);
                await Report(WarpTrialStage.Endpoint);
                if (candidate.Endpoint is { } requested)
                {
                    endpointChanged = true;
                    await _warpService.SetCatalogEndpointAsync(requested, deadline);
                }
                else if (endpointChanged)
                    await _warpService.RestoreEndpointOverrideAsync(native, deadline);

                if (args is not null)
                {
                    await Report(WarpTrialStage.Winws);
                    await _warpBootstrap.StartAsync(args, _protectionRequested, deadline);
                }

                await Report(WarpTrialStage.Handshake);
                _warpStatus = await _warpService.SetConnectedAsync(true, deadline);
                if (args is not null && _warpBootstrap.ProcessId is null)
                {
                    stage = WarpTrialStage.Winws;
                    throw new IOException("Экземпляр winws для WARP завершился во время подключения.");
                }
                if (_warpStatus.State != WarpConnectionState.Connected) throw new IOException(_warpStatus.Detail);

                await Report(proxy ? WarpTrialStage.Socks5 : WarpTrialStage.Https);
                var proofUri = proxy ? new Uri($"socks5://127.0.0.1:{_settings.Warp.ProxyPort}") : null;
                using (var proof = CancellationTokenSource.CreateLinkedTokenSource(deadline))
                {
                    proof.CancelAfter(TimeSpan.FromSeconds(5));
                    if (!await _warpService.ConfirmTunnelRouteAsync(proofUri, proof.Token))
                        throw new IOException("Cloudflare не подтвердил warp=on через проверяемый маршрут.");
                }

                confirmedObservation = await WarpAttemptObservation.ReadAsync(started, total.Token);
            }
            catch (Exception ex) when (!total.IsCancellationRequested &&
                ex is OperationCanceledException or TimeoutException or IOException or InvalidOperationException or System.Net.Http.HttpRequestException or System.ComponentModel.Win32Exception)
            {
                if (args is not null && stage == WarpTrialStage.Handshake && _warpBootstrap.ProcessId is null)
                    stage = WarpTrialStage.Winws;
                if (stage == WarpTrialStage.Socks5 && ex is System.Net.Http.HttpRequestException
                    { HttpRequestError: System.Net.Http.HttpRequestError.SecureConnectionError or
                        System.Net.Http.HttpRequestError.HttpProtocolError or System.Net.Http.HttpRequestError.InvalidResponse })
                    stage = WarpTrialStage.Https;
                var failure = stage == WarpTrialStage.Winws ? WarpTrialFailure.ProcessExited :
                    ex is OperationCanceledException or TimeoutException ? WarpTrialFailure.Timeout :
                    stage is WarpTrialStage.Configuration or WarpTrialStage.Endpoint ? WarpTrialFailure.Rejected : WarpTrialFailure.CheckFailed;
                var detail = ex is OperationCanceledException ? "Истекло время этапа" : WarpService.DescribePreparationError(ex);
                var observed = await WarpAttemptObservation.ReadAsync(started, total.Token);
                var result = new WarpTrialFeedback(candidate, stage, failure, detail, observed.Endpoints, observed.Transport);
                feedbackHistory.Add(result);
                await LogToUiAsync("warn", $"WARP {number}: {stage}/{failure}, endpoint={endpoint}. {detail}. {observed.Summary}");
                return result;
            }
            if (network != WarpService.GetNetworkFingerprint()) throw new IOException("Сеть изменилась во время проверки WARP.");
            return null;
        }

        WarpTransportVariant? selected = null;
        var restored = false;
        var previousAppliedRouting = _warpAppliedRoutingMode;
        var previousVariants = _settings.Warp.VerifiedVariants.ToList();
        var previousAdvisorProof = _advisorWarpProofKey;
        try
        {
            await WarpSettingsTransaction.ExecuteAsync(async operation =>
            {
                using var trials = CancellationTokenSource.CreateLinkedTokenSource(operation);
                trials.CancelAfter(TimeSpan.FromSeconds(WarpAdaptiveSearch.BudgetSeconds - 9));
                var variant = automatic
                    ? await WarpAdaptiveSearch.RunAsync(routes, cached, Propose, TryRoute, trials.Token)
                    : await WarpPreflight.RunAsync(routes, async (v, n, ct) => await TryRoute(v, n, ct) is null, operation);
                _activeWarpVariant = variant;
                _activeWarpObservation = confirmedObservation;
                _warpRouteConfirmed = true;
                _warpAppliedRoutingMode = proxy ? "proxy" : "full";

                routingTouched = true;
                await SetWarpBootstrapAsync(true, operation, telegramCompatibility: ShouldUseWarpForTelegram());
                await ApplyWarpRoutingAsync(operation);
                if (proxy && _settings.Profiles.TelegramWeb && _settings.TelegramWebRoute == "warpProxy")
                {
                    var telegram = await CheckTelegramWarpHealthAsync(operation);
                    await LogToUiAsync(telegram.ContentConfirmed == true ? "ok" : "warn", telegram.Detail);
                }
                if (network != WarpService.GetNetworkFingerprint())
                    throw new IOException("Сеть изменилась перед сохранением маршрута WARP.");

                var verified = new WarpVerifiedVariant(key, variant, DateTimeOffset.UtcNow, confirmedObservation?.Transport ?? "unknown");
                _settings.Warp.VerifiedVariants.RemoveAll(v => v.NetworkDnsClientKey == key);
                _settings.Warp.VerifiedVariants.Add(verified);
                if (_settings.Warp.VerifiedVariants.Count > 20) _settings.Warp.VerifiedVariants.RemoveAt(0);
                if (_advisorRunning) _advisorWarpProofKey = verified.ProofKey;
                if (ownsSnapshot && !endpointChanged) _settings.PendingConnectionWarpRestore = null;
                selected = variant;
            }, operation => _warpSettingsTransactionActive ? Task.CompletedTask : _settingsStore.SaveAsync(_settings, operation),
            async recovery =>
            {
                if (routingTouched) await StopWarpRoutingAsync(recovery);
                var stopped = await _warpService.SetConnectedAsync(false, recovery);
                if (stopped.State != WarpConnectionState.Disconnected)
                    throw new IOException("Не подтверждено отключение тестового туннеля.");
                await _warpBootstrap.StopAsync();
                _warpBootstrapMode = previousMode;
                _warpTelegramCompatibilityActive = previousCompatibility;
                if (bootstrapWasActive)
                    await _warpBootstrap.StartAsync(WinwsProfileComposer.ComposeWarpBootstrap(previousMode), _protectionRequested, recovery);
                await _warpService.RestoreNativeConfigurationAsync(native, wasConnected, recovery);
                _warpStatus = await _warpService.GetStatusAsync(recovery);
                if (_warpStatus.State != (wasConnected ? WarpConnectionState.Connected : WarpConnectionState.Disconnected))
                    throw new IOException("Состояние клиента WARP после отката не совпало с исходным.");
                if (routingTouched && wasConnected) await ApplyWarpRoutingAsync(recovery);
                _activeWarpVariant = previousVariant;
                _activeWarpObservation = previousObservation;
                _warpRouteConfirmed = previousProof && wasConnected;
                _warpAppliedRoutingMode = previousAppliedRouting;
                _settings.Warp.VerifiedVariants = previousVariants;
                _advisorWarpProofKey = previousAdvisorProof;
                _settings.PendingConnectionWarpRestore = pending;
                if (!_warpSettingsTransactionActive) await _settingsStore.SaveAsync(_settings, recovery);
                restored = true;
            }, total.Token);
            await PostUiAsync(new { type = "warp.preflight", stage = "ready", message = "WARP: передача HTTPS подтверждена.", remainingSeconds = 0 });
            await LogToUiAsync("ok", $"WARP: принят {selected!.Protocol}/{selected.Masque} · {selected.Endpoint?.Authority ?? "авто Cloudflare"} · {confirmedObservation?.Summary}");
            return _warpStatus;
        }
        catch (Exception failure)
        {
            if (!restored) _warpRouteConfirmed = false;
            if (token.IsCancellationRequested) token.ThrowIfCancellationRequested();
            if (failure is AggregateException) await LogToUiAsync("error", failure.ToString());
            var detail = failure is OperationCanceledException
                ? $"Бюджет подбора WARP исчерпан. Последний этап: {feedbackHistory.LastOrDefault()?.Stage.ToString() ?? "подготовка"}."
                : WarpService.DescribePreparationError(failure);
            throw new WarpProxyUnavailableException(detail, failure) { NativeRouteRestored = restored && wasConnected };
        }
    }
}
