using System.Text.RegularExpressions;

namespace Dom2API.Models;

/// <summary>一次服务运行的监听与调度配置。</summary>
public sealed class ProxySettings
{
    /// <summary>监听端口。</summary>
    public int Port { get; }
    /// <summary>响应健康阈值，同时作为追加账号的等待间隔和模型列表查询的完整响应超时。</summary>
    public TimeSpan TimeoutThreshold { get; }
    /// <summary>健康状态与延迟样本的保留时长。</summary>
    public TimeSpan Cooldown { get; }
    /// <summary>按界面顺序排列的账号快照。</summary>
    public IReadOnlyList<UpstreamSettings> Upstreams { get; }

    /// <summary>验证并创建运行配置。</summary>
    public ProxySettings(string port, string timeoutSeconds, string cooldownMinutes, IEnumerable<UpstreamAccount> accounts, bool requireEnabled = true)
    {
        if (!int.TryParse(port, out int number) || number is < 1 or > 65535)
            throw new ArgumentException("监听端口必须是 1 至 65535 之间的整数。");
        Port = number;
        TimeoutThreshold = ParseDuration(timeoutSeconds, "超时阈值（秒）", 1000);
        Cooldown = ParseDuration(cooldownMinutes, "冷却时长（分钟）", 60000);
        Upstreams = accounts.Select((account, index) => new UpstreamSettings(account, index + 1, number)).ToArray();
        if (Upstreams.Select(account => account.Id).Distinct().Count() != Upstreams.Count)
            throw new ArgumentException("上游账号标识不能重复。");
        if (requireEnabled && !Upstreams.Any(account => account.IsEnabled))
            throw new ArgumentException("请至少添加并启用一个上游账号。");
    }

    private static TimeSpan ParseDuration(string value, string name, double multiplier)
    {
        if (!double.TryParse(value, out double number) || !double.IsFinite(number)
            || number * multiplier < 1 || number * multiplier > int.MaxValue)
            throw new ArgumentException(name + "必须是大于零且不超过约 24 天的数值。");
        return TimeSpan.FromMilliseconds(number * multiplier);
    }
}

/// <summary>已验证的独立上游连接快照。</summary>
public sealed record UpstreamSettings
{
    private readonly Regex? modelFilter;
    private readonly HashSet<string>? specifiedModelSet;

    /// <summary>稳定账号标识。</summary>
    public string Id { get; }
    /// <summary>账号序号。</summary>
    public int Order { get; }
    /// <summary>显示名称。</summary>
    public string DisplayName { get; }
    /// <summary>是否参与调度。</summary>
    public bool IsEnabled { get; }
    /// <summary>上游基址。</summary>
    public Uri UpstreamBaseUri { get; }
    /// <summary>上游凭据。</summary>
    public string ApiKey { get; }
    /// <summary>已验证的 Socks5 代理地址；空值表示直连。</summary>
    public string? Proxy { get; }
    /// <summary>自动检测失败或关闭时使用的手动倍率。</summary>
    public decimal ManualRate { get; }
    /// <summary>是否优先自动检测倍率。</summary>
    public bool AutoDetectRate { get; }
    /// <summary>是否指定该账号支持的模型标识列表。</summary>
    public bool SpecifyModels { get; }
    /// <summary>指定模型时该账号支持的模型标识列表；未指定时为 null。</summary>
    public IReadOnlyList<string>? Models { get; }
    /// <summary>是否自动同步上游模型列表。</summary>
    public bool AutoSyncModels { get; }

    /// <summary>验证账号，检查回环地址和凭据换行。</summary>
    public UpstreamSettings(UpstreamAccount account, int order, int port)
    {
        if (string.IsNullOrWhiteSpace(account.Id)) throw new ArgumentException("账号标识不能为空。");
        if (!Uri.TryCreate(account.BaseUrl.Trim(), UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.UserInfo.Length > 0
            || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new ArgumentException("上游 API 基址必须是 HTTP 或 HTTPS 地址，且不能包含账号、查询参数或片段。");
        if (uri.IsLoopback && uri.Port == port)
            throw new ArgumentException("上游不能指向当前监听端口，以免形成转发循环。");
        if (account.ApiKey.Contains('\r') || account.ApiKey.Contains('\n'))
            throw new ArgumentException("API 密钥不能包含换行符。");
        Id = account.Id;
        Order = order;
        DisplayName = string.IsNullOrWhiteSpace(account.Name) ? $"账号{order}" : account.Name.Trim();
        IsEnabled = account.IsEnabled;
        UpstreamBaseUri = uri;
        ApiKey = account.ApiKey.Trim();
        Proxy = Socks5Proxy.Normalize(account.Proxy);
        if (account.ManualRate < 0) throw new ArgumentException("手动倍率必须是大于或等于零的数值。");
        ManualRate = account.ManualRate;
        AutoDetectRate = account.AutoDetectRate;
        SpecifyModels = account.SpecifyModels;
        AutoSyncModels = account.AutoSyncModels;
        if (SpecifyModels)
        {
            string[] normalized = NormalizeModels(account.Models, DisplayName);
            Models = normalized;
            specifiedModelSet = new HashSet<string>(normalized, StringComparer.Ordinal);
        }
        else if (account.Models is not null)
            throw new ArgumentException($"账号“{DisplayName}”未启用指定模型时，模型列表必须为 null。");
        if (!string.IsNullOrWhiteSpace(account.ModelFilter))
        {
            try
            {
                modelFilter = new Regex(account.ModelFilter, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));
            }
            catch (ArgumentException exception)
            {
                throw new ArgumentException($"账号“{DisplayName}”的模型过滤正则表达式无效：{exception.Message}", exception);
            }
        }
    }

    /// <summary>规范化指定的模型标识列表，去重并保持顺序。</summary>
    internal static string[] NormalizeModels(IEnumerable<string>? models, string displayName)
    {
        if (models is null) throw new ArgumentException($"账号“{displayName}”启用指定模型时，必须提供模型列表。");
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in models)
        {
            if (string.IsNullOrWhiteSpace(item))
                throw new ArgumentException($"账号“{displayName}”的模型列表中不能包含空白模型标识。");
            string trimmed = item.Trim();
            if (seen.Add(trimmed)) list.Add(trimmed);
        }
        return list.ToArray();
    }

    /// <summary>仅检查模型过滤正则表达式；无正则或未指定模型时放行，匹配超时视为不匹配。</summary>
    public bool MatchesModelFilter(string? model)
    {
        if (modelFilter is null || model is null) return true;
        try { return modelFilter.IsMatch(model); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>综合正则过滤与生效的模型列表；开启自动同步且已获取上游列表时以上游结果为过滤条件。</summary>
    public bool MatchesModel(string? model, IReadOnlySet<string>? syncedModels = null)
    {
        if (model is null) return true;
        if (!MatchesModelFilter(model)) return false;
        if (AutoSyncModels && syncedModels is not null) return syncedModels.Contains(model);
        if (specifiedModelSet is not null) return specifiedModelSet.Contains(model);
        return true;
    }
}
