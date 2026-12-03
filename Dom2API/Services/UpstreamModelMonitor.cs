using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using Dom2API.Models;

namespace Dom2API.Services;

/// <summary>在启用自动同步时查询上游模型列表并缓存结果，失败时不保留过时列表，且绝不修改账号手动指定的模型列表。</summary>
internal sealed class UpstreamModelMonitor : IAsyncDisposable
{
    private readonly HttpClient client;
    private readonly UpstreamSettings settings;
    private readonly Uri endpoint;
    private readonly string apiKey;
    private readonly TimeSpan interval;
    private readonly TimeSpan requestTimeout;
    private readonly CancellationTokenSource shutdown = new();
    private readonly CancellationToken stopToken;
    private readonly SemaphoreSlim refreshLock = new(1, 1);
    private volatile UpstreamModelsState state = UpstreamModelsState.Empty;
    private volatile bool endpointUnsupported;
    private long revision;
    private Task? runner;
    private CancellationTokenSource? automaticShutdown;

    /// <summary>创建账号级上游模型同步监视器；HTTP 客户端由宿主统一管理释放。</summary>
    public UpstreamModelMonitor(HttpClient client, UpstreamSettings settings,
        TimeSpan? interval = null, TimeSpan? requestTimeout = null)
    {
        this.client = client;
        this.settings = settings;
        apiKey = settings.ApiKey;
        endpoint = ProxyService.BuildTarget(settings.UpstreamBaseUri, "/v1/models");
        this.interval = interval ?? TimeSpan.FromMinutes(30);
        this.requestTimeout = requestTimeout ?? TimeSpan.FromSeconds(15);
        stopToken = shutdown.Token;
    }

    /// <summary>获取可跨线程读取的不可变同步快照。</summary>
    public UpstreamModelsState State => state;

    /// <summary>立即开始首次同步，不阻塞代理启动。</summary>
    public void Start()
    {
        if (!settings.AutoSyncModels || runner is not null || stopToken.IsCancellationRequested)
            return;

        automaticShutdown = CancellationTokenSource.CreateLinkedTokenSource(stopToken);
        runner = RunAsync(automaticShutdown.Token);
    }

    /// <summary>停止自动周期同步，保留已同步状态和手动刷新能力。</summary>
    public async Task StopAutomaticAsync()
    {
        if (automaticShutdown is null) return;

        await automaticShutdown.CancelAsync().ConfigureAwait(false);
        if (runner is not null) await runner.ConfigureAwait(false);

        automaticShutdown.Dispose();
        automaticShutdown = null;
        runner = null;
    }

    /// <summary>将下游实时查询 /v1/models 得到的上游结果写回运行时缓存，不修改账号手动列表。</summary>
    public void ApplySyncedModels(IEnumerable<string> modelIds)
    {
        if (!settings.AutoSyncModels || stopToken.IsCancellationRequested) return;
        Interlocked.Increment(ref revision);
        endpointUnsupported = false;
        state = CreateSyncedState(modelIds);
    }

    /// <summary>实时查询上游模型列表失败时清除可能过时的缓存，使调度与列表返回回退到本地配置。</summary>
    public void ReportSyncFailure(string reason)
    {
        if (!settings.AutoSyncModels || stopToken.IsCancellationRequested) return;
        Interlocked.Increment(ref revision);
        state = new UpstreamModelsState
        {
            IsSynced = false,
            Status = string.IsNullOrWhiteSpace(reason) ? "上游模型列表同步失败" : reason
        };
    }

    private async Task RunAsync(CancellationToken automaticToken)
    {
        try
        {
            await RefreshAsync(automaticToken).ConfigureAwait(false);
            using var timer = new PeriodicTimer(interval);
            while (await timer.WaitForNextTickAsync(automaticToken).ConfigureAwait(false))
            {
                if (!endpointUnsupported)
                    await RefreshAsync(automaticToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (automaticToken.IsCancellationRequested)
        {
            // 服务停止或账号禁用时结束定时器。
        }
    }

    /// <summary>手动或定时同步上游模型列表，合并并发触发；失败时不保留过时列表。</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (!settings.AutoSyncModels || stopToken.IsCancellationRequested
            || !await refreshLock.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        var previous = state;
        long startRevision = Interlocked.Read(ref revision);
        try
        {
            if (stopToken.IsCancellationRequested || cancellationToken.IsCancellationRequested)
                return;

            state = previous with { IsRefreshing = true, Status = "正在同步上游模型列表…" };
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(stopToken, cancellationToken);
            var (success, modelIds, error, unsupported) = await QueryAsync(cancellation.Token).ConfigureAwait(false);
            cancellation.Token.ThrowIfCancellationRequested();
            if (Interlocked.Read(ref revision) != startRevision)
                return;

            endpointUnsupported = unsupported;
            state = success
                ? CreateSyncedState(modelIds!)
                : new UpstreamModelsState { IsSynced = false, Status = error ?? "上游模型列表同步失败" };
        }
        catch (OperationCanceledException) when (stopToken.IsCancellationRequested || cancellationToken.IsCancellationRequested)
        {
            if (Interlocked.Read(ref revision) == startRevision)
                state = previous;
        }
        finally
        {
            refreshLock.Release();
        }
    }

    private async Task<(bool Success, string[]? ModelIds, string? Error, bool Unsupported)> QueryAsync(CancellationToken token)
    {
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(requestTimeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            if (apiKey.Length > 0)
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotImplemented)
                return (false, null, $"上游不支持模型列表查询（HTTP {(int)response.StatusCode}）", true);
            if (!response.IsSuccessStatusCode)
            {
                string error = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                    ? $"同步失败：认证或权限不足（HTTP {(int)response.StatusCode}）"
                    : $"同步失败：HTTP {(int)response.StatusCode}";
                return (false, null, error, false);
            }

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
            using var document = await JsonDocument.ParseAsync(stream, cancellationToken: timeout.Token).ConfigureAwait(false);
            if (document.RootElement.ValueKind != JsonValueKind.Object
                || !document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
                return (false, null, "上游模型列表缺少 data 数组", false);

            var ids = data.EnumerateArray()
                .Where(model => model.ValueKind == JsonValueKind.Object
                    && model.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(id.GetString()))
                .Select(model => model.GetProperty("id").GetString()!)
                .ToArray();
            return (true, ids, null, false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return (false, null, $"上游模型列表同步超时（{requestTimeout.TotalSeconds:g} 秒）", false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or JsonException or NotSupportedException)
        {
            return (false, null, "上游模型列表同步失败：" + exception.Message, false);
        }
    }

    private static UpstreamModelsState CreateSyncedState(IEnumerable<string> modelIds)
    {
        var list = new List<string>();
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in modelIds)
        {
            if (!string.IsNullOrWhiteSpace(id) && set.Add(id)) list.Add(id);
        }
        return new UpstreamModelsState
        {
            IsSynced = true,
            ModelIds = list.ToArray(),
            ModelIdSet = set,
            UpdatedAt = DateTimeOffset.Now
        };
    }

    /// <summary>取消在途同步并释放状态。</summary>
    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync().ConfigureAwait(false);
        await StopAutomaticAsync().ConfigureAwait(false);

        await refreshLock.WaitAsync().ConfigureAwait(false);
        state = UpstreamModelsState.Empty;
        refreshLock.Release();
        shutdown.Dispose();
    }
}
