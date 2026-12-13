using System;
using System.IO;
using SiemensMCPServer.Mock;
using Xunit;

public sealed class MockOptionsTests
{
    [Fact] public void SimulationRequiresExplicitFlagAndWorkspace()
    {
        Assert.Throws<ArgumentException>(() => MockOptions.Parse(Array.Empty<string>()));
        Assert.Throws<ArgumentException>(() => MockOptions.Parse(new[] { "--mock" }));
        Assert.Throws<ArgumentException>(() => MockOptions.Parse(new[] { "--workspace", Path.GetTempPath() }));
    }
    [Fact] public void OptionsDoNotCreateDirectoriesOrEnableWritesByDefault()
    {
        var root = Path.Combine(Path.GetTempPath(), "mock-options-" + Guid.NewGuid().ToString("N"));
        var options = MockOptions.Parse(new[] { "--mock", "--workspace", root });
        Assert.Equal(Path.GetFullPath(root), options.Workspace);
        Assert.False(options.AllowWrites);
        Assert.False(Directory.Exists(root));
    }
    [Fact] public void NativeOptionsAndRelativeWorkspacesAreRejected()
    {
        Assert.Throws<ArgumentException>(() => MockOptions.Parse(new[] { "--mock", "--workspace", "relative" }));
        Assert.Throws<ArgumentException>(() => MockOptions.Parse(new[] { "--mock", "--workspace", Path.GetTempPath(), "--tia-version=V16" }));
        Assert.Throws<ArgumentException>(() => MockOptions.Parse(new[] { "--mock", "--workspace", Path.GetTempPath(), "--workspace", Path.GetTempPath() }));
    }
}
