# BlazeGate：基于 YARP 的可视化 API 网关

BlazeGate 是一个围绕 **Microsoft YARP** 构建的 API 网关方案。这个仓库不仅包含网关本体，还包含可视化管理面板、RBAC 组件库、远程服务调用封装以及多个集成示例，适合直接部署，也适合拆分成 NuGet 组件接入自己的系统。

## 核心能力

- **动态网关配置**：YARP 路由、集群、目标地址等配置存储在数据库中，并由网关后台服务定时刷新。
- **可视化管理**：提供 `BlazeGate.Dashboard` 管理面板，用于维护服务、路由、目标地址、白名单、RSA 密钥、用户、角色和页面权限。
- **RBAC 权限控制**：内置用户、角色、页面、权限点管理，并支持为不同服务分别分配权限。
- **JWT 认证**：支持基于 RSA 密钥的令牌签发、校验、刷新和注销。
- **服务治理**：支持 YARP 健康检查、负载均衡、转发头处理、会话相关配置扩展。
- **服务监控统计**：按服务维度采集请求速率、响应时延与错误率（网关自身接口计入 `api` 服务），并额外统计下游 **目标节点**（转发目标）与 **客户端 IP** 维度的请求速率、时延与错误率，可在 Dashboard 中按请求路径、网关节点和实时/天/周/月维度可视化查看。
- **性能优化**：包含响应缓存、响应压缩和单飞缓存（SingleFlight）实现。
- **组件化复用**：仓库中的多个 `src/*` 项目可以单独打包发布并集成到业务系统中。

## 仓库结构

### 运行时项目

| 路径 | 说明 |
| --- | --- |
| `src/BlazeGate` | 主网关服务。负责数据库配置加载、认证授权、Swagger、健康检查、YARP 转发等。 |
| `src/BlazeGate.Dashboard` | 管理后台，基于 Blazor Server。默认通过 `appsettings.json` 中的账号密码登录。 |
| `src/BlazeGate.Cluster` | 纯 YARP 反向代理示例，使用 `appsettings.json` 中的静态 `ReverseProxy` 配置把请求转发到多个 BlazeGate 实例。 |

### 可复用组件

| 项目 | 用途 |
| --- | --- |
| `src/BlazeGate.AspNetCore` | 给业务服务接入 BlazeGate 注册/心跳能力。 |
| `src/BlazeGate.JwtBearer` | 给业务服务接入 BlazeGate 的 JWT Bearer 认证。 |
| `src/BlazeGate.RBAC.Components` | 提供 Blazor/WASM 可复用的 RBAC 页面与认证状态管理。 |
| `src/BlazeGate.Services.Interface` | 服务接口定义。 |
| `src/BlazeGate.Services.Implement.Remote` | 通过 HTTP 调用 BlazeGate API 的远程服务实现。 |
| `src/BlazeGate.Model` | 实体模型、DTO、EF Core 迁移和通用配置对象。 |
| `src/BlazeGate.Common` | 一些公共基础能力。 |

### 示例项目

| 路径 | 说明 |
| --- | --- |
| `samples/BlazeGate.WebApi.Sample` | 演示 Web API 如何接入 BlazeGate 注册、JWT 和雪花 ID。 |
| `samples/BlazeGate.BlazorWasmApp.Sample` | 演示 Blazor WebAssembly 如何接入 RBAC 组件。 |
| `samples/BlazeGate.BlazorWebApp.Sample` | 演示 Blazor Web App 场景。 |
| `samples/BlazeGate.BlazorWebApp.Client.Sample` | `BlazeGate.BlazorWebApp.Sample` 的客户端项目。 |
| `samples/BlazeGate.Components.Sample` | 示例共享组件与页面资源。 |
| `samples/BlazeGate.Model.Sample` | 示例模型与 EF Core 上下文。 |

## 技术栈

- .NET 10（整仓库统一目标框架）
- ASP.NET Core
- Microsoft YARP
- Entity Framework Core + SQL Server
- Blazor Server / Blazor WebAssembly
- Ant Design Blazor
- Autofac

## 快速开始

### 1. 环境准备

- 安装 **.NET 10 SDK**（所有项目均以 `net10.0` 为目标框架，可编译整个解决方案）。
- 准备一个 **SQL Server / LocalDB** 实例。

### 2. 配置数据库与服务地址

至少检查以下配置文件：

- `src/BlazeGate/appsettings.json`
- `src/BlazeGate.Dashboard/appsettings.json`

重点配置项：

| 配置项 | 位置 | 说明 |
| --- | --- | --- |
| `ConnectionStrings:DefaultConnection` | 网关、Dashboard | BlazeGate 元数据和权限数据使用的数据库连接。 |
| `BlazeGate:BlazeGateAddress` | Dashboard、示例项目 | Dashboard/客户端调用 BlazeGate API 时使用的网关地址。默认是 `http://localhost:5182`。 |
| `Login:Username` / `Login:Password` | Dashboard | Dashboard 登录账号，默认值为 `admin` / `admin`。 |

> `src/BlazeGate` 和 `src/BlazeGate.Dashboard` 启动时都会执行 `IDbInitializer.Initialize()`，如果存在待执行迁移会自动执行。

### 3. 启动 BlazeGate 与 Dashboard

在仓库根目录执行：

```bash
dotnet run --project ./src/BlazeGate
dotnet run --project ./src/BlazeGate.Dashboard
```

默认开发地址：

| 服务 | 默认地址 | 来源 |
| --- | --- | --- |
| BlazeGate 网关 | `http://localhost:5182` | `src/BlazeGate/Properties/launchSettings.json` |
| Dashboard | `http://localhost:5270` | `src/BlazeGate.Dashboard/Properties/launchSettings.json` |

常用入口：

- 网关 Swagger：`http://localhost:5182/swagger`
- 网关健康检查：`http://localhost:5182/api/health`
- Dashboard：`http://localhost:5270`

### 4. 登录管理后台

Dashboard 默认读取 `src/BlazeGate.Dashboard/appsettings.json` 中的登录信息：

- 用户名：`admin`
- 密码：`admin`

注意：

- 这是 **Dashboard 自身的后台登录**。
- 业务系统的用户、角色、页面权限、RSA 密钥、服务配置等数据由 BlazeGate 数据库管理，并通过 Dashboard 页面维护。

### 5. 可选：启动集群入口

如果你希望再加一层纯 YARP 入口，可以启动：

```bash
dotnet run --project ./src/BlazeGate.Cluster
```

`src/BlazeGate.Cluster/appsettings.json` 默认把请求转发到：

- `http://localhost:5182/`
- `http://localhost:5183/`

适合本地演示多实例转发、健康检查和负载均衡。

## 服务监控统计

网关内置按 **单个服务维度** 的指标采集，数据落在 `ServiceRequestMetric`（服务 + 路径）、`ServiceDestinationMetric`（服务 + 目标节点）与 `ServiceClientIpMetric`（服务 + 客户端 IP）三张表，由「监控统计」页面（`/monitor/statistics`）展示。

该页面实现在 `BlazeGate.RBAC.Components` 组件库中（`Pages/Monitor/Statistics.razor`），任何接入了 RBAC 组件的 Blazor 程序都能直接复用；Dashboard 只保留一个薄包装页，用来提供 `ReuseTabs` 标签标题。

### 采集方式

- 采集点是 `ServiceMetricsMiddleware`，位于转发管道最外层：命中 YARP 代理集群的请求按集群名归档，其余请求（网关自身管理接口 `/api/...`、健康检查、未匹配的 404 等）统一归档到服务名 `api`。
- 请求路径按路由模板归一化（如 `/api/Test/12345` → `/api/Test/{id}`），避免高基数路径导致指标行爆炸；网关自身接口同样归一化（如 `/api/User/GetById/123` → `/api/User/GetById/{id}`）。归一化后的路径固定截断到 200 个字符（内置常量，不再提供配置项）。
- 服务名统一按 **小写** 存储与匹配：URL 里的服务段大小写不敏感，`/WebApiSample/api/Values` 与 `/webapisample/api/Values` 统计为同一个服务 `webapisample`。
- 热路径无锁：计数用 `ConcurrentDictionary` + `Interlocked`；服务归属与路径由 `BlazeGate.Routing.ServicePathResolver` 统一解析（指标、鉴权白名单、客户端 IP 白名单共用同一份解析结果），按完整请求路径缓存，命中后只有一次字典查找 + 一次集群校验且零分配。
- **目标节点统计**：请求结束后从 YARP 的 `ProxiedDestination` 读取本次转发到的目标节点，按「服务 + 目标节点 + 分钟」聚合到 **独立的字典和表**。
  - 不参与路径维度（路径 × 目标节点会让行数按节点数倍增），因此目标节点表只有路径表的 1/100 量级。
  - 未经过反向代理的请求（网关自身接口、404、无可用目标）没有目标节点，不产生这部分数据。
  - 目标维度用独立字典 + 独立计数，不会挤占路径桶的 `MaxBuckets` 额度；两类桶在同一事务内落库，失败一起丢弃，互不影响转发。
  - 重试请求只记录 **最终成功** 的那个目标节点；目标地址变更后视为新的目标节点（地址即标识）。
- **客户端 IP 统计**：按「服务 + 客户端 IP + 落库桶」聚合，同样在 **独立的字典和表**、独立的上限 `MaxClientIps`。
  - 落库桶宽默认 **1 小时**（`ClientIpBucketMinutes`），而不是分钟：IP 页签只展示按请求数排序的 Top 50 汇总、没有时间序列，分钟级存储对展示没有任何帮助，却会让行数按「服务 × IP × 分钟」膨胀。需要分钟级明细时可把 `ClientIpBucketMinutes` 改回 `1`。
  - 维护任务还会按 **每服务每小时只保留请求数最多的 `ClientIpTopN`（默认 50）个 IP**，其余明细汇总进 `*` 行（`ClientIpTopN=0` 关闭裁剪）。这是 IP 表行数的硬上限：每服务每小时最多 `ClientIpTopN + 1` 行，与客户端 IP 基数无关，而页签本身也只展示 Top 50。
  - IP 是唯一不受控的高基数维度（扫描、爬虫会持续产生新 IP），因此不并入路径桶，且达到 `MaxClientIps` 后新 IP 不再单独建桶，而是全部累加到固定的一行 `*`（Dashboard 显示为「其他」），**请求总量仍然守恒**（各 IP 之和 + 其他 = 该服务请求总数）。
  - IP 取自 `HttpContext.Connection.RemoteIpAddress`，因此在 `UseForwardedHeaders` 之后取值：经反向代理时可取到真实来源 IP，但转发头可被伪造，该维度仅作参考；IPv4 映射到 IPv6 的地址会还原为 IPv4。
  - IP 属于个人信息，不需要该维度时把 `Metrics:CollectClientIp` 设为 `false` 即可完全去掉这段开销。
- 路径与目标节点维度落库为 **分钟桶**，客户端 IP 维度默认按 **小时桶**；由后台服务按 `Metrics:FlushSeconds` 批量聚合写入，落库失败只丢当批数据，不影响转发。

### 配置项

`src/BlazeGate/appsettings.json` 中的 `Metrics` 节：

| 配置 | 默认值 | 说明 |
| --- | --- | --- |
| `Enabled` | `true` | 是否启用指标采集。 |
| `NodeId` | 空 | 网关节点标识。为空时自动使用 `机器名:端口`。**修改后需重启生效**。 |
| `FlushSeconds` | `10` | 采集数据落库间隔（秒，1~300）。 |
| `RawDays` | `1` | 分钟桶保留天数，超期后滚动聚合为小时桶。分钟桶只用于「实时」视图（最近 60 分钟），保留 1 天即可，调大只会增加行数。 |
| `KeepDays` | `180` | 指标总保留天数，超期数据会被清理。 |
| `MaxBuckets` | `5000` | 内存中最多缓存的指标桶（服务+路径+分钟）数量，超出后新桶直接丢弃，用于兜底保护。目标节点的桶共用这个上限值但独立计数。 |
| `MaxClientIps` | `1000` | 客户端 IP 维度的桶数量上限（独立计数，不与路径 / 目标节点互占），超出后新 IP 的请求合并为「其他」一行。计数每个落库周期清零，约束的是「每个 `FlushSeconds` 内最多新建多少个 IP 桶」。 |
| `ClientIpBucketMinutes` | `60` | 客户端 IP 维度的落库桶宽（分钟），取值 1~60 且必须能整除 60。默认按小时落库；改成 `1` 即恢复分钟级。 |
| `ClientIpTopN` | `50` | 每服务每小时只保留请求数最多的 N 个 IP 明细，其余合并为「其他」，`0` 表示不限制。IP 表行数的硬上限。 |
| `CollectClientIp` | `true` | 是否采集客户端 IP 维度。IP 属于个人信息，不需要时置为 `false`。 |
| `EmitNativeMetrics` | `false` | 是否额外给原生 `http.server.request.duration` 打上 `blazegate.service` 标签（值为小写服务名），用于对接 OpenTelemetry / Prometheus。 |

#### 配置热更新

`Metrics` 节**除 `NodeId` 外都支持热更新，不需要重启进程**：

- 配置节用 `Configure<ServiceMetricsOptions>(IConfiguration)` 绑定，采集器与后台服务注入的是 `IOptionsMonitor<ServiceMetricsOptions>`；`appsettings.json` 默认 `reloadOnChange: true`，保存文件后配置重载会自动推给它们。
- 生效时机：`Enabled` / `CollectClientIp` / `EmitNativeMetrics` / `MaxBuckets` / `MaxClientIps` 在**下一个请求**立即生效；`FlushSeconds` 在**下一轮落库**生效（每轮重新读取并调整定时器周期）；`RawDays` / `KeepDays` / `ClientIpTopN` 在**下一次小时维护**生效；`ClientIpBucketMinutes` 对**新建的桶**立即生效。
- 改 `ClientIpBucketMinutes` 时，内存里已经攒下的桶仍按创建时的桶宽落库（桶宽随聚合键一起传递），所以跨变更点的数据不会错配，也不会重复计数。
- `NodeId` 在启动时解析一次：运行中修改不会被采纳（否则旧 `NodeId` 的行不会再被本节点的裁剪任务处理），需要重启进程。
- 只监听配置源（`appsettings.json` / 环境变量 / 命令行）：直接改数据库里的业务配置不会影响本节。

### 集群部署

- 每个网关节点都要连 **同一个数据库**，指标靠 `NodeId` 区分，Dashboard 查询时自动跨节点汇总。
- `NodeId` 必须在集群内 **唯一**；容器化部署建议用 Pod 名或 `机器名:端口`。若两个实例用了同一个 `NodeId`，它们会写同一批行而互相覆盖。
- 每个节点只合并/更新自己 `NodeId` 的行，节点之间无写冲突；查询时先按节点分组再汇总，P95 也是把各节点的直方图累加后计算，结果等价于集群整体。
- 小时聚合、IP 明细裁剪与过期清理每个节点都会定时触发，已用数据库应用锁（`sp_getapplock`）串行化，同一批分钟桶不会被累加两次；IP 裁剪只处理本节点已结束的小时桶。三张指标表用同一套规则，每张表各自在一个事务内完成「加锁 + 累加 + 删除」。
- 目标节点表同样靠 `NodeId` 区分节点、查询时跨节点汇总，单实例部署时与多实例行为完全一致（只是节点数不同）。
- 客户端 IP 表同理：各节点各自统计自己看到的 IP 并写入自己的 `NodeId` 行，同一 IP 的流量由查询端汇总；`MaxClientIps` 是 **每个节点各自的** 内存上限。
- 各节点需要保持时钟同步（NTP）：分钟桶按各自的 UTC 时间对齐，时钟偏差会让流量落到不同时间桶。
- Dashboard 的「网关节点」筛选与「网关节点统计」表格可直接对比各节点流量与时延。
- 网关自身接口（服务名 `api`）走完全相同的采集与落库链路，同样按 `NodeId` 记录、查询时自动汇总，多实例部署无需额外配置。
- 服务名 `api` 为网关自身的保留标识：若某个代理集群/服务恰好也叫 `api`，代理请求会优先按集群归档，此时网关自身接口在该服务下会显示为空，建议避免使用该名称。

### 展示与口径

- 时间维度：**实时** 滚动展示最近 60 分钟（按 1 分钟展示，自动刷新间隔 10 秒，与默认落库间隔对齐）、**天** 按小时展示（60 分钟桶）、**周** 从周一起按天展示、**月** 从 1 日起按天展示；天/周/月支持上一周期/下一周期翻页。
- 采集落库的最小粒度就是分钟桶，因此实时视图的细粒度下限为 1 分钟；当前周期内还没到的时段（如当天还没走完的小时、本周/本月还没到的日期）不会生成空点，图表右侧不会出现大片留白。
- 查询结果在网关进程内缓存 **10 秒**（键 = 服务 + 维度 + 日期 + 路径 + 节点 + 错误率口径），同一条件的并发刷新会合并成一次数据库查询：多个页面、多个用户同时查看同一份数据不会成倍放大数据库压力，而这 10 秒内落库数据本来也不会变化。只缓存成功结果，查询失败会立刻重试。
- 「请求路径」「网关节点」下拉的候选只取 **当前统计区间内出现过** 的值（实时维度即最近 60 分钟），不再扫描保留期（默认 180 天）的全部历史行；已选中的值即使区间内没有流量也会保留在列表里。
- 服务下拉来自网关已注册的服务列表（随查询结果一并返回，无需额外接口），并额外提供「网关自身（api）」一项用于查看网关自身接口的指标。**默认不选中任何服务**，此时指标卡、图表与下方所有表格都是 **全部服务汇总**（含网关自身 `api`）；选中某个服务只看该服务，点下拉框的清除按钮可回到汇总状态。（全服务汇总仅在网关管理端——直接使用进程内实现——可用，远程接入的宿主只能看当前服务，见下文）
- 指标卡：请求数、平均 RPS、峰值 RPS、平均时延、P95 时延、错误率。
- 错误率默认只统计 **5xx**，勾选「错误率含 4xx」后把 4xx 也计入。
- P95 由 13 档时延直方图近似得出：定位 95% 请求命中的桶后在桶内按均匀分布插值（边界 10/25/50/100/200/500/1000/2000/5000/10000/30000/60000ms），不是精确分位数；只有落进 >60000ms 溢出桶时才只能给出下界。
- 平均时延 = 总耗时 / 请求数，耗时按微秒级累计，展示时换算为毫秒。
- 图表悬停提示带单位：请求速率显示为「x req/s（该时段 y 次请求）」，其中 RPS 是该时间桶内的每秒平均值（天维度按小时桶、周/月维度按天桶），响应时延带 ms、错误率带 %。
- 底部标签页：**请求路径统计**、**网关节点统计**、**目标节点统计**、**客户端IP统计**，表头均可点击排序。未选中服务（汇总状态）时每个表格都多出一列 **服务**，用于区分数据来自哪个服务；选中单个服务时该列自动隐藏。
- 目标节点 / 客户端 IP 统计不受「请求路径」筛选影响（这两个维度没有采集路径），其余筛选（服务、网关节点、时间维度、错误率是否含 4xx）都生效；统计值是该服务（不选服务时为全部服务）在该时间范围内的全量，与上方时间序列图表不是同一口径。
- 客户端 IP 标签页只展示请求数最多的 50 个 IP；超出采集上限的请求显示为「其他」。
- **数据范围由鉴权决定**：`/api/ServiceMetric/Query` 的可见范围取自 RBAC 校验通过的服务（`RBACAuthFilter` 写入的 `RBAC.AuthorizedServiceName`），请求体里的 `serviceName` 只能与之相等，否则直接返回 403；传空会被回填成本服务。因此任何服务的管理员都无法通过该接口读取其他服务的数据，也无法聚合全集群。行内直接调用（网关管理端的 Dashboard、进程内实现）不受此限制，「全部服务汇总」只在那里可用。

## 业务系统如何接入

### Web API 接入

参考 `samples/BlazeGate.WebApi.Sample/Program.cs`，典型接入方式包括：

- `builder.AddBlazeGateJwtBearer()`：接入 BlazeGate JWT 认证
- `builder.AddBlazeGate()`：接入 BlazeGate 服务注册/配置
- `builder.Services.AddBlazeGateSnowFlake()`：接入雪花 ID 服务

示例项目还展示了以下配置：

- `BlazeGate:ServiceName`
- `BlazeGate:Token`
- `BlazeGate:Address`
- `Jwt:PublicKey`

### Blazor / RBAC 接入

参考以下项目：

- `samples/BlazeGate.BlazorWasmApp.Sample`
- `samples/BlazeGate.BlazorWebApp.Sample`

核心入口是：

- `services.AddBlazeGateRBAC()`

该组件会注册：

- 菜单与页面数据服务
- Token 存储服务（Cookie / LocalStorage / SessionStorage / Memory / File）
- 认证状态管理
- 本地化支持

### 复用「监控统计」页面

「监控统计」页已内置在 `BlazeGate.RBAC.Components` 中，接入步骤如下：

1. 宿主页引入 g2plot 全局脚本（图表由 `AntDesign.Charts` 渲染，需要它）：

   ```html
   <script type="text/javascript" src="https://unpkg.com/@antv/g2plot@2.4.17/dist/g2plot.min.js"></script>
   ```

2. `Routes.razor` 的 `AdditionalAssemblies` 包含组件库程序集（示例项目已包含）：

   ```razor
   AdditionalAssemblies="new List<System.Reflection.Assembly> { typeof(BlazeGate.RBAC.Components._Imports).Assembly }"
   ```

3. 在 `Page` 表为当前服务登记该页面，并在 `RolePage` 表授权给角色（`SubPath` 必须包含页面调用的接口，否则会被 RBAC 拦截返回 403）：

   | 字段 | 值 |
   | --- | --- |
   | `Title` | 监控统计 |
   | `ParentPageId` | `系统设置` 页面的 `Id`（挂在「系统设置」菜单下） |
   | `Path` | `/monitor/statistics` |
   | `SubPath` | `/api/ServiceMetric/Query`（页面只调用这一个接口，指标、路径、节点与服务下拉选项都由它返回） |

   新建服务时这些行会由 `ServiceService.GetDefaultPage` 自动生成（「系统设置」组下的第 5 项），并随默认角色一起授权；已有服务按上表补一行即可。

4. 登录后菜单「系统设置 → 监控统计」即可看到该页面，也可直接访问 `/{服务前缀}/monitor/statistics`。

菜单与鉴权数据来自 `Page` 表，因此不必再改代码；网关侧的数据接口 `/api/ServiceMetric/Query` 同样受 RBAC 鉴权保护，且**数据范围只取鉴权通过的服务**（`?serviceName=` 里的那个），请求体里的 `serviceName` 只能与之相等，传空会回填成本服务 —— 接入方无需也不应该自己指定要统计哪个服务。

页面默认只统计配置里的当前服务（`BlazeGate:ServiceName`，与角色管理页一致），不显示「服务」下拉；`ShowServiceSelector="true"` 会显示「服务」下拉，网关管理端即是这样使用的：

```razor
<BlazeGate.RBAC.Components.Pages.Monitor.Statistics ShowServiceSelector="true" />
```

注意：跨服务汇总只能由**进程内实现**返回。网关管理端直接注入本地实现（直接查库）所以能切换查看任意服务；用 `AddBlazeGateRemote` 接入的宿主走 HTTP，服务端只返回鉴权通过的那个服务的数据，下拉切换不会拿到别的服务 —— 这是有意为之的越权防护。

## 常用开发命令

```bash
dotnet build ./BlazeGate.sln
dotnet test ./BlazeGate.sln --no-build
```

说明：

- 当前解决方案中没有独立测试项目，`dotnet test` 主要用于确认解决方案可测试目标是否正常。
- `publish-nuget.ps1` 用于批量更新版本、打包并发布多个组件到 NuGet。

## 发布 NuGet

如需批量更新版本、打包并发布组件，可参考仓库根目录下的 `publish-nuget.ps1`。
