using System.Text;
using FeatureFlow.Providers.Abstractions;

namespace FeatureFlow.Providers.Shared.Tests;

/// <summary>A command's output read while it is written: a read can end anywhere, also inside a character.</summary>
public sealed class ShellSandboxTests
{
    [Theory]
    [InlineData("é")]
    [InlineData("€")]
    [InlineData("😀")]
    public async Task A_character_split_between_two_reads_is_shown_whole(string character)
    {
        var written = Encoding.UTF8.GetBytes($"a{character}b");
        for (var split = 0; split <= written.Length; split++)
        {
            var sandbox = new WrittenOutput { Written = written[..split] };
            var first = await sandbox.ReadAsync(0);
            (sandbox.Written, sandbox.State) = (written, "E:0");
            var second = await sandbox.ReadAsync(first.Cursor);

            Assert.Equal($"a{character}b", first.Output + second.Output);
            Assert.Equal(written.Length, second.Cursor);
        }
    }

    [Fact]
    public async Task Bytes_that_can_never_be_a_character_are_not_waited_for()
    {
        var status = await new WrittenOutput { Written = [(byte)'a', 0xFF] }.ReadAsync(0);

        Assert.Equal(("a\uFFFD", 2L), (status.Output, status.Cursor));
    }

    [Theory]
    [InlineData("E:1")]
    [InlineData("L")]
    public async Task A_command_that_ended_inside_a_character_has_all_its_output_read(string state)
    {
        var status = await new WrittenOutput { Written = [(byte)'a', 0xE2, 0x82], State = state }.ReadAsync(0);

        Assert.Equal(("a\uFFFD", 3L), (status.Output, status.Cursor));
    }

    /// <summary>A platform whose one command has written <see cref="Written"/> so far; it answers the status script as a shell does.</summary>
    sealed class WrittenOutput() : ShellSandbox("agent", () => throw new NotSupportedException(), NetworkAccessModes.None)
    {
        public byte[] Written { get; set; } = [];

        public string State { get; set; } = "R";

        long cursor;

        public async Task<CommandStatus> ReadAsync(long from)
        {
            cursor = from;
            var status = await GetCommandStatusAsync(new CommandHandle(new SandboxHandle("box", "test"), "command"), from, TestContext.Current.CancellationToken);
            return status.Value!;
        }

        protected override Task<ProviderResult<ShellRun>> ExecAsync(SandboxHandle sandbox, string script, Stream? input, CancellationToken cancellationToken)
        {
            Assert.EndsWith($"tail -c +{cursor + 1} out", script, StringComparison.Ordinal);
            return Task.FromResult(ProviderResult<ShellRun>.Success(new ShellRun(0, [.. Encoding.ASCII.GetBytes(State + "\n"), .. Written[(int)cursor..]], "")));
        }

        public override ProviderDescription Describe() => throw new NotSupportedException();

        public override Task<ProviderResult<Unit>> CheckAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public override Task<ProviderResult<SandboxHandle>> CreateAsync(SandboxSpec spec, CancellationToken cancellationToken) => throw new NotSupportedException();

        public override Task<ProviderResult<SandboxHandle>> AttachAsync(string key, CancellationToken cancellationToken) => throw new NotSupportedException();

        public override Task<ProviderResult<Unit>> DisposeAsync(SandboxHandle sandbox, CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
