using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace BlazeGate.Model.EFCore.Migrations
{
    /// <inheritdoc />
    public partial class AddDistributedCacheExpiresAtIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            // 手工执行过 dotnet sql-cache create 的库里已经有同名索引，直接 CREATE 会让升级迁移失败、
            // 进而导致启动时 Database.Migrate() 报错，所以只在缺少“以 ExpiresAtTime 为首列的索引”时创建
            migrationBuilder.Sql(
                """
                IF NOT EXISTS (
                    SELECT 1
                    FROM sys.indexes i
                    INNER JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                    INNER JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                    WHERE i.object_id = OBJECT_ID(N'[dbo].[DistributedCache]')
                      AND i.type IN (1, 2)
                      AND ic.key_ordinal = 1
                      AND c.name = N'ExpiresAtTime')
                    CREATE NONCLUSTERED INDEX [Index_ExpiresAtTime] ON [dbo].[DistributedCache] ([ExpiresAtTime]);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(
                """
                IF EXISTS (
                    SELECT 1 FROM sys.indexes
                    WHERE object_id = OBJECT_ID(N'[dbo].[DistributedCache]')
                      AND name = N'Index_ExpiresAtTime')
                    DROP INDEX [Index_ExpiresAtTime] ON [dbo].[DistributedCache];
                """);
        }
    }
}
