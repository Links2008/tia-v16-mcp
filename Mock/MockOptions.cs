using System;
using System.IO;

namespace SiemensMCPServer.Mock
{
    internal sealed class MockOptions
    {
        public string Workspace { get; private set; } = "";
        public bool AllowWrites { get; private set; }
        public MockPanel? Panel { get; private set; }
        public static MockOptions Parse(string[] args)
        {
            var options = new MockOptions(); bool enabled = false;
            for (int index = 0; index < args.Length; index++)
            {
                if (args[index] == "--mock" && !enabled) enabled = true;
                else if (args[index] == "--allow-writes" && !options.AllowWrites) options.AllowWrites = true;
                else if (args[index] == "--workspace" && options.Workspace.Length == 0 && index + 1 < args.Length)
                    options.Workspace = args[++index];
                else if (args[index] == "--panel" && options.Panel == null && index + 1 < args.Length)
                    options.Panel = MockPanel.Get(args[++index]);
                else throw new ArgumentException("[模拟] 未知或重复参数：" + args[index]);
            }
            if (!enabled || string.IsNullOrWhiteSpace(options.Workspace) || !Path.IsPathFullyQualified(options.Workspace))
                throw new ArgumentException("必须显式使用 --mock --workspace <绝对目录>；模拟宿主不会自动连接博途。");
            options.Workspace = Path.GetFullPath(options.Workspace);
            if (new DirectoryInfo(options.Workspace).Parent == null)
                throw new ArgumentException("[模拟] 工作区不能是磁盘根目录。");
            return options;
        }
    }
}
