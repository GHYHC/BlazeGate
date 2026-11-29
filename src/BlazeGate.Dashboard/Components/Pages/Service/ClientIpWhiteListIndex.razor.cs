using AntDesign;
using BlazeGate.Model.EFCore;
using BlazeGate.Services.Implement;
using BlazeGate.Services.Interface;
using Microsoft.AspNetCore.Components;

namespace BlazeGate.Dashboard.Components.Pages.Service
{
    public partial class ClientIpWhiteListIndex
    {
        [Parameter]
        public string ServiceName { get; set; }

        [Inject]
        private IServiceProvider ServiceProvider { get; set; }

        [Inject]
        private IMessageService Message { get; set; }

        private IClientIpWhiteListService clientIpWhiteListService { get; set; }

        public string ClientIpWhiteListStr { get; set; } = "";

        protected override async Task OnInitializedAsync()
        {
            clientIpWhiteListService = ServiceProvider.CreateScope().ServiceProvider.GetRequiredService<IClientIpWhiteListService>();
            await GetWhiteListByServiceName(ServiceName);
        }

        public async Task GetWhiteListByServiceName(string serviceName)
        {
            try
            {
                var result = await clientIpWhiteListService.GetWhiteListByServiceName(serviceName);
                if (result.Success)
                {
                    ClientIpWhiteListStr = string.Join("\r\n", result.Data?.Select(b => b.Address));
                }
                else
                {
                    Message.Error(result.Msg);
                }
            }
            catch (Exception ex)
            {
                Message.Error(string.Format(L["clientIpWhiteList.load.error"], ex.Message));
            }
        }

        public async Task Save()
        {
            try
            {
                // 每行一个条目，空行忽略
                List<ClientIpWhiteList> clientIpWhiteLists = new List<ClientIpWhiteList>();
                if (!string.IsNullOrWhiteSpace(ClientIpWhiteListStr))
                {
                    var clientIpWhiteListStrs = ClientIpWhiteListStr.Split(new char[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
                    foreach (var address in clientIpWhiteListStrs)
                    {
                        if (!string.IsNullOrWhiteSpace(address.Trim()))
                        {
                            ClientIpWhiteList clientIpWhiteList = new ClientIpWhiteList();
                            clientIpWhiteList.Address = address.Trim();
                            clientIpWhiteLists.Add(clientIpWhiteList);
                        }
                    }
                }

                var result = await clientIpWhiteListService.SaveWhiteList(ServiceName, clientIpWhiteLists);
                if (result.Success)
                {
                    Message.Success(L["clientIpWhiteList.save.success"].Value);
                }
                else
                {
                    Message.Error(result.Msg);
                }
            }
            catch (Exception ex)
            {
                Message.Error(string.Format(L["clientIpWhiteList.save.error"], ex.Message));
            }
        }
    }
}
