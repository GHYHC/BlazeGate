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
        Month = 2
    }

    /// <summary>
    /// 服务指标查询条件
    /// </summary>
    public class MetricQuery
    {
        /// <summary>请求路径，为空表示全部</summary>
        public string? Path { get; set; }

        /// <summary>网关节点，为空表示全部</summary>
        public string? NodeId { get; set; }

        public MetricDimension Dimension { get; set; } = MetricDimension.Day;

        /// <summary>基准日期（本地时间），为空表示当前</summary>
        public DateTime? Anchor { get; set; }

        /// <summary>错误率是否包含 4xx</summary>
        public bool IncludeClientErrors { get; set; }
    }
}
