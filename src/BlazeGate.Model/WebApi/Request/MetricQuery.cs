namespace BlazeGate.Model.WebApi.Request
{
    /// <summary>
    /// 统计时间维度
    /// </summary>
    public enum MetricDimension
    {
        /// <summary>天（按小时展示）</summary>
        Day = 0,

        /// <summary>周（按天展示）</summary>
        Week = 1,

        /// <summary>月（按天展示）</summary>
        Month = 2,

        /// <summary>实时（最近 <see cref="MetricQuery.RealtimeWindowMinutes"/> 分钟，按分钟展示，忽略基准日期）</summary>
        Realtime = 3
    }

    /// <summary>
    /// 服务指标查询条件
    /// </summary>
    public class MetricQuery
    {
        /// <summary>
        /// 实时维度的时间窗口（分钟）。采集落库的最小粒度就是分钟桶，
        /// 因此实时视图只能以 1 分钟为桶，展示最近这段滚动窗口。
        /// </summary>
        public const int RealtimeWindowMinutes = 60;

        /// <summary>请求路径，为空表示全部</summary>
        public string? Path { get; set; }

        /// <summary>网关节点，为空表示全部</summary>
        public string? NodeId { get; set; }

        public MetricDimension Dimension { get; set; } = MetricDimension.Day;

        /// <summary>基准日期（本地时间），为空表示当前；<see cref="MetricDimension.Realtime"/> 时忽略</summary>
        public DateTime? Anchor { get; set; }

        /// <summary>错误率是否包含 4xx</summary>
        public bool IncludeClientErrors { get; set; }
    }
}
