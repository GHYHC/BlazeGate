namespace BlazeGate.Model.WebApi.Response
{
    /// <summary>
    /// 指标相关的固定约定。
    /// </summary>
    public static class MetricNames
    {
        /// <summary>
        /// 客户端 IP 维度的“其他”行。IP 数量超过内存上限后，新 IP 的请求不再单独建桶，
        /// 全部累加到这一行，保证“各 IP 之和 + 其他”仍等于请求总数。
        /// </summary>
        public const string OtherClientIp = "*";
    }

    /// <summary>
    /// 单个时间点的指标
    /// </summary>
    public class MetricPoint
    {
        /// <summary>时间点（本地时间）</summary>
        public DateTime Time { get; set; }

        /// <summary>请求数</summary>
        public long Requests { get; set; }

        /// <summary>该时间桶内的平均每秒请求数（桶尚未走完时按已过去的时间折算）</summary>
        public double Rps { get; set; }

        /// <summary>平均响应时延（毫秒）</summary>
        public double AvgMs { get; set; }

        /// <summary>P95 响应时延（毫秒，由时延直方图估算，桶内线性插值）</summary>
        public double P95Ms { get; set; }

        /// <summary>错误率（0~1）</summary>
        public double ErrorRate { get; set; }
    }

    /// <summary>
    /// 汇总指标
    /// </summary>
    public class MetricOverview
    {
        /// <summary>请求总数</summary>
        public long Requests { get; set; }

        /// <summary>平均每秒请求数（按首个到最后一个有请求的时间桶计算，无请求的时段不计入；末桶仍在累计时只算到当前时刻）</summary>
        public double Rps { get; set; }

        /// <summary>峰值每秒请求数（各已完成时间桶平均值的最大值，当前仍在累计的桶不计入）</summary>
        public double PeakRps { get; set; }

        /// <summary>平均响应时延（毫秒）</summary>
        public double AvgMs { get; set; }

        /// <summary>P95 响应时延（毫秒，由时延直方图估算，桶内线性插值）</summary>
        public double P95Ms { get; set; }

        /// <summary>4xx 错误数</summary>
        public long ClientErrors { get; set; }

        /// <summary>5xx 错误数</summary>
        public long ServerErrors { get; set; }

        /// <summary>错误率（0~1）</summary>
        public double ErrorRate { get; set; }
    }

    /// <summary>
    /// 分组指标（按路径或按节点）
    /// </summary>
    public class MetricItem
    {
        /// <summary>所属服务名称（不选服务汇总时用于区分不同服务的同名数据）</summary>
        public string ServiceName { get; set; } = string.Empty;

        /// <summary>分组名称（路径 / 节点 / 目标节点 / 客户端 IP）</summary>
        public string Name { get; set; } = string.Empty;

        /// <summary>请求数</summary>
        public long Requests { get; set; }

        /// <summary>平均每秒请求数（按该行自身首个到最后一个有请求的时间桶计算，无请求的时段不计入；末桶仍在累计时只算到当前时刻）</summary>
        public double Rps { get; set; }

        /// <summary>平均响应时延（毫秒）</summary>
        public double AvgMs { get; set; }

        /// <summary>P95 响应时延（毫秒，由时延直方图估算，桶内线性插值）</summary>
        public double P95Ms { get; set; }

        /// <summary>错误率（0~1）</summary>
        public double ErrorRate { get; set; }
    }

    /// <summary>
    /// 服务指标查询结果
    /// </summary>
    public class MetricQueryResult
    {
        /// <summary>统计范围开始（本地时间）</summary>
        public DateTime Start { get; set; }

        /// <summary>统计范围结束（本地时间）</summary>
        public DateTime End { get; set; }

        /// <summary>时间桶大小（分钟）。实时维度为 1，天维度为 60，周/月维度为 1440</summary>
        public int BucketMinutes { get; set; }

        /// <summary>汇总指标</summary>
        public MetricOverview Overview { get; set; } = new();

        /// <summary>时间序列。当前周期里还没到的时段（如当天没走完的小时、本周/本月没到的日期）不返回</summary>
        public List<MetricPoint> Points { get; set; } = new();

        /// <summary>按请求路径分组的指标</summary>
        public List<MetricItem> Paths { get; set; } = new();

        /// <summary>按网关节点分组的指标</summary>
        public List<MetricItem> Nodes { get; set; } = new();

        /// <summary>
        /// 按目标节点（下游转发目标）的指标。该维度不采集请求路径，数据在独立的小表里，
        /// 因此不受请求路径筛选影响，也不参与上方时间序列的汇总。
        /// </summary>
        public List<MetricItem> Destinations { get; set; } = new();

        /// <summary>
        /// 按客户端 IP 的指标（默认取请求数最多的 50 个）。与目标节点维度一样不采集请求路径，
        /// 因此不受请求路径筛选影响；超出采集上限的 IP 合并显示为 <see cref="MetricNames.OtherClientIp"/> 一行。
        /// </summary>
        public List<MetricItem> ClientIps { get; set; } = new();

        /// <summary>可选请求路径（Top 200）</summary>
        public List<string> AllPaths { get; set; } = new();

        /// <summary>可选网关节点</summary>
        public List<string> AllNodes { get; set; } = new();

        /// <summary>
        /// 可选服务（网关中已配置的服务名称，统一小写）。仅在未指定服务（跨服务汇总）时返回，
        /// 这样固定统计单个服务的宿主（如示例程序）不必为下拉额外查一次。
        /// </summary>
        public List<string> AllServices { get; set; } = new();
    }
}
