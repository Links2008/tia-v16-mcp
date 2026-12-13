using System;
using System.Collections.Generic;
using System.Linq;

namespace SiemensMCPServer.Mock
{
    internal sealed record MockPanel(string Model, int Width, int Height)
    {
        internal const string DefaultModel = "TP700";
        internal static IReadOnlyList<MockPanel> Supported { get; } = Array.AsReadOnly(new[]
        {
            new MockPanel("KP400", 480, 272), new MockPanel("KTP400", 480, 272),
            new MockPanel("KP700", 800, 480), new MockPanel(DefaultModel, 800, 480),
            new MockPanel("KP900", 800, 480), new MockPanel("TP900", 800, 480),
            new MockPanel("KP1200", 1280, 800), new MockPanel("TP1200", 1280, 800),
            new MockPanel("KP1500", 1280, 800), new MockPanel("TP1500", 1280, 800),
            new MockPanel("TP1900", 1366, 768), new MockPanel("TP2200", 1920, 1080)
        });

        public string DeviceType => Model + " Comfort / synthetic";

        internal static MockPanel Get(string? model) =>
            Supported.SingleOrDefault(panel => panel.Model == (model ?? DefaultModel))
            ?? throw new ArgumentException("未知的经典 Comfort 模拟面板型号。可用型号：" + string.Join("、", Supported.Select(panel => panel.Model)));
    }
}
