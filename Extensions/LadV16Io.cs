using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace SiemensMCPServer.Extensions
{
    // Shared by the tag builder, the sheet audit and the trace reader. Keep physical
    // line numbers even for Excel's sep= directive and embedded newlines.
    internal static class LadV16Io
    {
        private static char Delimiter(string text, int start)
        {
            int commas = 0, semis = 0, tabs = 0;
            bool quoted = false;
            for (int i = start; i < text.Length; i++)
            {
                char ch = text[i];
                if (ch == '"') quoted = !quoted;
                else if (!quoted)
                {
                    if (ch == '\n') break;
                    if (ch == ',') commas++;
                    if (ch == ';') semis++;
                    if (ch == '\t') tabs++;
                }
            }
            if (semis > commas && semis >= tabs) return ';';
            return tabs > commas && tabs > semis ? '\t' : ',';
        }

        internal static List<(int lineNo, string[] cols)> ParseCsvRows(string text, int maxRows = 16385)
        {
            string clean = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
            int line = 1, start = 0;
            while (start < clean.Length)
            {
                int end = clean.IndexOf('\n', start);
                if (end < 0) break;
                if (!string.IsNullOrWhiteSpace(clean.Substring(start, end - start))) break;
                start = end + 1;
                line++;
            }
            char delimiter;
            if (clean.Length - start >= 6 && string.Compare(clean, start, "sep=", 0, 4, StringComparison.OrdinalIgnoreCase) == 0 &&
                ",;\t".IndexOf(clean[start + 4]) >= 0 && clean[start + 5] == '\n')
            {
                delimiter = clean[start + 4];
                start += 6;
                line++;
            }
            else delimiter = Delimiter(clean, start);

            var rows = new List<(int, string[])>();
            var row = new List<string>();
            var cell = new StringBuilder();
            bool quoted = false, closed = false, atStart = true;
            int firstLine = line;
            for (int i = start; i <= clean.Length; i++)
            {
                if (i == clean.Length && quoted)
                    throw new ArgumentException($"CSV 第 {firstLine} 行第 {row.Count + 1} 列的双引号未闭合。");
                char ch = i == clean.Length ? '\n' : clean[i];
                if (quoted)
                {
                    if (ch == '"')
                    {
                        if (i + 1 < clean.Length && clean[i + 1] == '"') { cell.Append('"'); i++; }
                        else { quoted = false; closed = true; }
                    }
                    else
                    {
                        if (ch == '\n') line++;
                        cell.Append(ch);
                    }
                }
                else if (ch == delimiter || ch == '\n')
                {
                    if (row.Count >= 16384) throw new ArgumentException($"CSV 第 {firstLine} 行超过 16384 列。");
                    row.Add(cell.ToString().Trim());
                    cell.Clear();
                    atStart = true;
                    closed = false;
                    if (ch != '\n') continue;
                    if (row.Any(c => c.Length != 0))
                    {
                        if (rows.Count >= maxRows) throw new ArgumentException($"CSV 记录过多，含表头最多 {maxRows} 行。");
                        rows.Add((firstLine, row.ToArray()));
                    }
                    row.Clear();
                    firstLine = ++line;
                }
                else if (closed)
                {
                    if (!char.IsWhiteSpace(ch))
                        throw new ArgumentException($"CSV 第 {line} 行第 {row.Count + 1} 列的结束引号后有多余字符。");
                }
                else if (ch == '"' && atStart)
                {
                    quoted = true;
                    atStart = false;
                }
                else
                {
                    // Keep unquoted inch marks (e.g. Valve 2") intact.
                    if (!char.IsWhiteSpace(ch)) atStart = false;
                    cell.Append(ch);
                }
            }
            return rows;
        }

        internal static string? ColumnRole(string header) =>
            header.Trim().TrimStart('\uFEFF').Replace(" ", "").Replace("_", "").ToLowerInvariant() switch
            {
                "symbol" or "symbolname" or "name" or "tag" or "tagname" or "变量" or "变量名" or "变量名称" or
                    "名称" or "符号" or "符号名" or "符号名称" or "标签" or "标签名" => "symbol",
                "address" or "logicaladdress" or "plcaddress" or "addr" or "io" or "地址" or "点位" or "通道" or
                    "变量地址" or "逻辑地址" or "plc地址" => "address",
                "datatype" or "type" or "数据类型" or "类型" or "变量类型" => "type",
                "comment" or "description" or "desc" or "note" or "label" or "注释" or "描述" or "说明" or "备注" => "comment",
                "externalaccessible" or "外部可访问" => "externalAccessible",
                "externalvisible" or "外部可见" => "externalVisible",
                "externalwritable" or "外部可写" => "externalWritable",
                "kind" or "iokind" or "点位类型" or "信号类型" => "kind",
                "invert" or "取反" => "invert",
                "debouncems" or "去抖ms" => "debounceMs",
                "scalemin" or "量程下限" => "scaleMin",
                "scalemax" or "量程上限" => "scaleMax",
                _ => null
            };

        internal static Dictionary<string, int> Columns((int lineNo, string[] cols) header)
        {
            var columns = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < header.cols.Length; i++)
            {
                string? role = ColumnRole(header.cols[i]);
                if (role == null) continue;
                if (columns.TryGetValue(role, out int previous))
                    throw new ArgumentException($"CSV 第 {header.lineNo} 行第 {previous + 1}、{i + 1} 列均为 {role}，请只保留一列。");
                columns.Add(role, i);
            }
            return columns;
        }

        internal static void CheckWidth((int lineNo, string[] cols) row, int width)
        {
            if (row.cols.Length > width && row.cols.Skip(width).Any(c => c != ""))
                throw new ArgumentException($"CSV 第 {row.lineNo} 行超过 {width} 列。含分隔符的字段请用双引号包围。");
        }

        // TIA and German electrical drawings can describe the same bit as
        // %I1.0, IX001.0, E1.0 or %EX1.0. Never guess a missing width or bit.
        internal static string NormalizeAddress(string? raw)
        {
            string text = (raw ?? "").Trim().ToUpperInvariant();
            if (!LadV16ProductionAudit.TryParseMemoryBitRange(text, out char area, out long lo, out long hi))
                return text;
            string width = (hi - lo + 1) switch { 8 => "B", 16 => "W", 32 => "D", 64 => "L", _ => "" };
            return "%" + area + width + (lo / 8).ToString(CultureInfo.InvariantCulture)
                + (lo == hi ? "." + (lo % 8).ToString(CultureInfo.InvariantCulture) : "")
                + (text.EndsWith(":P", StringComparison.Ordinal) ? ":P" : "");
        }

        internal static void RequireWidth(string name, string type, string address, long width)
        {
            int bits = ScalarBits(type);
            if (bits != 0 && bits != width)
                throw new ArgumentException($"变量 {name} 的类型 {type} 需要 {bits} 位，地址 {address} 对应 {width} 位。请核对地址和数据类型。");
        }

        internal static int ScalarBits(string type) => type.Trim().ToUpperInvariant() switch {
            "BOOL" => 1, "BYTE" or "SINT" or "USINT" or "CHAR" => 8,
            "WORD" or "INT" or "UINT" or "WCHAR" or "DATE" or "S5TIME" => 16,
            "DWORD" or "DINT" or "UDINT" or "REAL" or "TIME" or "TOD" or "TIME_OF_DAY" => 32,
            "LWORD" or "LINT" or "ULINT" or "LREAL" or "LTIME" or "LTOD" or "LDT" or
            "LTIME_OF_DAY" or "LDATE_AND_TIME" or "DATE_AND_TIME" or "DT" => 64,
            "DTL" => 96, _ => 0
        };

        internal static string StripPeripheralSuffix(string address) =>
            address.EndsWith(":P", StringComparison.OrdinalIgnoreCase) ? address.Substring(0, address.Length - 2) : address;
    }
}
