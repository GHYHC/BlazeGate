using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Microsoft.EntityFrameworkCore;

namespace BlazeGate.Model.EFCore
{
    /// <summary>
    /// 服务客户端 IP 指标表（按时间桶聚合，集群各节点写入同一张表，用 NodeId 区分）。
    /// IP 是所有维度里唯一不受调用方约束的高基数维度（扫描、爬虫会持续产生新 IP），
    /// 因此单独用一张小表承载并单独限流行数，不与路径 / 目标节点的额度互相挤占。
    /// </summary>
    [Table("ServiceClientIpMetric")]
    [Comment("服务客户端IP指标表")]
    [Index(nameof(ServiceName), nameof(ClientIp), nameof(NodeId), nameof(BucketTime), nameof(BucketMinutes), IsUnique = true)]
    [Index(nameof(ServiceName), nameof(BucketTime))]
    [Index(nameof(BucketTime), nameof(BucketMinutes))]
    public class ServiceClientIpMetric : IServiceMetricAggregate
    {
        [Key]
        [DatabaseGenerated(DatabaseGeneratedOption.Identity)]
        public long Id { get; set; }

        /// <summary>
        /// 服务名称（即 YARP 集群 Id），**统一转小写存储**。
        /// </summary>
        [StringLength(64)]
        [Comment("服务名称")]
        public string ServiceName { get; set; }

        /// <summary>
        /// 客户端 IP（IPv4 或 IPv6 文本形式）。超出内存上限的 IP 在此列写入
        /// <c>*</c>（见 MetricNames.OtherClientIp），表示“其他 IP 的合计”。
        /// </summary>
        [StringLength(64)]
        [Comment("客户端IP")]
        public string ClientIp { get; set; }

        [StringLength(128)]
        [Comment("网关节点标识")]
        public string NodeId { get; set; }

        [Column(TypeName = "dateTime")]
        [Comment("时间桶起始时间(UTC)")]
        public DateTime BucketTime { get; set; }

        [Comment("时间桶大小(分钟)，1=原始分钟桶，60=小时桶")]
        public int BucketMinutes { get; set; }

        [Comment("请求数")]
        public long RequestCount { get; set; }

        [Comment("4xx 响应数")]
        public long ClientErrorCount { get; set; }

        [Comment("5xx 响应数")]
        public long ServerErrorCount { get; set; }

        [Comment("总耗时(微秒)")]
        public long TotalDurationUs { get; set; }

        [Comment("最大耗时(微秒)")]
        public long MaxDurationUs { get; set; }

        [Comment("耗时<=10ms 的请求数")]
        public long Le10 { get; set; }

        [Comment("耗时<=25ms 的请求数")]
        public long Le25 { get; set; }

        [Comment("耗时<=50ms 的请求数")]
        public long Le50 { get; set; }

        [Comment("耗时<=100ms 的请求数")]
        public long Le100 { get; set; }

        [Comment("耗时<=200ms 的请求数")]
        public long Le200 { get; set; }

        [Comment("耗时<=500ms 的请求数")]
        public long Le500 { get; set; }

        [Comment("耗时<=1000ms 的请求数")]
        public long Le1000 { get; set; }

        [Comment("耗时<=2000ms 的请求数")]
        public long Le2000 { get; set; }

        [Comment("耗时<=5000ms 的请求数")]
        public long Le5000 { get; set; }

        [Comment("耗时<=10000ms 的请求数")]
        public long Le10000 { get; set; }

        [Comment("耗时<=30000ms 的请求数")]
        public long Le30000 { get; set; }

        [Comment("耗时<=60000ms 的请求数")]
        public long Le60000 { get; set; }

        [Comment("耗时>60000ms 的请求数")]
        public long Gt60000 { get; set; }
    }
}
