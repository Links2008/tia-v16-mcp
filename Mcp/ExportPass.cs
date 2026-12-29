using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace SiemensMCPServer.Mcp
{
    // One synchronous traversal on the owning STA. Never stored on a plan or session.
    internal sealed class ExportPass
    {
        private readonly Dictionary<object, byte[]> templates = new Dictionary<object, byte[]>();
        private long bytes;
        public readonly Stopwatch Clock = Stopwatch.StartNew();
        public int Enumerations { get; private set; }
        public int NativeExports { get; set; }
        public int Reused { get; private set; }
        public void CountEnumerations(int count) => Enumerations += count;

        public List<KeyValuePair<string,object>> Capture(Func<List<KeyValuePair<string,object>>> read)
        {
            Enumerations++;
            var children = read();
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var child in children)
                if (!seen.Add(child.Key)) throw new InvalidOperationException("Ambiguous child names.");
            return children;
        }
        public void Remember(object node, byte[] xml)
        {
            if (bytes + xml.Length > 16 * 1024 * 1024)
                throw new InvalidOperationException("目标画面及标签清单的原生导出超过 16 MiB。");
            templates.Add(node, (byte[])xml.Clone());
            bytes += xml.Length;
        }
        public bool TryRead(object node, out byte[] data)
        {
            if (!templates.TryGetValue(node, out data)) return false;
            Reused++;
            return true;
        }
    }

    internal sealed class CompileMessages
    {
        private readonly List<object> errors = new List<object>(), warnings = new List<object>(), others = new List<object>();
        private readonly List<object> errorDetails = new List<object>(), warningDetails = new List<object>();
        public int Count { get; private set; }
        private bool missingStartScreen;
        public void Add(string state, object row, bool hasDescription = true, string? description = null)
        {
            Count++;
            if (state == "Error" && !missingStartScreen && !string.IsNullOrWhiteSpace(description))
                missingStartScreen = IsMissingStartScreen(description!);
            var list = state == "Error" ? errors : state == "Warning" ? warnings : others;
            if (list.Count < 5000) list.Add(row);
            if (hasDescription && list != others)
            {
                var details = state == "Error" ? errorDetails : warningDetails;
                if (details.Count < 20) details.Add(row);
            }
        }
        // Basic and Mobile/Comfort report different messages for the same missing runtime setting.
        private static bool IsMissingStartScreen(string description)
        {
            bool Contains(string value) => description.IndexOf(value, StringComparison.OrdinalIgnoreCase) >= 0;
            return Contains("No start screen defined") || Contains("start screen has not been configured") ||
                (Contains("起始画面") || Contains("启动画面") || Contains("开始画面")) &&
                (Contains("未定义") || Contains("未组态") || Contains("未配置") || Contains("没有组态") || Contains("已删除"));
        }
        public object[] RecoveryActions() => !missingStartScreen ? Array.Empty<object>() : new object[] {
            new { code = "hmi_start_screen_missing", requiresManualSelection = true,
                action = "在 WinCC 的目标 HMI → 运行系统设置 → 起始画面中选择已有画面，再重新编译 HMI。导入画面不会自动指定起始画面。",
                actionEn = "In the target HMI's WinCC Runtime settings, choose an existing Start screen and recompile the HMI. Importing a screen does not select it as the start screen." }
        };
        public object[] Ordered() => errors.Concat(warnings).Concat(others).Take(5000).ToArray();
        public object[] Important() => errorDetails.Concat(warningDetails).Take(20).ToArray();
    }
}
