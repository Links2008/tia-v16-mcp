using System.Text.Json;

namespace SiemensMCPServer.Mcp
{
    internal static class JsonDefaults
    {
        public static readonly JsonSerializerOptions Options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, AllowDuplicateProperties = false };
        /// <summary>
        /// MCP 协议线缆紧凑序列化配置（无缩进空白），显著降低大 XML/交叉引用响应体积并减轻客户端上下文与桥接帧长压力。
        /// </summary>
        public static readonly JsonSerializerOptions WireOptions = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false, AllowDuplicateProperties = false };
        public static readonly JsonDocumentOptions DocumentOptions = new JsonDocumentOptions { AllowDuplicateProperties = false };
    }
}
