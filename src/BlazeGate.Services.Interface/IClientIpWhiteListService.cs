using BlazeGate.Model.EFCore;
using BlazeGate.Model.WebApi;

namespace BlazeGate.Services.Interface
{
    public interface IClientIpWhiteListService
    {
        /// <summary>
        /// 根据服务名称获取客户端IP白名单
        /// </summary>
        public Task<ApiResult<List<ClientIpWhiteList>>> GetWhiteListByServiceName(string serviceName);

        /// <summary>
        /// 保存客户端IP白名单
        /// </summary>
        public Task<ApiResult<int>> SaveWhiteList(string serviceName, List<ClientIpWhiteList> whiteList);
    }
}
