using System.Diagnostics;
using System.Text;
using SvcSystems.AI.AgentClientProtocol.Transport;
using Xunit;

namespace SvcSystems.AI.AgentClientProtocol.Tests;

public sealed class TransportBufferingTests
{
    [Fact]
    public async Task StdioFrameReaderEnforcesByteLimitBeforeNewline()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("123456789"));

        var exception = await Assert.ThrowsAsync<ProtocolException>(async () =>
        {
            await foreach (var _ in StdioTransport.ReadFramesAsync(input, maximumFrameBytes: 8, TestContext.Current.CancellationToken)) { }
        });

        Assert.Contains("8 byte limit", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StdioFrameReaderAcceptsExactLimitAndCrLf()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("12345\r\n{}\n"));

        var frames = new List<string>();
        await foreach (var frame in StdioTransport.ReadFramesAsync(input, maximumFrameBytes: 5, TestContext.Current.CancellationToken))
        {
            frames.Add(Encoding.UTF8.GetString(frame.Span));
        }

        Assert.Equal(["12345", "{}"], frames);
    }

    [Fact]
    public async Task StdioFrameReaderSkipsBlankLines()
    {
        // Agents sometimes emit a blank line as a keepalive. It carries no frame and must not
        // reach the JSON parser, which would fail the whole connection.
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("\n\r\n{\"a\":1}\n\n{\"b\":2}\n"));

        var frames = new List<string>();
        await foreach (var frame in StdioTransport.ReadFramesAsync(input, maximumFrameBytes: 1024, TestContext.Current.CancellationToken))
        {
            frames.Add(Encoding.UTF8.GetString(frame.Span));
        }

        Assert.Equal(["{\"a\":1}", "{\"b\":2}"], frames);
    }

    [Fact]
    public async Task StdioFrameReaderSkipsATrailingBlankLineAtEndOfStream()
    {
        using var input = new MemoryStream(Encoding.UTF8.GetBytes("{\"a\":1}\n\n"));

        var frames = new List<string>();
        await foreach (var frame in StdioTransport.ReadFramesAsync(input, maximumFrameBytes: 1024, TestContext.Current.CancellationToken))
        {
            frames.Add(Encoding.UTF8.GetString(frame.Span));
        }

        Assert.Equal(["{\"a\":1}"], frames);
    }

    [Fact]
    public void SessionUpdateQueueFailsInsteadOfGrowingOrDroppingUpdates()
    {
        var session = new Session(null!, "session-1", maximumBufferedUpdates: 1);

        Assert.True(session.Publish(new CurrentModeUpdate { CurrentModeId = "first" }));
        Assert.False(session.Publish(new CurrentModeUpdate { CurrentModeId = "second" }));
        Assert.False(session.Publish(new CurrentModeUpdate { CurrentModeId = "third" }));
    }

    [Fact]
    public void ProcessEnvironmentCanClearInheritedValuesAndApplyAnAllowlist()
    {
        var startInfo = new ProcessStartInfo();
        startInfo.Environment["ACP_TEST_INHERITED"] = "inherited";
        startInfo.Environment["ACP_TEST_OVERRIDE"] = "inherited";

        ProcessEnvironment.Apply(
            startInfo,
            inheritEnvironment: false,
            environment: new Dictionary<string, string?>
            {
                ["ACP_TEST_OVERRIDE"] = "explicit",
                ["ACP_TEST_REMOVED"] = null,
            });

        Assert.False(startInfo.Environment.ContainsKey("ACP_TEST_INHERITED"));
        Assert.Equal("explicit", startInfo.Environment["ACP_TEST_OVERRIDE"]);
        Assert.False(startInfo.Environment.ContainsKey("ACP_TEST_REMOVED"));
    }

    [Fact]
    public void ProcessEnvironmentPreservesInheritedValuesWhenEnabled()
    {
        var startInfo = new ProcessStartInfo();
        startInfo.Environment["ACP_TEST_INHERITED"] = "inherited";
        startInfo.Environment["ACP_TEST_OVERRIDE"] = "inherited";

        ProcessEnvironment.Apply(
            startInfo,
            inheritEnvironment: true,
            environment: new Dictionary<string, string?>
            {
                ["ACP_TEST_OVERRIDE"] = "explicit",
            });

        Assert.Equal("inherited", startInfo.Environment["ACP_TEST_INHERITED"]);
        Assert.Equal("explicit", startInfo.Environment["ACP_TEST_OVERRIDE"]);
    }

    [Fact(DisableParallelization = true)]
    public async Task StdioTransportCanLaunchWithOnlyExplicitEnvironment()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This process-environment test uses the Windows command interpreter.");
            return;
        }

        const string variableName = "ACP_TEST_PROCESS_ENVIRONMENT_SENTINEL";
        var originalValue = Environment.GetEnvironmentVariable(variableName);
        Environment.SetEnvironmentVariable(variableName, "must-not-be-inherited");

        try
        {
            var commandInterpreter = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.System),
                "cmd.exe");
            var processOptions = new ProcessOptions
            {
                FileName = commandInterpreter,
                Arguments = ["/d", "/c", $"if defined {variableName} (echo inherited) else (echo absent)"],
                InheritEnvironment = false,
                Environment = new Dictionary<string, string?>
                {
                    ["SystemRoot"] = Environment.GetEnvironmentVariable("SystemRoot"),
                },
            };
            await using var transport = await StdioTransport.StartAsync(
                processOptions,
                TestContext.Current.CancellationToken);
            await using var frames = transport.ReceiveAsync(TestContext.Current.CancellationToken)
                .GetAsyncEnumerator(TestContext.Current.CancellationToken);

            Assert.True(await frames.MoveNextAsync());
            Assert.Equal("absent", Encoding.UTF8.GetString(frames.Current.Span));
        }
        finally
        {
            Environment.SetEnvironmentVariable(variableName, originalValue);
        }
    }

    [Fact]
    public async Task StdioTransportRejectsMissingExecutable()
    {
        var exception = await Assert.ThrowsAsync<ArgumentException>(async () =>
            await StdioTransport.StartAsync(
                new ProcessOptions { FileName = " " },
                TestContext.Current.CancellationToken));

        Assert.Equal("options", exception.ParamName);
    }

    [Fact]
    public async Task StdioTransportRejectsNonPositiveFrameLimit()
    {
        var exception = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await StdioTransport.StartAsync(
                new ProcessOptions { FileName = "agent", MaximumMessageBytes = 0 },
                TestContext.Current.CancellationToken));

        Assert.Equal("options", exception.ParamName);
    }

    [Fact]
    public async Task StdioTransportWrapsStartupFailures()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"acp-missing-agent-{Guid.NewGuid():N}.exe");

        var exception = await Assert.ThrowsAsync<ProcessException>(async () =>
            await StdioTransport.StartAsync(
                new ProcessOptions { FileName = missing },
                TestContext.Current.CancellationToken));

        Assert.Contains("Failed to start", exception.Message, StringComparison.Ordinal);
        Assert.NotNull(exception.InnerException);
    }
}
