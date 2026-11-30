using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace BlazeGate.Model.EFCore
{
    /// <summary>
    /// 仅供 <c>dotnet ef</c> 生成/更新迁移时使用。设计时只需要拿到一个能构建模型的上下文，
    /// 不会真的连数据库，因此连接串只是占位；可用环境变量
    /// <c>BLAZEGATE_DESIGN_CONNECTION</c> 覆盖（部分命令如 <c>database update</c> 需要真实连接串）。
    /// </summary>
    public sealed class BlazeGateContextDesignTimeFactory : IDesignTimeDbContextFactory<BlazeGateContext>
    {
        /// <summary>
        /// 用占位连接串创建上下文，仅用于构建模型，命令执行期间不会连接数据库。
        /// </summary>
        public BlazeGateContext CreateDbContext(string[] args)
        {
            var connectionString = Environment.GetEnvironmentVariable("BLAZEGATE_DESIGN_CONNECTION")
                ?? "Server=(localdb)\\MSSQLLocalDB;Database=BlazeGate;Trusted_Connection=True;TrustServerCertificate=True";

            var options = new DbContextOptionsBuilder<BlazeGateContext>()
                .UseSqlServer(connectionString, b => b.MigrationsAssembly("BlazeGate.Model"))
                .Options;

            return new BlazeGateContext(options);
        }
    }
}
