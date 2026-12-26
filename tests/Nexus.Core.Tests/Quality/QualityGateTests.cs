using Nexus.Core.Quality;

namespace Nexus.Core.Tests.Quality;

public sealed class QualityGateTests
{
    [Fact]
    public async Task RunAsync_CompileAndTestPass_ReturnsPassed()
    {
        var gate = new QualityGate((workDir, args, ct) => Task.FromResult((0, $"{args[0]} ok")));

        var result = await gate.RunAsync("/wt/auth", CancellationToken.None);

        Assert.True(result.Passed);
    }

    [Fact]
    public async Task RunAsync_CompileFails_ReturnsFailedWithoutRunningTest()
    {
        var testRan = false;
        var gate = new QualityGate((workDir, args, ct) =>
        {
            if (args[0] == "test") testRan = true;
            return Task.FromResult(args[0] == "compile" ? (1, "cannot find symbol") : (0, ""));
        });

        var result = await gate.RunAsync("/wt/auth", CancellationToken.None);

        Assert.False(result.Passed);
        Assert.Contains("cannot find symbol", result.Log);
        Assert.False(testRan, "mvn test must not run when compile already failed");
    }

    [Fact]
    public async Task RunAsync_TestFails_ReturnsFailed()
    {
        var gate = new QualityGate((workDir, args, ct) =>
            Task.FromResult(args[0] == "compile" ? (0, "") : (1, "1 test failed")));

        var result = await gate.RunAsync("/wt/auth", CancellationToken.None);

        Assert.False(result.Passed);
        Assert.Contains("1 test failed", result.Log);
    }

    [Fact]
    public async Task RunAsync_PassesWorktreePathToRunner()
    {
        string? seenPath = null;
        var gate = new QualityGate((workDir, args, ct) => { seenPath = workDir; return Task.FromResult((0, "")); });

        await gate.RunAsync("/wt/booking", CancellationToken.None);

        Assert.Equal("/wt/booking", seenPath);
    }
}

public sealed class QualityGateKeyLinesTests
{
    [Fact]
    public async Task FailedCompile_LogLeadsWithErrorLines_NotMavenHelpTail()
    {
        const string mvn = """
            [INFO] Scanning for projects...
            [INFO] BUILD FAILURE
            [ERROR] COMPILATION ERROR :
            [ERROR] /w/src/main/java/com/example/A.java:[3,9] cannot find symbol
            [ERROR] Failed to execute goal org.apache.maven.plugins:maven-compiler-plugin:3.13.0:compile
            [ERROR] -> [Help 1]
            [ERROR] 
            [ERROR] To see the full stack trace of the errors, re-run Maven with the -e switch.
            [ERROR] [Help 1] http://cwiki.apache.org/confluence/display/MAVEN/MojoFailureException
            """;
        var gate = new Nexus.Core.Quality.QualityGate((_, _, _) => Task.FromResult((1, mvn)));

        var log = (await gate.RunAsync("w", default)).Log;

        Assert.Contains("A.java:[3,9] cannot find symbol", log);
        Assert.DoesNotContain("Help 1", log);
        Assert.DoesNotContain("[INFO]", log);
    }

    [Fact]
    public void KeyLines_NothingMatched_KeepsFullOutput() =>
        Assert.Equal("weird output", Nexus.Core.Quality.QualityGate.KeyLines("weird output"));
}
