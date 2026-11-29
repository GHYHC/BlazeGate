using BlazeGate.Common.Autofac;
using BlazeGate.JwtBearer;
using BlazeGate.Model.JwtBearer;
using BlazeGate.Model.WebApi;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace BlazeGate.Authorization
{
    /// <summary>
    /// RBAC权限验证过滤器
    /// </summary>
    public class RBACAuthFilter : IAsyncActionFilter, IScopeDenpendency
    {
        /// <summary>
        /// 鉴权通过的服务名存放键。接口的数据范围应以此为准，不要直接信任请求体里的同名参数。
        /// </summary>
        public const string AuthorizedServiceNameKey = "RBAC.AuthorizedServiceName";

        private readonly IRBACService iRBACService;

        public RBACAuthFilter(IRBACService IRBACService)
        {
            iRBACService = IRBACService;
        }

        public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
        {
            //获取请求的serviceName参数
            string serviceName = context.HttpContext.Request.Query["serviceName"];
            if (string.IsNullOrWhiteSpace(serviceName))
            {
                context.Result = new ObjectResult(new ApiResult<string>() { Code = 400, Msg = "缺少serviceName参数" })
                {
                    StatusCode = 400
                };
                return;
            }

            //获取请求的path
            string path = context.HttpContext.Request.Path.Value?.ToLower();

            //获取用户信息
            var user = context.HttpContext.User.GetUser();

            //判断是否有权限
            if (!await iRBACService.IsAuthorized(user.Account, serviceName, path))
            {
                context.Result = new ObjectResult(new ApiResult<string>() { Code = 403, Msg = "没有权限" })
                {
                    StatusCode = 403
                };
                return;
            }

            //记录鉴权通过的服务名，供接口限定数据范围
            context.HttpContext.Items[AuthorizedServiceNameKey] = serviceName;

            await next();
        }
    }
}