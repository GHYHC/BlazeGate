using BlazeGate.Model.WebApi;
using BlazeGate.Model.WebApi.Request;
using BlazeGate.Model.WebApi.Response;
using BlazeGate.Services.Interface;

namespace BlazeGate.Services.Implement.Remote
{
    /// <summary>
    /// 服务监控统计远程服务。页面会定时自动刷新，这里把网络异常转成失败结果，
    /// 避免网关不可用时抛出未处理异常导致页面渲染中断。
    /// </summary>
    public class ServiceMetricService : AuthWebApi, IServiceMetricService
    {
        public ServiceMetricService(IServiceProvider serviceProvider) : base(serviceProvider)
        {
            WebApiAddress = BlazeGateAddress;
        }

        public async Task<ApiResult<MetricQueryResult>> Query(string? serviceName, MetricQuery query)
        {
            try
            {
                return await HttpPostJsonAsync<MetricQuery, ApiResult<MetricQueryResult>>($"/api/ServiceMetric/Query?serviceName={serviceName}", query)
                    ?? ApiResult<MetricQueryResult>.FailResult("接口无响应内容");
            }
            catch (Exception ex)
            {
                return ApiResult<MetricQueryResult>.FailResult(ex.Message);
            }
        }
    }
}
