using BlazeGate.Model.WebApi;
using BlazeGate.Model.WebApi.Request;
using BlazeGate.Model.WebApi.Response;

namespace BlazeGate.Services.Interface
{
    public interface IServiceMetricService
    {
        /// <summary>
        /// 按服务维度查询请求速率、响应时延与错误率
        /// </summary>
        /// <param name="serviceName">服务名称（即 YARP 集群 Id），不区分大小写；为空表示全部服务汇总，仅进程内调用可用</param>
        /// <param name="query">筛选条件</param>
        Task<ApiResult<MetricQueryResult>> Query(string? serviceName, MetricQuery query);
    }
}
