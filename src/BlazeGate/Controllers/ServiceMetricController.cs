using BlazeGate.Authorization;
using BlazeGate.Model.WebApi;
using BlazeGate.Model.WebApi.Request;
using BlazeGate.Model.WebApi.Response;
using BlazeGate.Services.Interface;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace BlazeGate.Controllers
{
    /// <summary>
    /// 服务监控统计接口（供 RBAC 组件库的统计页面远程调用）
    /// </summary>
    [Route("api/[controller]/[action]")]
    [ApiController]
    [Authorize]
    [ServiceFilter(typeof(RBACAuthFilter))]
    public class ServiceMetricController : ControllerBase
    {
        private readonly IServiceMetricService serviceMetricService;

        public ServiceMetricController(IServiceMetricService serviceMetricService)
        {
            this.serviceMetricService = serviceMetricService;
        }

        /// <summary>
        /// 查询指标。serviceName 由 RBACAuthFilter 用于鉴权，指标筛选条件在请求体里；
        /// 数据范围只取鉴权通过的服务，参数与之不一致直接拒绝。
        /// </summary>
        [HttpPost]
        public async Task<ApiResult<MetricQueryResult>> Query(string? serviceName, MetricQuery query)
        {
            //鉴权通过的服务名才是可见范围，否则可传其他服务名拿到越权数据
            var authorizedServiceName = HttpContext.Items[RBACAuthFilter.AuthorizedServiceNameKey] as string;
            if (string.IsNullOrWhiteSpace(authorizedServiceName)
                || !string.Equals(serviceName?.Trim(), authorizedServiceName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                return new ApiResult<MetricQueryResult>() { Code = 403, Msg = "没有权限" };
            }

            return await serviceMetricService.Query(authorizedServiceName, query);
        }
    }
}
