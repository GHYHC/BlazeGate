namespace BlazeGate.Model.EFCore
{
    /// <summary>
    /// 指标聚合表公共的累加列。<see cref="ServiceRequestMetric"/>（服务 + 路径）、
    /// <see cref="ServiceDestinationMetric"/>（服务 + 目标节点）与
    /// <see cref="ServiceClientIpMetric"/>（服务 + 客户端 IP）共用这段落库合并逻辑。
    /// </summary>
    public interface IServiceMetricAggregate
    {
        /// <summary>请求数。</summary>
        long RequestCount { get; set; }

        /// <summary>4xx 响应数。</summary>
        long ClientErrorCount { get; set; }

        /// <summary>5xx 响应数。</summary>
        long ServerErrorCount { get; set; }

        /// <summary>总耗时（微秒）。</summary>
        long TotalDurationUs { get; set; }

        /// <summary>最大耗时（微秒）。</summary>
        long MaxDurationUs { get; set; }

        /// <summary>耗时小于等于 10ms 的请求数。</summary>
        long Le10 { get; set; }

        /// <summary>耗时小于等于 25ms 的请求数。</summary>
        long Le25 { get; set; }

        /// <summary>耗时小于等于 50ms 的请求数。</summary>
        long Le50 { get; set; }

        /// <summary>耗时小于等于 100ms 的请求数。</summary>
        long Le100 { get; set; }

        /// <summary>耗时小于等于 200ms 的请求数。</summary>
        long Le200 { get; set; }

        /// <summary>耗时小于等于 500ms 的请求数。</summary>
        long Le500 { get; set; }

        /// <summary>耗时小于等于 1000ms 的请求数。</summary>
        long Le1000 { get; set; }

        /// <summary>耗时小于等于 2000ms 的请求数。</summary>
        long Le2000 { get; set; }

        /// <summary>耗时小于等于 5000ms 的请求数。</summary>
        long Le5000 { get; set; }

        /// <summary>耗时小于等于 10000ms 的请求数。</summary>
        long Le10000 { get; set; }

        /// <summary>耗时小于等于 30000ms 的请求数。</summary>
        long Le30000 { get; set; }

        /// <summary>耗时小于等于 60000ms 的请求数。</summary>
        long Le60000 { get; set; }

        /// <summary>耗时大于 60000ms 的请求数。</summary>
        long Gt60000 { get; set; }
    }
}
