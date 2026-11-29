using System.Net;
using System.Net.Sockets;

namespace BlazeGate.Model.Network
{
    /// <summary>
    /// 客户端 IP 白名单匹配器。构造时把所有条目编译成排序并合并后的数值区间，
    /// 请求热路径只做一次二分查找，不产生额外分配。
    /// 支持单个 IP、CIDR、区间和通配符，IPv4 与 IPv6 均可。
    /// </summary>
    public sealed class ClientIpWhitelistMatcher
    {
        /// <summary>
        /// 不匹配任何 IP 的空匹配器。
        /// </summary>
        public static readonly ClientIpWhitelistMatcher Empty = new([], [], [], []);

        private static readonly char[] TokenSeparators = [',', '，', ';', '；', '|', ' ', '\t', '\r', '\n'];

        private readonly UInt128[] v4Starts;
        private readonly UInt128[] v4Ends;
        private readonly UInt128[] v6Starts;
        private readonly UInt128[] v6Ends;

        private ClientIpWhitelistMatcher(UInt128[] v4Starts, UInt128[] v4Ends, UInt128[] v6Starts, UInt128[] v6Ends)
        {
            this.v4Starts = v4Starts;
            this.v4Ends = v4Ends;
            this.v6Starts = v6Starts;
            this.v6Ends = v6Ends;
        }

        /// <summary>
        /// 是否没有任何有效条目。
        /// </summary>
        public bool IsEmpty => v4Starts.Length == 0 && v6Starts.Length == 0;

        /// <summary>
        /// 编译白名单条目。无法解析的条目会被忽略（保存前已通过 <see cref="IsValidEntry"/> 校验）。
        /// </summary>
        /// <param name="entries">白名单条目；每个字符串可以包含多个用逗号、分号或空白分隔的条目。</param>
        public static ClientIpWhitelistMatcher Create(IEnumerable<string> entries)
        {
            var v4 = new List<(UInt128 Start, UInt128 End)>();
            var v6 = new List<(UInt128 Start, UInt128 End)>();

            foreach (var entry in entries)
            {
                foreach (var token in Tokenize(entry))
                {
                    if (TryParseToken(token, out bool isV6, out UInt128 start, out UInt128 end))
                    {
                        (isV6 ? v6 : v4).Add((start, end));
                    }
                }
            }

            var (v4Starts, v4Ends) = Merge(v4);
            var (v6Starts, v6Ends) = Merge(v6);

            return new ClientIpWhitelistMatcher(v4Starts, v4Ends, v6Starts, v6Ends);
        }

        /// <summary>
        /// 校验一个白名单条目是否可以解析。允许多个条目用逗号、分号或空白分隔。
        /// </summary>
        /// <param name="entry">待校验的条目。</param>
        public static bool IsValidEntry(string entry)
        {
            bool any = false;

            foreach (var token in Tokenize(entry))
            {
                any = true;
                if (!TryParseToken(token, out _, out _, out _))
                {
                    return false;
                }
            }

            return any;
        }

        /// <summary>
        /// 判断客户端 IP 是否命中白名单。
        /// </summary>
        /// <param name="address">客户端 IP；为 null 时不匹配任何条目。</param>
        public bool IsMatch(IPAddress? address)
        {
            if (address is null)
            {
                return false;
            }

            // IPv4 映射到 IPv6 的地址还原为 IPv4，避免 ::ffff:10.0.0.1 与 10.0.0.1 被当成两个地址
            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            bool isV6 = address.AddressFamily == AddressFamily.InterNetworkV6;
            UInt128[] starts = isV6 ? v6Starts : v4Starts;
            if (starts.Length == 0)
            {
                return false;
            }

            UInt128 value = ToUInt128(address);

            // 二分查找最后一个 start <= value 的区间
            int low = 0, high = starts.Length - 1, index = -1;
            while (low <= high)
            {
                int middle = (low + high) >> 1;
                if (starts[middle] <= value)
                {
                    index = middle;
                    low = middle + 1;
                }
                else
                {
                    high = middle - 1;
                }
            }

            return index >= 0 && value <= (isV6 ? v6Ends : v4Ends)[index];
        }

        private static string[] Tokenize(string entry)
        {
            return string.IsNullOrEmpty(entry)
                ? []
                : entry.Split(TokenSeparators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }

        private static bool TryParseToken(string token, out bool isV6, out UInt128 start, out UInt128 end)
        {
            isV6 = false;
            start = 0;
            end = 0;

            if (string.IsNullOrWhiteSpace(token))
            {
                return false;
            }

            token = token.Trim();

            // CIDR：192.168.1.0/24、2001:db8::/32
            int slash = token.IndexOf('/');
            if (slash > 0)
            {
                if (!TryParseAddress(token[..slash], out isV6, out UInt128 value))
                {
                    return false;
                }

                if (!int.TryParse(token[(slash + 1)..], out int prefix))
                {
                    return false;
                }

                int bits = isV6 ? 128 : 32;
                if (prefix < 0 || prefix > bits)
                {
                    return false;
                }

                int hostBits = bits - prefix;
                UInt128 hostMask = hostBits == 0 ? 0 : hostBits >= 128 ? UInt128.MaxValue : (UInt128.One << hostBits) - 1;
                start = value & ~hostMask;
                end = hostBits >= 128 ? UInt128.MaxValue : start + hostMask;
                return true;
            }

            // 通配符：192.168.1.*、192.168.*.*、*
            if (token.Contains('*'))
            {
                string[] parts = token.Split('.');
                int fixedOctets = 0;
                while (fixedOctets < parts.Length && parts[fixedOctets] != "*")
                {
                    fixedOctets++;
                }

                for (int i = fixedOctets; i < parts.Length; i++)
                {
                    if (parts[i] != "*")
                    {
                        return false;
                    }
                }

                if (fixedOctets > 4)
                {
                    return false;
                }

                // 单独的 * 表示所有 IPv4
                if (fixedOctets == 0)
                {
                    start = 0;
                    end = uint.MaxValue;
                    return true;
                }

                if (fixedOctets == 4)
                {
                    return false;
                }

                string ipText = string.Join('.', parts.Select(p => p == "*" ? "0" : p));
                if (!TryParseAddress(ipText, out isV6, out UInt128 value) || isV6)
                {
                    return false;
                }

                int hostBits = (4 - fixedOctets) * 8;
                UInt128 hostMask = (UInt128.One << hostBits) - 1;
                start = value & ~hostMask;
                end = start + hostMask;
                return true;
            }

            // 区间：10.0.0.1-10.0.0.10、2001:db8::1-2001:db8::10
            int dash = token.IndexOf('-');
            if (dash > 0 && dash < token.Length - 1)
            {
                if (!TryParseAddress(token[..dash], out isV6, out UInt128 from))
                {
                    return false;
                }

                if (!TryParseAddress(token[(dash + 1)..], out bool toIsV6, out UInt128 to) || toIsV6 != isV6 || from > to)
                {
                    return false;
                }

                start = from;
                end = to;
                return true;
            }

            // 单个 IP
            if (!TryParseAddress(token, out isV6, out UInt128 single))
            {
                return false;
            }

            start = single;
            end = single;
            return true;
        }

        private static bool TryParseAddress(string text, out bool isV6, out UInt128 value)
        {
            isV6 = false;
            value = 0;

            if (!IPAddress.TryParse(text.Trim(), out IPAddress? address))
            {
                return false;
            }

            if (address.IsIPv4MappedToIPv6)
            {
                address = address.MapToIPv4();
            }

            isV6 = address.AddressFamily == AddressFamily.InterNetworkV6;
            if (!isV6 && address.AddressFamily != AddressFamily.InterNetwork)
            {
                return false;
            }

            value = ToUInt128(address);
            return true;
        }

        private static UInt128 ToUInt128(IPAddress address)
        {
            UInt128 value = 0;
            foreach (byte b in address.GetAddressBytes())
            {
                value = (value << 8) | b;
            }

            return value;
        }

        private static (UInt128[] Starts, UInt128[] Ends) Merge(List<(UInt128 Start, UInt128 End)> ranges)
        {
            if (ranges.Count == 0)
            {
                return ([], []);
            }

            ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));

            var starts = new List<UInt128>(ranges.Count);
            var ends = new List<UInt128>(ranges.Count);
            UInt128 currentStart = ranges[0].Start;
            UInt128 currentEnd = ranges[0].End;

            for (int i = 1; i < ranges.Count; i++)
            {
                var range = ranges[i];

                // 重叠或相邻的区间合并，减少二分查找的区间数量
                if (range.Start <= currentEnd || range.Start - currentEnd == 1)
                {
                    if (range.End > currentEnd)
                    {
                        currentEnd = range.End;
                    }
                }
                else
                {
                    starts.Add(currentStart);
                    ends.Add(currentEnd);
                    currentStart = range.Start;
                    currentEnd = range.End;
                }
            }

            starts.Add(currentStart);
            ends.Add(currentEnd);

            return (starts.ToArray(), ends.ToArray());
        }
    }
}
