using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlazeGate.Model.EFCore.Migrations
{
    /// <summary>
    /// 时延直方图在 5 秒之上补齐 10/30/60 秒三档，溢出桶变为 &gt;60000ms，
    /// 避免耗时刚过 5 秒的尾部流量全部挤在溢出桶里、让 P95 只能显示成 5000。
    /// </summary>
    public partial class AddSlowLatencyBuckets : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 历史 Gt5000（>5000ms）无法再细分，统一并入首个新增桶 Le10000（按 5~10 秒处理）：
            // 这样旧数据的 P95 落在 5000~10000 之间，而不是一刀切成 ≥60 秒。
            foreach (var table in new[] { "ServiceRequestMetric", "ServiceDestinationMetric", "ServiceClientIpMetric" })
            {
                migrationBuilder.AddColumn<long>(
                    name: "Le10000",
                    table: table,
                    type: "bigint",
                    nullable: false,
                    defaultValue: 0L,
                    comment: "耗时<=10000ms 的请求数");

                migrationBuilder.AddColumn<long>(
                    name: "Le30000",
                    table: table,
                    type: "bigint",
                    nullable: false,
                    defaultValue: 0L,
                    comment: "耗时<=30000ms 的请求数");

                migrationBuilder.AddColumn<long>(
                    name: "Le60000",
                    table: table,
                    type: "bigint",
                    nullable: false,
                    defaultValue: 0L,
                    comment: "耗时<=60000ms 的请求数");

                migrationBuilder.AddColumn<long>(
                    name: "Gt60000",
                    table: table,
                    type: "bigint",
                    nullable: false,
                    defaultValue: 0L,
                    comment: "耗时>60000ms 的请求数");

                migrationBuilder.Sql($"UPDATE [{table}] SET [Le10000] = [Le10000] + [Gt5000];");

                migrationBuilder.DropColumn(
                    name: "Gt5000",
                    table: table);
            }
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // 回退时把 5 秒以上的所有桶重新合并回 Gt5000
            foreach (var table in new[] { "ServiceRequestMetric", "ServiceDestinationMetric", "ServiceClientIpMetric" })
            {
                migrationBuilder.AddColumn<long>(
                    name: "Gt5000",
                    table: table,
                    type: "bigint",
                    nullable: false,
                    defaultValue: 0L,
                    comment: "耗时>5000ms 的请求数");

                migrationBuilder.Sql(
                    $"UPDATE [{table}] SET [Gt5000] = [Le10000] + [Le30000] + [Le60000] + [Gt60000];");

                migrationBuilder.DropColumn(
                    name: "Le10000",
                    table: table);

                migrationBuilder.DropColumn(
                    name: "Le30000",
                    table: table);

                migrationBuilder.DropColumn(
                    name: "Le60000",
                    table: table);

                migrationBuilder.DropColumn(
                    name: "Gt60000",
                    table: table);
            }
        }
    }
}
