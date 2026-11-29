using BlazeGate.Model.JsonConverter;
using Microsoft.EntityFrameworkCore;
using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Json.Serialization;

namespace BlazeGate.Model.EFCore
{
    /// <summary>
    /// 客户端IP白名单
    /// </summary>
    [Index(nameof(ServiceId))]
    [Index(nameof(ServiceName))]
    [Table("ClientIpWhiteList")]
    [Comment("客户端IP白名单")]
    public class ClientIpWhiteList : BaseEntity
    {
        /// <summary>
        /// 服务ID
        /// </summary>
        [JsonConverter(typeof(LongToStringConverter))]
        public long ServiceId { get; set; }

        /// <summary>
        /// 服务名称
        /// </summary>
        [StringLength(64)]
        public string ServiceName { get; set; } = "";

        /// <summary>
        /// IP或IP组，支持单个IP、CIDR、区间和通配符
        /// </summary>
        [StringLength(256)]
        public string Address { get; set; } = "";
    }
}
