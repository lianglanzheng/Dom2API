using System.ComponentModel;
using System.Runtime.CompilerServices;
using Dom2API.Models;
using Dom2API.Services;

namespace Dom2API.ViewModels;

/// <summary>单个账号的可观察界面状态，密钥只在编辑窗口中显示为密码。</summary>
internal sealed class UpstreamAccountViewModel(UpstreamAccount account) : INotifyPropertyChanged
{
    private int order;
    private int accountCount;
    private UpstreamHealth health = new(UpstreamHealthStatus.Normal, 0, 0, 0);
    private UpstreamBillingState billing = UpstreamBillingState.Empty;
    private UpstreamModelsState models = UpstreamModelsState.Empty;
    private (int Successful, int Failed, int Total, long Input, long Output, long Tokens) statistics;
    public event PropertyChangedEventHandler? PropertyChanged;
    public UpstreamAccount Account { get; private set; } = account;
    public int Order
    {
        get => order;
        set { if (order == value) return; order = value; Notify(); Notify(nameof(DisplayName)); Notify(nameof(CanMoveUp)); Notify(nameof(CanMoveDown)); }
    }
    public bool CanMoveUp => Order > 1;
    public bool CanMoveDown => Order < accountCount;
    public void UpdatePosition(int position, int count)
    {
        accountCount = count;
        Order = position;
        Notify(nameof(CanMoveDown));
    }
    public string DisplayName => string.IsNullOrWhiteSpace(Account.Name) ? $"账号{Order}" : Account.Name;
    public string BaseUrl => Account.BaseUrl;
    public string ModelFilterText => BuildModelFilterText();
    public string ModelFilterToolTip => BuildModelFilterToolTip();
    public bool IsEnabled => Account.IsEnabled;
    private UpstreamBillingState DisplayBilling => Account.AutoDetectRate ? billing : UpstreamBillingState.Manual(Account.ManualRate);
    public string RateText => DisplayBilling.RateText;
    public string BillingDetails => string.Join("\n", new[] { DisplayBilling.Status, DisplayBilling.Details }.Where(value => value.Length > 0));
    public bool CanRefresh => (Account.AutoDetectRate && !billing.IsRefreshing)
        || (Account.AutoSyncModels && !models.IsRefreshing);
    public string RefreshToolTip => (Account.AutoDetectRate, Account.AutoSyncModels) switch
    {
        (true, true) => "刷新上游倍率声明与模型列表",
        (true, false) => "刷新上游倍率声明",
        (false, true) => "刷新上游模型列表",
        _ => "自动检测倍率与自动同步模型列表均已关闭"
    };
    public string HealthText => health.Status switch
    {
        UpstreamHealthStatus.Error => "错误",
        UpstreamHealthStatus.Degraded => "不佳",
        _ => "正常"
    };
    public bool IsUnhealthy => health.IsUnhealthy;
    public bool HasError => health.Status == UpstreamHealthStatus.Error;
    public string? HealthToolTip => HasError ? $"错误原因：{health.ErrorReason}"
        : health.HealthLevel is { } level ? $"健康等级：{level:0}" : null;
    public int ActiveConnections => health.ActiveConnections;
    public string ResponseDurationText => $"{health.ResponseMilliseconds / 1000:N1} s";
    public string ResponseText => $"当前响应：{ResponseDurationText}（进行中取最大响应耗时；空闲时取周期内最近结束连接的最后响应间隔）";
    public int SuccessfulRequests => statistics.Successful;
    public int FailedRequests => statistics.Failed;
    public int TotalRequests => statistics.Total;
    public long InputTokens => statistics.Input;
    public long OutputTokens => statistics.Output;
    public long TotalTokens => statistics.Tokens;

    /// <summary>按账号请求快照汇总，统计口径与服务页总统计一致。</summary>
    public void UpdateStatistics(IEnumerable<CaptureRecord> requests)
    {
        var updated = (Successful: 0, Failed: 0, Total: 0, Input: 0L, Output: 0L, Tokens: 0L);
        foreach (var request in requests)
        {
            updated.Total++;
            if (request.IsSuccess) updated.Successful++;
            if (request.IsCompleted && request.IsFailure) updated.Failed++;
            updated.Input += request.Usage?.InputTokenCount ?? 0;
            updated.Output += request.Usage?.OutputTokenCount ?? 0;
            updated.Tokens += request.Usage?.TotalTokenCount ?? 0;
        }
        if (statistics == updated) return;
        statistics = updated;
        Notify(nameof(SuccessfulRequests));
        Notify(nameof(FailedRequests));
        Notify(nameof(TotalRequests));
        Notify(nameof(InputTokens));
        Notify(nameof(OutputTokens));
        Notify(nameof(TotalTokens));
    }

    public void Replace(UpstreamAccount value)
    {
        Account = value;
        Notify(nameof(Account));
        Notify(nameof(DisplayName));
        Notify(nameof(BaseUrl));
        Notify(nameof(ModelFilterText));
        Notify(nameof(ModelFilterToolTip));
        Notify(nameof(IsEnabled));
        Notify(nameof(RateText));
        Notify(nameof(BillingDetails));
        Notify(nameof(CanRefresh));
        Notify(nameof(RefreshToolTip));
    }

    public void Update(UpstreamHealth newHealth, UpstreamBillingState newBilling, UpstreamModelsState newModels)
    {
        if (health != newHealth)
        {
            bool changedHealth = health.Status != newHealth.Status;
            bool changedCount = health.ActiveConnections != newHealth.ActiveConnections;
            string previousText = ResponseText;
            string? previousToolTip = HealthToolTip;
            health = newHealth;
            if (previousToolTip != HealthToolTip) Notify(nameof(HealthToolTip));
            if (changedHealth) { Notify(nameof(HealthText)); Notify(nameof(IsUnhealthy)); Notify(nameof(HasError)); }
            if (changedCount) Notify(nameof(ActiveConnections));
            if (previousText != ResponseText)
            {
                Notify(nameof(ResponseText));
                Notify(nameof(ResponseDurationText));
            }
        }
        if (billing != newBilling)
        {
            billing = newBilling;
            Notify(nameof(RateText));
            Notify(nameof(BillingDetails));
            Notify(nameof(CanRefresh));
        }
        if (models != newModels)
        {
            models = newModels;
            Notify(nameof(ModelFilterText));
            Notify(nameof(ModelFilterToolTip));
            Notify(nameof(CanRefresh));
        }
    }

    private string BuildModelFilterText()
    {
        string listText;
        if (Account.AutoSyncModels && models.IsSynced)
            listText = $"上游模型：{models.ModelIds!.Count} 个";
        else if (Account.SpecifyModels)
            listText = $"指定模型：{Account.Models?.Count ?? 0} 个" + (Account.AutoSyncModels && models.IsRefreshing ? "（同步中…）" : "");
        else if (Account.AutoSyncModels)
            listText = models.IsRefreshing ? "上游模型：同步中…" : "模型：自动同步";
        else
            listText = string.IsNullOrWhiteSpace(Account.ModelFilter) ? "模型：不限" : "";

        if (string.IsNullOrWhiteSpace(Account.ModelFilter)) return listText;
        return string.IsNullOrEmpty(listText) ? $"模型正则：{Account.ModelFilter}" : $"{listText} · 正则：{Account.ModelFilter}";
    }

    private string BuildModelFilterToolTip()
    {
        var lines = new List<string>();
        if (Account.AutoSyncModels)
        {
            if (models.IsSynced)
            {
                string updated = models.UpdatedAt is { } at ? $"（更新于 {at:HH:mm:ss}）" : "";
                lines.Add($"自动同步上游模型：已同步 {models.ModelIds!.Count} 个{updated}");
                if (models.ModelIds.Count > 0) lines.Add("上游列表：" + FormatModelPreview(models.ModelIds));
            }
            else if (models.IsRefreshing)
                lines.Add("自动同步上游模型：正在同步…");
            else if (!string.IsNullOrWhiteSpace(models.Status))
                lines.Add($"自动同步上游模型：{models.Status}" + (Account.SpecifyModels ? "（已回退到指定模型列表）" : ""));
            else
                lines.Add("自动同步上游模型：已开启（等待同步）");
        }
        else
            lines.Add("自动同步上游模型：已关闭");

        if (Account.SpecifyModels)
        {
            int count = Account.Models?.Count ?? 0;
            lines.Add(count > 0 ? $"指定模型（{count} 个）：{FormatModelPreview(Account.Models!)}" : "指定模型：已开启（列表为空）");
        }
        else
            lines.Add("指定模型：未开启");

        if (!string.IsNullOrWhiteSpace(Account.ModelFilter))
            lines.Add($"模型正则：{Account.ModelFilter}");
        return string.Join("\n", lines);
    }

    private static string FormatModelPreview(IReadOnlyList<string> modelIds)
    {
        const int limit = 12;
        string preview = string.Join(", ", modelIds.Take(limit));
        return modelIds.Count > limit ? $"{preview} …等 {modelIds.Count} 个" : preview;
    }

    private void Notify([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
