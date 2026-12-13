using System;
using System.Collections.Generic;
using System.Linq;

namespace SiemensMCPServer.Mcp
{
    internal sealed class ExtensionPlanBinding
    {
        public string Module = "", Generation = "", Route = "", Hash = "";
        public DateTime ExpiresUtc = DateTime.MaxValue;
    }
    internal sealed class ExtensionPlanStore
    {
        private readonly Dictionary<string, ExtensionPlanBinding> plans = new Dictionary<string, ExtensionPlanBinding>();
        public void Add(string id, ExtensionPlanBinding plan)
        {
            foreach (var expired in plans.Where(item => DateTime.UtcNow >= item.Value.ExpiresUtc).Select(item => item.Key).ToArray()) plans.Remove(expired);
            plans.Add(id, plan);
        }
        public void Clear() => plans.Clear();
        public void Prune(Func<string, ExtensionPlanBinding, bool> isPending)
        {
            foreach (var id in plans.Where(item => !isPending(item.Key, item.Value)).Select(item => item.Key).ToArray()) plans.Remove(id);
        }
        public ExtensionPlanBinding Take(string id, string hash, Func<string, string> generation)
        {
            if (!plans.TryGetValue(id, out var plan)) throw new InvalidOperationException("Unknown or invalidated extension plan; preview again.");
            if (DateTime.UtcNow >= plan.ExpiresUtc) { plans.Remove(id); throw new InvalidOperationException("Extension preview expired; preview again."); }
            if (plan.Hash != hash || generation(plan.Module) != plan.Generation) throw new InvalidOperationException("Extension generation or candidate hash changed; preview again.");
            plans.Remove(id); return plan;
        }
    }
}
