using BlazeGate.Common.Autofac;
using BlazeGate.Model.EFCore;
using BlazeGate.Model.Network;
using BlazeGate.Model.WebApi;
using BlazeGate.Services.Interface;
using Microsoft.EntityFrameworkCore;

namespace BlazeGate.Services.Implement
{
    public class ClientIpWhiteListService : IClientIpWhiteListService, IScopeDenpendency
    {
        private readonly BlazeGateContext context;
        private readonly ISnowFlakeService snowFlake;

        public ClientIpWhiteListService(BlazeGateContext context, ISnowFlakeService snowFlake)
        {
            this.context = context;
            this.snowFlake = snowFlake;
        }

        public async Task<ApiResult<List<ClientIpWhiteList>>> GetWhiteListByServiceName(string serviceName)
        {
            var list = await context.ClientIpWhiteLists.AsNoTracking().Where(b => b.ServiceName == serviceName).ToListAsync();
            return ApiResult<List<ClientIpWhiteList>>.SuccessResult(list);
        }

        public async Task<ApiResult<int>> SaveWhiteList(string serviceName, List<ClientIpWhiteList> whiteList)
        {
            var service = await context.Services.AsNoTracking().Where(b => b.ServiceName == serviceName).FirstOrDefaultAsync();
            if (service == null)
            {
                return ApiResult<int>.FailResult("服务不存在");
            }

            // 校验条目，避免非法配置写进库后白名单行为与预期不一致
            var invalid = whiteList?.Where(b => !ClientIpWhitelistMatcher.IsValidEntry(b.Address)).Select(b => b.Address).ToList();
            if (invalid is { Count: > 0 })
            {
                return ApiResult<int>.FailResult($"无效的IP或IP组：{string.Join("、", invalid)}");
            }

            int result = context.ClientIpWhiteLists.Where(b => b.ServiceName == serviceName).ExecuteDelete();
            if (whiteList is { Count: > 0 })
            {
                foreach (var item in whiteList)
                {
                    item.Id = await snowFlake.NextId();
                    item.ServiceId = service.Id;
                    item.ServiceName = service.ServiceName;
                    item.CreateTime = DateTime.Now;
                    item.UpdateTime = DateTime.Now;

                    context.ClientIpWhiteLists.Add(item);
                }

                result += await context.SaveChangesAsync();
            }

            return ApiResult<int>.SuccessResult(result);
        }
    }
}
