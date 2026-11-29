using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlazeGate.Model.EFCore.Migrations
{
    /// <inheritdoc />
    public partial class init15 : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ServiceDestinationMetric",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false)
                        .Annotation("SqlServer:Identity", "1, 1"),
                    ServiceName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false, comment: "服务名称"),
                    Destination = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false, comment: "目标节点地址"),
                    NodeId = table.Column<string>(type: "nvarchar(128)", maxLength: 128, nullable: false, comment: "网关节点标识"),
                    BucketTime = table.Column<DateTime>(type: "dateTime", nullable: false, comment: "时间桶起始时间(UTC)"),
                    BucketMinutes = table.Column<int>(type: "int", nullable: false, comment: "时间桶大小(分钟)，1=原始分钟桶，60=小时桶"),
                    RequestCount = table.Column<long>(type: "bigint", nullable: false, comment: "请求数"),
                    ClientErrorCount = table.Column<long>(type: "bigint", nullable: false, comment: "4xx 响应数"),
                    ServerErrorCount = table.Column<long>(type: "bigint", nullable: false, comment: "5xx 响应数"),
                    TotalDurationUs = table.Column<long>(type: "bigint", nullable: false, comment: "总耗时(微秒)"),
                    MaxDurationUs = table.Column<long>(type: "bigint", nullable: false, comment: "最大耗时(微秒)"),
                    Le10 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时<=10ms 的请求数"),
                    Le25 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时<=25ms 的请求数"),
                    Le50 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时<=50ms 的请求数"),
                    Le100 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时<=100ms 的请求数"),
                    Le200 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时<=200ms 的请求数"),
                    Le500 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时<=500ms 的请求数"),
                    Le1000 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时<=1000ms 的请求数"),
                    Le2000 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时<=2000ms 的请求数"),
                    Le5000 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时<=5000ms 的请求数"),
                    Gt5000 = table.Column<long>(type: "bigint", nullable: false, comment: "耗时>5000ms 的请求数")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServiceDestinationMetric", x => x.Id);
                },
                comment: "服务目标节点指标表");

            migrationBuilder.CreateIndex(
                name: "IX_ServiceDestinationMetric_BucketTime_BucketMinutes",
                table: "ServiceDestinationMetric",
                columns: new[] { "BucketTime", "BucketMinutes" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceDestinationMetric_ServiceName_BucketTime",
                table: "ServiceDestinationMetric",
                columns: new[] { "ServiceName", "BucketTime" });

            migrationBuilder.CreateIndex(
                name: "IX_ServiceDestinationMetric_ServiceName_Destination_NodeId_BucketTime_BucketMinutes",
                table: "ServiceDestinationMetric",
                columns: new[] { "ServiceName", "Destination", "NodeId", "BucketTime", "BucketMinutes" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ServiceDestinationMetric");
        }
    }
}
