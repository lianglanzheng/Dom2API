namespace Dom2API.Models;

/// <summary>单个上游账号运行时同步到的模型列表状态，不会写回手动配置的模型列表。</summary>
public sealed record UpstreamModelsState
{
    /// <summary>尚未获取或已关闭自动同步时的初始状态。</summary>
    public static UpstreamModelsState Empty { get; } = new();

    /// <summary>最近一次同步是否成功获取了上游模型列表。</summary>
    public bool IsSynced { get; init; }

    /// <summary>当前是否正在请求上游模型列表。</summary>
    public bool IsRefreshing { get; init; }

    /// <summary>同步成功的上游模型标识有序列表；未同步或失败时为 null。</summary>
    public IReadOnlyList<string>? ModelIds { get; init; }

    /// <summary>用于快速匹配的模型标识集合；未同步或失败时为 null。</summary>
    public IReadOnlySet<string>? ModelIdSet { get; init; }

    /// <summary>最近一次同步或失败说明。</summary>
    public string Status { get; init; } = "";

    /// <summary>最近一次同步成功的本地时间。</summary>
    public DateTimeOffset? UpdatedAt { get; init; }
}
