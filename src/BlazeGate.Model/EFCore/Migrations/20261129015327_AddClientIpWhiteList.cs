using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlazeGate.Model.EFCore.Migrations
{
    /// <inheritdoc />
    public partial class AddClientIpWhiteList : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "ClientIpWhiteList",
                columns: table => new
                {
                    Id = table.Column<long>(type: "bigint", nullable: false),
                    ServiceId = table.Column<long>(type: "bigint", nullable: false),
                    ServiceName = table.Column<string>(type: "nvarchar(64)", maxLength: 64, nullable: false),
                    Address = table.Column<string>(type: "nvarchar(256)", maxLength: 256, nullable: false),
                    CreateTime = table.Column<DateTime>(type: "dateTime", nullable: false, comment: "创建时间"),
                    UpdateTime = table.Column<DateTime>(type: "dateTime", nullable: false, comment: "更新时间")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ClientIpWhiteList", x => x.Id);
                },
                comment: "客户端IP白名单");

            migrationBuilder.CreateIndex(
                name: "IX_ClientIpWhiteList_ServiceId",
                table: "ClientIpWhiteList",
                column: "ServiceId");

            migrationBuilder.CreateIndex(
                name: "IX_ClientIpWhiteList_ServiceName",
                table: "ClientIpWhiteList",
                column: "ServiceName");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ClientIpWhiteList");
        }
    }
}
