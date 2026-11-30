using AntDesign;
using AntDesign.Charts;
using BlazeGate.Model.WebApi.Request;
using BlazeGate.Model.WebApi.Response;
using BlazeGate.Services.Interface;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Configuration;
using Tooltip = AntDesign.Charts.Tooltip;

namespace BlazeGate.RBAC.Components.Pages.Monitor
{
    /// <summary>
    /// 服务监控统计页。指标数据统一由 <see cref="RefreshAsync"/> 拉取，图表数据在拉取后一次性构建成 <c>object[]</c>，
    /// 渲染完成后再通过 <see cref="IChartComponent.ChangeData"/> 推送给图表，避免重建图表导致的闪烁。
    /// 指标数据通过 <see cref="IServiceMetricService"/> 获取，宿主只需注册该服务（网关管理端与示例程序都走远程实现）。
    /// </summary>
    public partial class Statistics : IDisposable
    {
        /// <summary>
        /// 网关自身接口的服务名，与网关的 <c>ServicePathResolver.GatewayService</c> 保持一致。
        /// 组件库不能反向引用网关宿主程序，因此这里单独声明。
        /// </summary>
        private const string GatewayServiceName = "api";

        [Inject]
        private IServiceMetricService MetricService { get; set; } = null!;

        [Inject]
        private IMessageService Message { get; set; } = null!;

        [Inject]
        private IConfiguration Configuration { get; set; } = null!;

        /// <summary>
        /// 是否显示“服务”筛选。网关自身管理端（需要跨服务查看）设为 true；
        /// 业务前端默认 false，只统计配置 BlazeGate:ServiceName 指定的当前服务。
        /// </summary>
        [Parameter]
        public bool ShowServiceSelector { get; set; }

        /// <summary>
        /// 串行化刷新。定时器按维度间隔（实时 10 秒、其它 30 秒）触发，用户操作也会触发刷新，
        /// 两者若并发执行会产生重复请求，这里保证同一时刻只有一个查询在跑。
        /// </summary>
        private readonly SemaphoreSlim refreshLock = new(1, 1);

        /// <summary>实时维度的自动刷新间隔（秒），与指标落库间隔（<c>Metrics:FlushSeconds</c>，默认 10 秒）对齐</summary>
        private const int RealtimeRefreshSeconds = 10;

        /// <summary>天/周/月维度的自动刷新间隔（秒）</summary>
        private const int RegularRefreshSeconds = 30;

        private bool disposed;

        private SegmentedOption<int>[] DimensionOptions =>
        [
            new() { Value = (int)MetricDimension.Realtime, Label = L["statistics.realtime"].Value },
            new() { Value = (int)MetricDimension.Day, Label = L["statistics.day"].Value },
            new() { Value = (int)MetricDimension.Week, Label = L["statistics.week"].Value },
            new() { Value = (int)MetricDimension.Month, Label = L["statistics.month"].Value }
        ];

        private List<ServiceOption> Services { get; set; } = [];

        /// <summary>
        /// 服务下拉选项。<see cref="Value"/> 是传给查询的服务名，<see cref="Label"/> 是展示文案
        /// （网关自身接口展示为“网关自身（api）”）。
        /// </summary>
        private sealed record ServiceOption(string Value, string Label);

        private List<string> AllPaths { get; set; } = [];

        private List<string> AllNodes { get; set; } = [];

        private string? ServiceName { get; set; }

        private string? Path { get; set; }

        private string? NodeId { get; set; }

        private int DimensionIndex { get; set; }

        /// <summary>是否实时维度（最近 60 分钟、1 分钟粒度，滚动窗口，不需要选择日期）</summary>
        private bool IsRealtime => DimensionIndex == (int)MetricDimension.Realtime;

        private DateTime Anchor { get; set; } = DateTime.Today;

        private bool IncludeClientErrors { get; set; }

        private bool AutoRefresh { get; set; } = true;

        private bool Loading { get; set; }

        private MetricQueryResult? Result { get; set; }

        private Timer? Timer { get; set; }

        private bool HasData => Result != null && Result.Points.Count > 0;

        /// <summary>未选服务（汇总全部服务）时，各表格需要额外显示服务名称列以便区分</summary>
        private bool ShowServiceColumn => string.IsNullOrEmpty(ServiceName);

        /// <summary>图表组件引用，用于刷新后增量替换数据</summary>
        private IChartComponent? RpsChart { get; set; }

        private IChartComponent? LatencyChart { get; set; }

        private IChartComponent? ErrorChart { get; set; }

        private object[] RpsData { get; set; } = [];

        private object[] LatencyData { get; set; } = [];

        private object[] ErrorData { get; set; } = [];

        /// <summary>数据已变化、等待在渲染完成后推送给图表</summary>
        private bool ChartPending { get; set; }

        /// <summary>请求速率：面积图</summary>
        private AreaConfig RpsConfig { get; set; } = null!;

        /// <summary>响应时延：双系列折线（平均 / P95）</summary>
        private LineConfig LatencyConfig { get; set; } = null!;

        /// <summary>错误率：柱状图</summary>
        private ColumnConfig ErrorConfig { get; set; } = null!;

        /// <summary>
        /// 构建图表配置。<see cref="Tooltip.Formatter"/> 填的是 JS 函数字符串（以半角左括号开头，前端会 eval 成真正的函数），
        /// 用它给提示补上单位（req/s、ms、%）并说明该时段请求次数，避免图表上只显示一个裸数字。
        /// 提示文案跟随当前语言，而语言切换是整页重载，所以配置只需在页面初始化时构建一次。
        /// </summary>
        private void BuildChartConfigs()
        {
            // 请求速率是“该时段内的每秒平均值”，顺带把该时段的请求次数一并展示，更容易理解
            var rpsCount = L["statistics.tooltip.rpsCount"].Value.Split("{0}");
            var rpsCountPrefix = rpsCount.Length > 1 ? rpsCount[0] : " (";
            var rpsCountSuffix = rpsCount.Length > 1 ? rpsCount[1] : " requests)";

            RpsConfig = new AreaConfig
            {
                XField = "time",
                YField = "value",
                Height = 260,
                Padding = "auto",
                ForceFit = true,
                Color = "#1677ff",
                XAxis = new ValueCatTimeAxis { Label = new BaseAxisLabel { AutoHide = true } },
                YAxis = new ValueAxis { Min = 0 },
                Legend = new Legend { Visible = false },
                Tooltip = new Tooltip
                {
                    // 不声明 Fields 时图表只会把映射字段（time/value）传给 formatter，count 会被丢掉
                    Fields = ["time", "value", "count"],
                    Formatter = $"(d) => ({{ name: '{L["statistics.chart.requests"].Value}', value: d.value + ' req/s' + '{rpsCountPrefix}' + d.count + '{rpsCountSuffix}' }})"
                }
            };

            LatencyConfig = new LineConfig
            {
                XField = "time",
                YField = "value",
                SeriesField = "type",
                Height = 240,
                Padding = "auto",
                ForceFit = true,
                Smooth = true,
                Color = new[] { "#52c41a", "#faad14" },
                XAxis = new ValueCatTimeAxis { Label = new BaseAxisLabel { AutoHide = true } },
                YAxis = new ValueAxis { Min = 0 },
                Legend = new Legend { Position = "top" },
                // 多系列图表的名称已经是系列名（平均时延 / P95时延），这里只补单位
                Tooltip = new Tooltip { Formatter = "(d) => ({ name: d.type, value: d.value + ' ms' })" }
            };

            ErrorConfig = new ColumnConfig
            {
                XField = "time",
                YField = "value",
                Height = 240,
                Padding = "auto",
                ForceFit = true,
                Color = "#ff7875",
                XAxis = new CatAxis { Label = new BaseAxisLabel { AutoHide = true } },
                YAxis = new ValueAxis { Min = 0 },
                Legend = new Legend { Visible = false },
                Tooltip = new Tooltip
                {
                    Formatter = $"(d) => ({{ name: '{L["statistics.errorRate"].Value}', value: d.value + '%' }})"
                }
            };
        }

        /// <summary>
        /// 首次拉取指标。需要跨服务查看时由查询结果带回服务下拉选项，否则固定统计配置里的当前服务。
        /// </summary>
        protected override async Task OnInitializedAsync()
        {
            //业务前端只统计当前配置的服务，与角色管理页保持一致
            if (!ShowServiceSelector) ServiceName = Configuration["BlazeGate:ServiceName"];

            BuildChartConfigs();

            await RefreshAsync();
        }

        /// <summary>
        /// 首次渲染后启动定时刷新；数据变化后把新数据推送给图表
        /// </summary>
        protected override async Task OnAfterRenderAsync(bool firstRender)
        {
            if (firstRender) StartTimer();

            if (!ChartPending) return;
            ChartPending = false;
            await PushChartDataAsync();
        }

        private void StartTimer()
        {
            Timer?.Dispose();
            // 实时维度要跟上落库节奏，用更短的间隔刷新；切换维度时由 OnDimensionChanged 重建
            var interval = TimeSpan.FromSeconds(IsRealtime ? RealtimeRefreshSeconds : RegularRefreshSeconds);
            Timer = new Timer(_ =>
            {
                // 自动刷新跳过：上一轮还没跑完就放弃本轮，避免排队堆积
                if (AutoRefresh) _ = InvokeAsync(RefreshIfIdleAsync);
            }, null, interval, interval);
        }

        /// <summary>用户操作触发的刷新：若已有一轮在跑则排队等它结束，保证最终结果对应最新筛选条件</summary>
        private Task RefreshAsync() => RefreshCoreAsync(skipIfBusy: false);

        /// <summary>自动刷新触发：上一轮未结束就放弃本轮</summary>
        private Task RefreshIfIdleAsync() => RefreshCoreAsync(skipIfBusy: true);

        /// <summary>
        /// 拉取指标。远程实现每次调用都会新建 HttpClient，服务本身无状态，可直接复用注入的实例。
        /// </summary>
        /// <param name="skipIfBusy">为 true 时若已有刷新在执行则直接返回（自动刷新用）；用户操作则排队等待。</param>
        private async Task RefreshCoreAsync(bool skipIfBusy)
        {
            if (!await refreshLock.WaitAsync(skipIfBusy ? 0 : Timeout.Infinite))
            {
                return;
            }

            try
            {
                Loading = true;

                var query = new MetricQuery
                {
                    Path = Path,
                    NodeId = NodeId,
                    Dimension = (MetricDimension)DimensionIndex,
                    Anchor = Anchor,
                    IncludeClientErrors = IncludeClientErrors
                };

                var result = await MetricService.Query(ServiceName, query);
                if (result.Success && result.Data != null)
                {
                    Result = result.Data;
                    // 候选列表只包含统计区间内出现过的值（实时维度就是最近 60 分钟），
                    // 已选中的值可能刚好这段时间没有流量，补回去否则下拉框会显示成空
                    AllPaths = WithSelection(result.Data.AllPaths, Path);
                    AllNodes = WithSelection(result.Data.AllNodes, NodeId);

                    // 服务下拉跟随查询结果；指定服务后服务端不再返回候选列表，沿用上一次的选项
                    if (ShowServiceSelector && result.Data.AllServices.Count > 0)
                    {
                        Services = [.. result.Data.AllServices.Select(x => new ServiceOption(x, x)),
                                    new ServiceOption(GatewayServiceName, L["statistics.gatewayService"].Value)];
                    }
                }
                else if (!result.Success)
                {
                    Message.Error(result.Msg);
                }
            }
            finally
            {
                BuildChartData();
                Loading = false;
                refreshLock.Release();

                if (!disposed) StateHasChanged();
            }
        }

        /// <summary>
        /// 候选列表补上当前选中的值。服务端只返回统计区间内出现过的路径/节点，
        /// 已选中的值可能因为区间内没有流量而不在其中，缺了会让下拉框显示为空。
        /// </summary>
        private static List<string> WithSelection(List<string> options, string? selected)
        {
            var merged = new List<string>(options);
            if (!string.IsNullOrEmpty(selected) && !merged.Contains(selected)) merged.Add(selected);

            return merged;
        }

        /// <summary>把时间点数据展开成图表所需的扁平结构，图表字段名固定为 time / value / type</summary>
        private void BuildChartData()
        {
            if (!HasData)
            {
                RpsData = [];
                LatencyData = [];
                ErrorData = [];
                ChartPending = true;
                return;
            }

            var format = Result.BucketMinutes <= 60 ? "HH:mm" : "MM-dd";
            var avgLabel = L["statistics.avgLatency"].Value;
            var p95Label = L["statistics.p95Latency"].Value;

            var rps = new List<object>(Result.Points.Count);
            var latency = new List<object>(Result.Points.Count * 2);
            var error = new List<object>(Result.Points.Count);

            foreach (var point in Result.Points)
            {
                var time = point.Time.ToString(format);
                rps.Add(new { time, value = Math.Round(point.Rps, 3), count = point.Requests });
                latency.Add(new { time, value = Math.Round(point.AvgMs, 2), type = avgLabel });
                latency.Add(new { time, value = Math.Round(point.P95Ms, 2), type = p95Label });
                error.Add(new { time, value = Math.Round(point.ErrorRate * 100, 2) });
            }

            RpsData = [.. rps];
            LatencyData = [.. latency];
            ErrorData = [.. error];
            ChartPending = true;
        }

        private async Task PushChartDataAsync()
        {
            if (RpsChart != null) await RpsChart.ChangeData(RpsData);
            if (LatencyChart != null) await LatencyChart.ChangeData(LatencyData);
            if (ErrorChart != null) await ErrorChart.ChangeData(ErrorData);
        }

        private async Task OnServiceChanged(string serviceName)
        {
            var value = string.IsNullOrWhiteSpace(serviceName) ? null : serviceName;
            if (value == ServiceName) return;

            ServiceName = value;
            Path = null;
            NodeId = null;
            await RefreshAsync();
        }

        private async Task OnPathChanged(string path)
        {
            var value = string.IsNullOrWhiteSpace(path) ? null : path;
            if (value == Path) return;

            Path = value;
            await RefreshAsync();
        }

        private async Task OnNodeChanged(string nodeId)
        {
            var value = string.IsNullOrWhiteSpace(nodeId) ? null : nodeId;
            if (value == NodeId) return;

            NodeId = value;
            await RefreshAsync();
        }

        private async Task OnDimensionChanged(int index)
        {
            if (index == DimensionIndex) return;

            var wasRealtime = IsRealtime;
            DimensionIndex = index;

            // 进出实时维度时刷新间隔不同，重建定时器
            if (wasRealtime != IsRealtime) StartTimer();

            await RefreshAsync();
        }

        private async Task OnAnchorChanged(DateTime? anchor)
        {
            if (!anchor.HasValue || anchor.Value.Date == Anchor) return;

            Anchor = anchor.Value.Date;
            await RefreshAsync();
        }

        private async Task OnIncludeClientErrorsChanged(bool value)
        {
            if (value == IncludeClientErrors) return;

            IncludeClientErrors = value;
            await RefreshAsync();
        }

        private void OnAutoRefreshChanged(bool value)
        {
            AutoRefresh = value;
        }

        private async Task Move(int step)
        {
            Anchor = DimensionIndex switch
            {
                1 => Anchor.AddDays(7 * step),
                2 => Anchor.AddMonths(step),
                _ => Anchor.AddDays(step)
            };

            await RefreshAsync();
        }

        private static string Num(long? value) => value?.ToString("N0") ?? "-";

        private static string Num(double? value) => value?.ToString("N2") ?? "-";

        private static string Ms(double? value) => value.HasValue ? value.Value.ToString("N2") + " ms" : "-";

        private static string Pct(double? value) => value.HasValue ? (value.Value * 100).ToString("N2") + "%" : "-";

        /// <summary>明细表中错误率的标签颜色：绿色正常，橙色预警，红色超标</summary>
        private static string ErrorTagColor(double rate) => rate switch
        {
            <= 0 => "green",
            < 0.01 => "gold",
            < 0.05 => "orange",
            _ => "red"
        };

        /// <summary>
        /// 页面销毁时停止定时刷新
        /// </summary>
        public void Dispose()
        {
            disposed = true;
            Timer?.Dispose();
            // 不释放 refreshLock：释放时可能仍有刷新在 finally 中 Release，会抛 ObjectDisposedException；
            // SemaphoreSlim 未使用等待句柄时不持有非托管资源。
        }
    }
}
