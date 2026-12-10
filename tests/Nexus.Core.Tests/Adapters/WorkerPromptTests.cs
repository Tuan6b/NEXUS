using Nexus.Core.Adapters;

namespace Nexus.Core.Tests.Adapters;

public sealed class WorkerPromptTests
{
    [Fact]
    public void Build_NamesContractFiles_AndMarksTestReadOnly()
    {
        var prompt = WorkerPrompt.Build(new AgentTask("auth", "do it", ["src/**"], "wt",
            InterfacePath: "src/main/java/IAuth.java", TestPath: "src/test/java/AuthTest.java"));

        Assert.Contains("Interface to implement: src/main/java/IAuth.java", prompt);
        Assert.Contains("READ-ONLY", prompt);
        Assert.Contains("src/test/java/AuthTest.java", prompt);
    }
}
